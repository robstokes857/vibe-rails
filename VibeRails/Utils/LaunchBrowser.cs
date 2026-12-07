using System.Diagnostics;

namespace VibeRails.Utils;

public static class LaunchBrowser
{
    /// <summary>
    /// Asks the OS to open the URL in the default browser. False when nothing was asked: no usable
    /// URL, no opener on this OS, or the opener could not be started. The console then says how to
    /// open the page by hand.
    /// </summary>
    public static bool Launch(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            Console.WriteLine("No URL provided.");
            return false;
        }

        var uri = ParseWebUrl(url);
        if (uri is null)
        {
            Console.WriteLine($"Invalid URL: {url}");
            return false;
        }

        var finalUrl = uri.AbsoluteUri;
        var startInfo = CreateStartInfo(uri, OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(), OperatingSystem.IsLinux());
        if (startInfo is null)
        {
            Console.WriteLine($"Unsupported OS. Please open: {finalUrl}");
            return false;
        }

        return TryStart(startInfo, finalUrl, OpenerExitWait);
    }

    /// <summary>
    /// How long a started opener is given to say that it opened nothing. <c>xdg-open</c> and
    /// <c>open</c> answer well within it; an opener that stays with the browser it started is
    /// still running afterwards, which counts as opened.
    /// </summary>
    internal static readonly TimeSpan OpenerExitWait = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Starts the opener. False, with the manual instructions printed, when it cannot be started
    /// or when it runs and reports failure.
    /// </summary>
    internal static bool TryStart(ProcessStartInfo startInfo, string finalUrl, TimeSpan exitWait)
    {
        string failure;
        try
        {
            // Null is fine: the shell handed the URL to a browser that was already running.
            using var opener = Process.Start(startInfo);
            if (OpenerExitCode(opener, startInfo, exitWait) is not { } exitCode)
            {
                Console.WriteLine($"Opening browser at {finalUrl}...");
                return true;
            }

            failure = $"the opener exited with code {exitCode}";
        }
        catch (Exception ex)
        {
            failure = ex.Message;
        }

        Console.WriteLine($"Could not automatically open browser: {failure}");
        Console.WriteLine($"Please open your browser manually and navigate to: {finalUrl}");
        return false;
    }

    /// <summary>
    /// The exit code with which an opener said it opened nothing, or null. Only a program run for
    /// the purpose says so this way: <c>xdg-open</c> and <c>open</c> start fine and then exit
    /// nonzero when there is no browser, no handler or no display. The Windows shell reports a
    /// missing handler by throwing, and the process it returns is the browser itself.
    /// </summary>
    private static int? OpenerExitCode(Process? opener, ProcessStartInfo startInfo, TimeSpan exitWait)
    {
        if (opener is null || startInfo.UseShellExecute || !opener.WaitForExit(exitWait))
            return null;
        return opener.ExitCode == 0 ? null : opener.ExitCode;
    }

    /// <summary>An absolute http or https URL (https assumed when the scheme is missing), or null.</summary>
    internal static Uri? ParseWebUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && !Uri.TryCreate("https://" + url, UriKind.Absolute, out uri))
            return null;
        // Only a web page is ever opened: on Windows the value is handed to the OS shell.
        return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps ? uri : null;
    }

    /// <summary>
    /// How the default browser is opened on each OS, or null for an unsupported one. The URL
    /// travels in its escaped form as one value: no command line is built from it, and no program
    /// is named without its directory (a bare name is looked up in the current directory, the
    /// project, before PATH). VIBE-310.
    /// </summary>
    internal static ProcessStartInfo? CreateStartInfo(Uri uri, bool isWindows, bool isMacOS, bool isLinux)
    {
        var url = uri.AbsoluteUri;
        if (isWindows)
        {
            // The shell opens the default browser itself. cmd.exe's "start" would re-parse the URL.
            return new ProcessStartInfo { FileName = url, UseShellExecute = true };
        }

        string? opener = isMacOS ? "/usr/bin/open" : isLinux ? PathExecutable.Resolve("xdg-open") : null;
        if (opener is null)
            return null;
        var startInfo = new ProcessStartInfo { FileName = opener, UseShellExecute = false };
        startInfo.ArgumentList.Add(url);
        return startInfo;
    }
}
