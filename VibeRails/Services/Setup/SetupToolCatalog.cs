namespace VibeRails.Services.Setup;

/// <summary>The operating system a catalog is built for.</summary>
public enum SetupPlatform { Windows, MacOS, Linux }

/// <summary>How a tool is presented on the Setup page.</summary>
public enum SetupToolGroup
{
    /// <summary>VibeRails cannot launch anything without it.</summary>
    Required,
    /// <summary>The AI coding CLIs; the user needs at least one.</summary>
    AgentCli,
    /// <summary>Unlocks a feature (scripts, npm installs) but nothing breaks without it.</summary>
    Optional,
    /// <summary>A package manager other install methods depend on. Listed only while missing.</summary>
    PackageManager
}

/// <summary>
/// One way to install a tool. <see cref="Command"/> is a compile-time constant: the install
/// terminal runs exactly this text, selected by tool and method ID, and the page shows it
/// verbatim for copying. No request field is ever spliced into it.
/// </summary>
public sealed record SetupInstallMethod(
    string Id,
    string Label,
    string Command,
    string? Requires = null,
    string? Note = null);

/// <summary>
/// A tool the Setup page checks. <see cref="Commands"/> are looked up on PATH (with Windows
/// launcher extensions); <see cref="KnownPaths"/> are exact files vendors install to, which may
/// not be on PATH yet. Install methods are in preference order; the first is the recommended one.
/// <see cref="WindowsAppsStubs"/> are command names whose Microsoft\WindowsApps alias is a Store
/// redirect rather than the tool, so finding one there does not count.
/// <see cref="AppleDeveloperShims"/> are command names whose macOS <c>/usr/bin</c> copy is Apple's
/// shim, which counts only once the Command Line Tools or Xcode provide the real tool.
/// </summary>
public sealed record SetupTool(
    string Id,
    string Name,
    SetupToolGroup Group,
    string Why,
    string DocsUrl,
    IReadOnlyList<string> Commands,
    IReadOnlyList<string> KnownPaths,
    IReadOnlyList<SetupInstallMethod> Methods,
    string? Brand = null,
    IReadOnlyList<string>? WindowsAppsStubs = null,
    IReadOnlyList<string>? AppleDeveloperShims = null);

/// <summary>
/// The fixed list of things VibeRails can check for and install. Commands are the vendors' own
/// documented install commands (checked against each linked page on 2026-10-14); keep them in
/// step with those pages. A vendor's native installer comes first where one exists, because it
/// needs neither Node.js nor a package manager.
/// </summary>
public static class SetupToolCatalog
{
    public const string Git = "git";
    public const string PowerShell = "pwsh";
    public const string Node = "node";
    public const string Python = "python";
    public const string Winget = "winget";
    public const string Homebrew = "brew";
    internal const string Claude = "claude";
    internal const string Codex = "codex";

    public static SetupPlatform Current =>
        OperatingSystem.IsWindows() ? SetupPlatform.Windows
        : OperatingSystem.IsMacOS() ? SetupPlatform.MacOS
        : SetupPlatform.Linux;

    /// <summary>
    /// Looks up one tool's install method, or one of its update-only methods (which the Setup
    /// page does not list); null when either ID is not in the catalog for that platform.
    /// </summary>
    public static (SetupTool Tool, SetupInstallMethod Method)? FindMethod(SetupPlatform platform, string? toolId, string? methodId)
    {
        var tool = For(platform).FirstOrDefault(candidate => string.Equals(candidate.Id, toolId, StringComparison.Ordinal));
        if (tool is null) return null;
        var method = tool.Methods.FirstOrDefault(candidate => string.Equals(candidate.Id, methodId, StringComparison.Ordinal))
            ?? UpdateRoutes(platform).FirstOrDefault(route => route.ToolId == tool.Id
                && string.Equals(route.Method.Id, methodId, StringComparison.Ordinal))?.Method;
        return method is null ? null : (tool, method);
    }

