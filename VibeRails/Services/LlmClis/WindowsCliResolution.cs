using System.Text.RegularExpressions;

namespace VibeRails.Services.LlmClis;

/// <summary>
/// Finds the program a Windows CLI launch runs without ever choosing a batch file (VIBE-319).
///
/// <para>PowerShell hands a <c>.cmd</c>/<c>.bat</c> file's arguments to cmd.exe without escaping
/// them for it, and cmd.exe parses them again: a prompt containing <c>a" &amp; calc &amp; "b</c>
/// runs calc. Card text reaches the prompt, including cards imported from Jira or Azure DevOps,
/// so a CLI installed only as a batch shim (Yarn classic, a hand-written wrapper) would run part
/// of a card as commands.</para>
///
/// <para>The lookup happens in the PTY's own pwsh, after its profile has set PATH, and keeps
/// PowerShell's precedence: a profile function or alias still wins, and an npm install still runs
/// its <c>.ps1</c> shim, which sorts ahead of its <c>.cmd</c>. Only an application that is not an
/// <c>.exe</c> or <c>.com</c> is skipped. When nothing else is found the launch is refused with a
/// message; it never falls back to the batch file.</para>
/// </summary>
internal static partial class WindowsCliResolution
{
    /// <summary>
    /// The <c>Where-Object</c> filter: every command except an application that is not an
    /// <c>.exe</c> or <c>.com</c>. <c>-in</c> compares case-insensitively, so <c>.CMD</c> is
    /// skipped too, and so are extensionless npm sh scripts, <c>.js</c> and <c>.vbs</c>.
    /// </summary>
    internal const string RunnableFilter =
        "{ $_.CommandType -ne 'Application' -or $_.Extension -in '.exe','.com' }";

    /// <summary>
    /// A pipeline that evaluates to the first runnable command named
    /// <paramref name="nameExpression"/>, or to nothing.
    /// </summary>
    internal static string ResolveExpression(string nameExpression) =>
        $"Get-Command -Name {nameExpression} -All -ErrorAction Ignore | Where-Object {RunnableFilter} | Select-Object -First 1";

    /// <summary>
    /// What the shell prints instead of starting the CLI. The fixed text is ASCII without an
    /// apostrophe; <see cref="BuildInteractiveLaunch"/> checks the name before it puts this
    /// inside a single-quoted PowerShell string.
    /// </summary>
    internal static string RefusalMessage(string cli) =>
        $"[VibeRails] {cli} was not started: no {cli} .exe or .ps1 was found on PATH. "
        + "VibeRails does not start a CLI through a .cmd or .bat file, because cmd.exe "
        + "would run parts of the launch text as commands.";

    /// <summary>
    /// The launch line typed into an interactive tab's pwsh. <paramref name="arguments"/> is the
    /// already-quoted argument text (<see cref="VibeRails.Utils.ShellArgSanitizer.BuildSafeArgString"/>
    /// and the quoted prompt). The CLI runs as the only command of the <c>if</c> block, so it keeps
    /// the console exactly as a bare invocation does.
    /// </summary>
    internal static string BuildInteractiveLaunch(string cli, string arguments)
    {
        RequireBareName(cli);
        var call = string.IsNullOrEmpty(arguments) ? "& $vbCli" : $"& $vbCli {arguments}";
        return $"$vbCli = {ResolveExpression(cli)}; "
            + $"if ($vbCli) {{ {call} }} else {{ Write-Host '{RefusalMessage(cli)}' }}";
    }

    /// <summary>
    /// The CLI names come from <c>CommandService.ResolveCliExecutable</c>, but this text is
    /// emitted unquoted into PowerShell, so anything else is refused rather than trusted.
    /// </summary>
    private static void RequireBareName(string cli)
    {
        if (!BareNamePattern().IsMatch(cli))
            throw new ArgumentException($"'{cli}' is not a bare CLI name.", nameof(cli));
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex BareNamePattern();
}
