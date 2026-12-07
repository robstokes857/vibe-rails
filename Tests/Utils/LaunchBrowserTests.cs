using System.Diagnostics;
using VibeRails.Utils;
using Xunit;

namespace Tests.Utils;

/// <summary>
/// The browser is opened with the URL as one value and without naming a program by its bare name
/// (VIBE-310): no cmd.exe command line is built from the URL.
/// </summary>
public sealed class LaunchBrowserTests
{
    private const string Bootstrap = "http://localhost:5000/auth/bootstrap?code=abc_DEF-123&redirectArgs=--web%20%22a%26b%22";

    [Theory]
    [InlineData("file:///C:/Windows/System32/calc.exe")]
    [InlineData(@"C:\Windows\System32\calc.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("vscode://file/C:/x")]
    [InlineData("ms-settings:privacy")]
    public void OnlyWebUrlsAreOpened(string value) => Assert.Null(LaunchBrowser.ParseWebUrl(value));

    [Fact]
    public void AMissingSchemeBecomesHttps()
    {
        Assert.Equal("https://viberails.ai/", LaunchBrowser.ParseWebUrl("viberails.ai")!.AbsoluteUri);
        Assert.Equal(Bootstrap, LaunchBrowser.ParseWebUrl(Bootstrap)!.AbsoluteUri);
    }

    [Fact]
    public void WindowsHandsTheEscapedUrlToTheShellWithNoCommandLine()
    {
        var startInfo = LaunchBrowser.CreateStartInfo(LaunchBrowser.ParseWebUrl(Bootstrap)!, isWindows: true, isMacOS: false, isLinux: false)!;

        Assert.Equal(Bootstrap, startInfo.FileName);
        Assert.True(startInfo.UseShellExecute);
        Assert.Empty(startInfo.Arguments);
        Assert.Empty(startInfo.ArgumentList);
        Assert.DoesNotContain('"', startInfo.FileName);
        Assert.DoesNotContain(' ', startInfo.FileName);
    }

    [Fact]
    public void UnixPassesTheUrlAsOneArgumentToAnAbsoluteOpener()
    {
        var uri = LaunchBrowser.ParseWebUrl(Bootstrap)!;
        var mac = LaunchBrowser.CreateStartInfo(uri, isWindows: false, isMacOS: true, isLinux: false)!;
        var linux = LaunchBrowser.CreateStartInfo(uri, isWindows: false, isMacOS: false, isLinux: true)!;

        Assert.Equal("/usr/bin/open", mac.FileName);
        Assert.True(Path.IsPathRooted(linux.FileName));
        Assert.StartsWith("xdg-open", Path.GetFileName(linux.FileName), StringComparison.Ordinal);
        foreach (var startInfo in new[] { mac, linux })
        {
            Assert.False(startInfo.UseShellExecute);
            Assert.Empty(startInfo.Arguments);
            Assert.Equal([Bootstrap], startInfo.ArgumentList);
        }
        Assert.Null(LaunchBrowser.CreateStartInfo(uri, isWindows: false, isMacOS: false, isLinux: false));
    }

    // VB-0JWK0-467: a dashboard that starts another one hands over only when that one's browser
    // tab was asked for, so a launch that did not happen has to say so.
    [Theory]
    [InlineData("")]
    [InlineData("javascript:alert(1)")]
    public void NothingToOpenIsReportedAsNotOpened(string url) => Assert.False(LaunchBrowser.Launch(url));

    [Fact]
    public void AnOpenerThatCannotBeStartedIsReportedAsNotOpened()
    {
        // A Linux machine without xdg-open resolves the opener to a path that does not exist.
        var missing = new ProcessStartInfo
        {
            FileName = Path.Combine(Path.GetTempPath(), $"viberails-no-opener-{Guid.NewGuid():N}", "xdg-open"),
            UseShellExecute = false
        };
        missing.ArgumentList.Add(Bootstrap);

        Assert.False(LaunchBrowser.TryStart(missing, Bootstrap, LaunchBrowser.OpenerExitWait));
    }

    // Second code review, finding 2: xdg-open and open start normally and then exit nonzero when
    // there is no browser, no handler or no display. Starting is not opening.
    [Theory]
    [InlineData(42, false)]
    [InlineData(0, true)]
    public void AnOpenerThatRunsReportsByItsExitCodeWhetherAnythingOpened(int exitCode, bool opened) =>
        Assert.Equal(opened, LaunchBrowser.TryStart(Opener($"exit {exitCode}"), Bootstrap, TimeSpan.FromSeconds(20)));

    [Fact]
    public void AnOpenerThatStaysWithTheBrowserItStartedCountsAsOpened()
    {
        // Some openers run the browser in the foreground and return only when it closes.
        var staying = OperatingSystem.IsWindows()
            ? Opener(@"%SystemRoot%\System32\ping.exe -n 4 127.0.0.1 >nul & exit 1")
            : Opener("sleep 3; exit 1");

        Assert.True(LaunchBrowser.TryStart(staying, Bootstrap, TimeSpan.FromMilliseconds(300)));
    }

    /// <summary>A program run for the purpose, as on Linux and macOS: a shell stands in for it.</summary>
    private static ProcessStartInfo Opener(string script)
    {
        var windows = OperatingSystem.IsWindows();
        var opener = new ProcessStartInfo
        {
            FileName = windows ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in windows ? new[] { "/d", "/c", script } : new[] { "-c", script })
            opener.ArgumentList.Add(argument);
        return opener;
    }
}
