using System.Text.RegularExpressions;
using Xunit;

namespace Tests.Services.VCA;

/// <summary>
/// What the installed hook scripts and Git Guard tell someone whose commit was blocked (VIBE-331).
/// <c>--no-verify</c> skips every hook, not the one rule in the way, so guidance never offers it;
/// a deliberate change gets past STOP through a signed exception instead.
/// </summary>
public sealed class HookScriptGuidanceTests
{
    private static readonly string Root = FindRepositoryRoot();

    [Theory]
    [InlineData("pre-commit-hook.sh")]
    [InlineData("prepare-commit-msg-hook.sh")]
    [InlineData("commit-msg-hook.sh")]
    [InlineData("post-commit-hook.sh")]
    public void HookScriptsNeverSuggestSkippingEveryHook(string script)
    {
        var text = File.ReadAllText(Path.Combine(Root, "VibeRails", "scripts", script));
        Assert.DoesNotContain("--no-verify", text, StringComparison.Ordinal);
    }

    [Fact]
    public void GitGuardMessagesNeverSuggestSkippingEveryHook()
    {
        var source = Path.Combine(Root, "VibeRails", "Services", "VCA");
        var offenders = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(path => Regex.IsMatch(File.ReadAllText(path), @"""[^""\r\n]*\b(use|or)\b[^""\r\n]*--no-verify"))
            .Select(path => Path.GetRelativePath(source, path))
            .ToArray();
        Assert.Empty(offenders);
    }

    [Theory]
    [InlineData("pre-commit-hook.sh", false)]
    [InlineData("pre-commit-hook.sh", true)]
    [InlineData("commit-msg-hook.sh", false)]
    [InlineData("commit-msg-hook.sh", true)]
    public async Task APersonIsAskedOnlyInTheGitGuardConsole(string script, bool underCi)
    {
        // --prompt-acknowledgment is what lets the hook ask a person: the STOP exception at pre-commit,
        // a signature or an acknowledgment at commit-msg. Both scripts pass it only together with the
        // console they request on Git for Windows outside CI. Git gives hooks a null stdin, so the
        // terminal that ran the commit is never somewhere to answer, and nothing asks off Windows yet
        // (VIBE-376). The harness runs the script as Git does: stdin closed, output captured.
        using var harness = new HookScriptHarness();
        var message = Path.Combine(harness.Directory, "COMMIT_EDITMSG");
        await File.WriteAllTextAsync(message, "Message\n", TestContext.Current.CancellationToken);
        string[] arguments = script.StartsWith("commit-msg", StringComparison.Ordinal)
            ? [HookScriptHarness.ToShellPath(message)]
            : [];

        await harness.RunAsync(script, arguments, harness.RecordingVb(), underCi: underCi);

        var launch = Assert.Single(await harness.LaunchesAsync(), line => line.StartsWith("vb ", StringComparison.Ordinal));
        if (OperatingSystem.IsWindows() && !underCi)
        {
            Assert.EndsWith(" --prompt-acknowledgment --console-window", launch, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("--prompt-acknowledgment", launch, StringComparison.Ordinal);
            Assert.DoesNotContain("--console-window", launch, StringComparison.Ordinal);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "VibeRails.slnx")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Repository root not found.");
    }
}