    /// <summary>
    /// Maps the command a CLI's own update notice names to the fixed operation the update popup
    /// runs. The text is compared exactly; a command with no route is not an update VibeRails offers.
    /// </summary>
    internal static (SetupTool Tool, SetupInstallMethod Method)? MatchUpdateCommand(
        SetupPlatform platform, string toolId, ReadOnlySpan<char> command)
    {
        foreach (var route in UpdateRoutes(platform))
        {
            if (route.ToolId != toolId) continue;
            foreach (var noticeCommand in route.NoticeCommands)
            {
                if (command.SequenceEqual(noticeCommand))
                    return FindMethod(platform, toolId, route.Method.Id);
            }
        }
        return null;
    }

    /// <summary>
    /// False when no copy of the CLI on this machine can announce an update VibeRails offers, so
    /// a new session is not watched at all. That is a platform with no route for the tool, or a
    /// CLI whose routes all belong to a package manager while none of its copies was installed by
    /// one: a build that updates itself, such as Claude Code's native installer. The copies
    /// (<paramref name="installs"/>, full paths with links followed) are asked for only when
    /// they decide the answer. When none is found the answer is true: the tab's shell may know
    /// a PATH this process does not.
    /// </summary>
    internal static bool MayAnnounceUpdate(SetupPlatform platform, string toolId,
        Func<SetupTool, IReadOnlyCollection<string>> installs)
    {
        var routes = UpdateRoutes(platform).Where(route => route.ToolId == toolId).ToList();
        if (routes.Count == 0) return false;
        if (routes.Any(route => route.InstalledUnder is null)) return true;

        var found = installs(For(platform).First(tool => tool.Id == toolId));
        if (found.Count == 0) return true;
        var windows = platform == SetupPlatform.Windows;
        var comparison = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return found.Any(path => routes.Any(route =>
            (windows ? path.Replace('/', '\\') : path).Contains(route.InstalledUnder!, comparison)));
    }

    /// <summary>
    /// An update a CLI announces on its own screen. <see cref="NoticeCommands"/> are the command
    /// texts the CLI prints; <see cref="Method"/> is the operation the update popup runs for
    /// them, either one of the tool's install methods (an npm install is also the update) or an
    /// update-only method. <see cref="InstalledUnder"/> is for a CLI that announces the update
    /// only from a copy that package manager installed: the part of that copy's path which says
    /// so. Null when any copy may announce it.
    /// </summary>
    private sealed record UpdateRoute(string ToolId, SetupInstallMethod Method, string[] NoticeCommands,
        string? InstalledUnder = null);

    /// <summary>
    /// Every update VibeRails offers from a CLI's own notice. Texts were read from the CLIs
    /// themselves (Codex 0.172.0, Claude Code 2.1.336); keep them in step with new releases.
    /// To cover another CLI, add its routes here and a recognizer beside
    /// <c>Services/Terminal/Updates/CliUpdateRecognizer.cs</c>.
    /// </summary>
    private static List<UpdateRoute> UpdateRoutes(SetupPlatform platform)
    {
        var codexNpm = NpmPackage("@openai/codex");
        // Codex announces an update from any copy and does not update itself.
        var routes = new List<UpdateRoute> { new(Codex, codexNpm, [codexNpm.Command]) };
        if (platform == SetupPlatform.MacOS)
        {
            // Codex before it became a cask printed the command without --cask.
            routes.Add(new(Codex, BrewUpgrade("brew-upgrade", "codex"), ["brew upgrade --cask codex", "brew upgrade codex"]));
            // Claude Code names its cask without --cask. "@latest" is its faster-moving cask.
            // It shows the notice only when it runs from a package manager's directory, which
            // it tells from its own path; its native and npm builds update themselves.
            routes.Add(new(Claude, BrewUpgrade("brew-upgrade", "claude-code"), ["brew upgrade claude-code"],
                "/Caskroom/claude-code/"));
            routes.Add(new(Claude, BrewUpgrade("brew-upgrade-latest", "claude-code@latest"), ["brew upgrade claude-code@latest"],
                "/Caskroom/claude-code@latest/"));
        }
        if (platform == SetupPlatform.Windows)
        {
            const string claudeWinget = "winget upgrade Anthropic.ClaudeCode";
            // winget keeps the program under WinGet\Packages and a link to it under WinGet\Links.
            routes.Add(new(Claude, new("winget-upgrade", "winget", claudeWinget, Requires: Winget), [claudeWinget],
                @"\Microsoft\WinGet\"));
        }
        return routes;
    }

    /// <summary>The update-only methods of one platform, by tool ID. For tests.</summary>
    internal static IEnumerable<(string ToolId, SetupInstallMethod Method, IReadOnlyList<string> NoticeCommands)> UpdateMethods(
        SetupPlatform platform) =>
        UpdateRoutes(platform).Select(route => (route.ToolId, route.Method, (IReadOnlyList<string>)route.NoticeCommands));

    public static IReadOnlyList<SetupTool> For(SetupPlatform platform)
    {
        var windows = platform == SetupPlatform.Windows;
        var mac = platform == SetupPlatform.MacOS;
        var tools = new List<SetupTool>();

        // ---- Required --------------------------------------------------------------------
        tools.Add(new SetupTool(Git, "Git", SetupToolGroup.Required,
            windows
                ? "Reads your repositories, runs the commit-rule hooks and clones sandboxes. Git for Windows also brings Git Bash for .sh scripts."
                : "Reads your repositories, runs the commit-rule hooks and clones sandboxes.",
            windows ? "https://git-scm.com/install/windows" : mac ? "https://git-scm.com/install/mac" : "https://git-scm.com/install/linux",
            [Git],
            windows ? [@"%ProgramFiles%\Git\cmd\git.exe"] : [],
            windows
                ? [WingetPackage("Git.Git")]
                : mac
                    ? [BrewFormula("git"),
                       new("xcode", "Apple Command Line Tools", "xcode-select --install",
                            Note: "Opens Apple's installer dialog.")]
                    : [],
            // A fresh Mac has /usr/bin/git before it has Git: running it offers the installer.
            AppleDeveloperShims: [Git]));

        if (windows)
        {
            tools.Add(new SetupTool(PowerShell, "PowerShell 7", SetupToolGroup.Required,
                "Every VibeRails terminal on Windows runs in PowerShell 7 (pwsh). Windows PowerShell 5.1 is not enough.",
                "https://learn.microsoft.com/powershell/scripting/install/installing-powershell-on-windows",
                [PowerShell],
                [@"%ProgramFiles%\PowerShell\7\pwsh.exe"],
                [new(Winget, "winget", "winget install --id Microsoft.PowerShell --source winget", Requires: Winget)]));
        }

        // ---- AI coding CLIs --------------------------------------------------------------
        tools.Add(new SetupTool(Claude, "Claude Code", SetupToolGroup.AgentCli,
            "Anthropic's coding agent.",
            "https://code.claude.com/docs/en/setup",
            ["claude"],
            windows ? [@"%USERPROFILE%\.local\bin\claude.exe"] : ["~/.local/bin/claude"],
            windows
                ? [Native("irm https://claude.ai/install.ps1 | iex", "Self-updating native build. No Node.js needed."),
                   new(Winget, "winget", "winget install Anthropic.ClaudeCode", Requires: Winget),
                   NpmPackage("@anthropic-ai/claude-code")]
                : [.. MacBrewFirst(mac, BrewCask("claude-code"),
                       Native("curl -fsSL https://claude.ai/install.sh | bash", "Self-updating native build. No Node.js needed.")),
                   NpmPackage("@anthropic-ai/claude-code")],
            Brand: "claude"));

        tools.Add(new SetupTool(Codex, "Codex", SetupToolGroup.AgentCli,
            "OpenAI's coding agent.",
            "https://github.com/openai/codex#readme",
            ["codex"],
            windows ? [@"%LOCALAPPDATA%\Programs\OpenAI\Codex\bin\codex.exe"] : ["~/.local/bin/codex"],
            windows
                ? [Native("irm https://chatgpt.com/codex/install.ps1 | iex"),
                   NpmPackage("@openai/codex")]
                : [.. MacBrewFirst(mac, BrewCask("codex"), Native("curl -fsSL https://chatgpt.com/codex/install.sh | sh")),
                   NpmPackage("@openai/codex")],
            Brand: "codex"));

        tools.Add(new SetupTool("copilot", "GitHub Copilot CLI", SetupToolGroup.AgentCli,
            "GitHub's coding agent. Needs a Copilot subscription.",
            "https://docs.github.com/en/copilot/how-tos/set-up/install-copilot-cli",
            ["copilot"],
            windows ? [] : ["~/.local/bin/copilot"],
            windows
                ? [new(Winget, "winget", "winget install GitHub.Copilot", Requires: Winget),
                   NpmPackage("@github/copilot")]
                : [.. MacBrewFirst(mac, BrewCask("copilot-cli"), Native("curl -fsSL https://gh.io/copilot-install | bash")),
                   NpmPackage("@github/copilot")],
            Brand: "copilot"));

        // On Windows VibeRails registers its MCP server through npm's opencode.cmd shim
        // (CommandService.ResolveOpenCodeMcpExecutable), so npm is the only install offered there.
        tools.Add(new SetupTool("opencode", "OpenCode", SetupToolGroup.AgentCli,
            "Open-source coding agent. VibeRails also uses it for GLM, DeepSeek and Kimi models.",
            "https://opencode.ai/docs/",
            ["opencode"],
            windows ? [] : ["~/.opencode/bin/opencode"],
            windows
                ? [NpmPackage("opencode-ai")]
                : [.. MacBrewFirst(mac, BrewFormula("anomalyco/tap/opencode"), Native("curl -fsSL https://opencode.ai/install | bash")),
                   NpmPackage("opencode-ai")],
            Brand: "opencode"));

        tools.Add(new SetupTool("agy", "Antigravity", SetupToolGroup.AgentCli,
            "Google's coding agent (the agy command).",
            "https://antigravity.google/docs/getting-started?tab=cli",
            ["agy"],
            windows ? [@"%LOCALAPPDATA%\agy\bin\agy.exe"] : ["~/.local/bin/agy"],
            [Native(windows
                ? "irm https://antigravity.google/cli/install.ps1 | iex"
                : "curl -fsSL https://antigravity.google/cli/install.sh | bash")],
            Brand: "antigravity"));

        tools.Add(new SetupTool("grok", "Grok", SetupToolGroup.AgentCli,
            "xAI's Grok Build coding agent.",
            "https://docs.x.ai/build/overview",
            ["grok"],
            windows ? [@"%USERPROFILE%\.grok\bin\grok.exe"] : ["~/.grok/bin/grok"],
            [Native(windows
                ? "irm https://x.ai/cli/install.ps1 | iex"
                : "curl -fsSL https://x.ai/cli/install.sh | bash")],
            Brand: "grok"));

        // ---- Optional --------------------------------------------------------------------
        tools.Add(new SetupTool(Node, "Node.js", SetupToolGroup.Optional,
            "Provides npm, the alternative install route for Claude Code, Codex, Copilot and OpenCode.",
            "https://nodejs.org/en/download",
            [Node],
            windows ? [@"%ProgramFiles%\nodejs\node.exe"] : [],
            windows ? [WingetPackage("OpenJS.NodeJS.LTS")] : mac ? [BrewFormula("node")] : []));

        tools.Add(new SetupTool(Python, "Python 3", SetupToolGroup.Optional,
            "Runs .py scripts from the Scripts library and Automations.",
            windows ? "https://docs.python.org/3/using/windows.html" : "https://www.python.org/downloads/",
            windows ? [Python, "py"] : ["python3", Python],
            [],
            windows ? [WingetPackage("Python.Python.3.14")] : mac ? [BrewFormula("python")] : [],
            // The WindowsApps python.exe / python3.exe aliases open the Microsoft Store when
            // Python is absent. The Python install manager's py.exe alias there is real.
            WindowsAppsStubs: ["python", "python3"],
            // macOS /usr/bin/python3 is the same developer-tools shim as /usr/bin/git.
            AppleDeveloperShims: ["python3"]));

        if (!windows)
        {
            tools.Add(new SetupTool(PowerShell, "PowerShell 7", SetupToolGroup.Optional,
                "Runs .ps1 scripts from the Scripts library and Automations.",
                "https://learn.microsoft.com/powershell/scripting/install/installing-powershell",
                [PowerShell],
                [],
                mac ? [BrewFormula("powershell")] : []));
        }

        // ---- Package managers (shown only while missing) ---------------------------------
        if (windows)
        {
            tools.Add(new SetupTool(Winget, "winget (App Installer)", SetupToolGroup.PackageManager,
                "Windows' package manager. The Git, PowerShell, Node.js and Python installs use it.",
                "https://apps.microsoft.com/detail/9nblggh4nns1",
                [Winget],
                [@"%LOCALAPPDATA%\Microsoft\WindowsApps\winget.exe"],
                []));
        }
        if (mac)
        {
            tools.Add(new SetupTool(Homebrew, "Homebrew", SetupToolGroup.PackageManager,
                "macOS package manager. The recommended way to install Git and the AI CLIs below.",
                "https://brew.sh/",
                [Homebrew],
                ["/opt/homebrew/bin/brew", "/usr/local/bin/brew"],
                [Native(HomebrewInstall,
                    "Asks for your password. Also installs Apple's Command Line Tools, which include Git.")]));
        }

        return tools;
    }

    /// <summary>
    /// Homebrew's installer, then the "Next steps" it only prints: on Apple Silicon brew lives in
    /// /opt/homebrew/bin, which no shell has on PATH until the login profile runs brew shellenv.
    /// Without that line the brew installs here fail with "command not found" and a restart does
    /// not help. Skipped when the profile already mentions brew shellenv.
    /// </summary>
    public const string HomebrewInstall =
        "/bin/bash -c \"$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)\""
        + " && { case \"$SHELL\" in */bash) profile=~/.bash_profile ;; *) profile=~/.zprofile ;; esac;"
        + " grep -qs 'brew shellenv' \"$profile\""
        + " || printf '\\neval \"$(/opt/homebrew/bin/brew shellenv)\"\\n' >> \"$profile\"; }";

    // Homebrew is the recommended route on macOS; elsewhere the vendor's installer stays first.
    private static SetupInstallMethod[] MacBrewFirst(bool mac, SetupInstallMethod brew, SetupInstallMethod native) =>
        mac ? [brew, native] : [native];

    private static SetupInstallMethod Native(string command, string? note = null) =>
        new("native", "Official installer", command, Note: note);

    // winget shows any package agreement in the terminal and the user answers it there.
    private static SetupInstallMethod WingetPackage(string id) =>
        new(Winget, "winget", $"winget install --id {id} -e --source winget", Requires: Winget);

    private static SetupInstallMethod NpmPackage(string package) =>
        new("npm", "npm", $"npm install -g {package}", Requires: Node);

    private static SetupInstallMethod BrewFormula(string formula) =>
        new(Homebrew, "Homebrew", $"brew install {formula}", Requires: Homebrew);

    private static SetupInstallMethod BrewCask(string cask) =>
        new(Homebrew, "Homebrew", $"brew install --cask {cask}", Requires: Homebrew);

    private static SetupInstallMethod BrewUpgrade(string id, string cask) =>
        new(id, "Homebrew", $"brew upgrade --cask {cask}", Requires: Homebrew);
}
