using VibeRails.Services.Setup;
using Xunit;

namespace Tests.Services.Setup;

public sealed class SetupToolCatalogTests
{
    public static TheoryData<SetupPlatform> Platforms => [SetupPlatform.Windows, SetupPlatform.MacOS, SetupPlatform.Linux];

    [Theory]
    [MemberData(nameof(Platforms))]
    public void ToolAndMethodIdsAreUniqueAndDependenciesExist(SetupPlatform platform)
    {
        var tools = SetupToolCatalog.For(platform);
        var ids = tools.Select(tool => tool.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
        foreach (var tool in tools)
        {
            Assert.StartsWith("https://", tool.DocsUrl);
            Assert.NotEmpty(tool.Commands);
            var methodIds = tool.Methods.Select(method => method.Id).ToList();
            Assert.Equal(methodIds.Count, methodIds.Distinct().Count());
            // A method may only depend on something the same page can show and install.
            Assert.All(tool.Methods.Where(method => method.Requires is not null),
                method => Assert.Contains(method.Requires, ids));
            Assert.All(tool.Methods, method => Assert.False(string.IsNullOrWhiteSpace(method.Command)));
        }
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void EveryAgentCliTheLauncherKnowsIsListed(SetupPlatform platform)
    {
        var agents = SetupToolCatalog.For(platform)
            .Where(tool => tool.Group == SetupToolGroup.AgentCli)
            .SelectMany(tool => tool.Commands)
            .ToHashSet();
        // CommandService.ResolveCliExecutable's binaries.
        Assert.Superset(new HashSet<string> { "claude", "codex", "copilot", "opencode", "agy", "grok" }, agents);
    }

    [Fact]
    public void PowerShellIsRequiredOnlyOnWindowsAndInstallsWithoutItself()
    {
        var windows = SetupToolCatalog.For(SetupPlatform.Windows).Single(tool => tool.Id == SetupToolCatalog.PowerShell);
        Assert.Equal(SetupToolGroup.Required, windows.Group);
        // The install terminal falls back to Windows PowerShell 5.1, so the method must not need pwsh or npm.
        Assert.All(windows.Methods, method => Assert.NotEqual(SetupToolCatalog.Node, method.Requires));

        Assert.Equal(SetupToolGroup.Optional,
            SetupToolCatalog.For(SetupPlatform.MacOS).Single(tool => tool.Id == SetupToolCatalog.PowerShell).Group);
    }

    [Fact]
    public void OpenCodeOnWindowsInstallsOnlyThroughNpmBecauseMcpRegistrationCallsTheCmdShim()
    {
        var opencode = SetupToolCatalog.For(SetupPlatform.Windows).Single(tool => tool.Id == "opencode");
        var method = Assert.Single(opencode.Methods);
        Assert.Equal("npm", method.Id);
    }

    [Fact]
    public void FindMethodOnlyResolvesCatalogEntriesForThatPlatform()
    {
        Assert.NotNull(SetupToolCatalog.FindMethod(SetupPlatform.Windows, "claude", "native"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Windows, "claude", "brew"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Windows, "calc", "native"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Windows, null, null));
        // Ordinal: a differently cased ID is not an alias.
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Windows, "Claude", "native"));
    }

    [Theory]
    [MemberData(nameof(Platforms))]
    public void UpdateRoutesNameCatalogToolsAndNeverChangeWhatAnInstallMethodRuns(SetupPlatform platform)
    {
        var tools = SetupToolCatalog.For(platform);
        var routes = SetupToolCatalog.UpdateMethods(platform).ToList();
        // One method per (tool, ID): the install terminal is asked for it by those two IDs.
        Assert.Equal(routes.Count, routes.Select(route => (route.ToolId, route.Method.Id)).Distinct().Count());
        foreach (var route in routes)
        {
            var tool = tools.Single(candidate => candidate.Id == route.ToolId);
            Assert.Equal(SetupToolGroup.AgentCli, tool.Group);
            Assert.NotEmpty(route.NoticeCommands);
            if (route.Method.Requires is not null) Assert.Contains(route.Method.Requires, tools.Select(candidate => candidate.Id));
            // A route may reuse an install method (npm) but never give its ID another command.
            var install = tool.Methods.FirstOrDefault(method => method.Id == route.Method.Id);
            if (install is not null) Assert.Equal(install, route.Method);

            var found = SetupToolCatalog.FindMethod(platform, route.ToolId, route.Method.Id);
            Assert.Equal(route.Method.Command, found!.Value.Method.Command);
            foreach (var command in route.NoticeCommands)
            {
                Assert.Equal(route.Method.Command,
                    SetupToolCatalog.MatchUpdateCommand(platform, route.ToolId, command)!.Value.Method.Command);
            }
        }
    }

    [Fact]
    public void UpdateOnlyMethodsBelongToOneToolOnOnePlatformAndStayOffTheSetupPage()
    {
        Assert.Equal("brew upgrade --cask codex",
            SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "codex", "brew-upgrade")!.Value.Method.Command);
        Assert.Equal("brew upgrade --cask claude-code",
            SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "claude", "brew-upgrade")!.Value.Method.Command);
        Assert.Equal("brew upgrade --cask claude-code@latest",
            SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "claude", "brew-upgrade-latest")!.Value.Method.Command);
        Assert.Equal("winget upgrade Anthropic.ClaudeCode",
            SetupToolCatalog.FindMethod(SetupPlatform.Windows, "claude", "winget-upgrade")!.Value.Method.Command);

        // Not another tool's, and not another platform's.
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "copilot", "brew-upgrade"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "codex", "brew-upgrade-latest"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Windows, "claude", "brew-upgrade"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.Linux, "claude", "brew-upgrade"));
        Assert.Null(SetupToolCatalog.FindMethod(SetupPlatform.MacOS, "claude", "winget-upgrade"));

        // The Setup page lists install methods only.
        foreach (var platform in new[] { SetupPlatform.Windows, SetupPlatform.MacOS, SetupPlatform.Linux })
        {
            Assert.DoesNotContain(SetupToolCatalog.For(platform).SelectMany(tool => tool.Methods),
                method => method.Id.Contains("upgrade", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void AnUpdateCommandIsMatchedExactlyAndOnlyForItsOwnTool()
    {
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.MacOS, "claude", "brew upgrade claude-code "));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.MacOS, "claude", "brew upgrade claude-code && echo example"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.MacOS, "claude", "Brew upgrade claude-code"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.MacOS, "claude", "brew upgrade --cask codex"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.MacOS, "codex", "brew upgrade claude-code"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.Windows, "codex", "brew upgrade --cask codex"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.Windows, "copilot", "npm install -g @openai/codex"));
        Assert.Null(SetupToolCatalog.MatchUpdateCommand(SetupPlatform.Windows, "claude", ""));
    }

    [Fact]
    public void ASessionIsWatchedOnlyWhenSomeCopyOfTheCliCanAnnounceAnUpdate()
    {
        static IReadOnlyCollection<string> NotAsked(SetupTool tool) =>
            throw new InvalidOperationException($"{tool.Id}: the answer does not depend on the installs");
        static bool Claude(SetupPlatform platform, params string[] installs) =>
            SetupToolCatalog.MayAnnounceUpdate(platform, "claude", _ => installs);

        // Codex announces an update from any copy, so nothing is looked up.
        foreach (var platform in new[] { SetupPlatform.Windows, SetupPlatform.MacOS, SetupPlatform.Linux })
            Assert.True(SetupToolCatalog.MayAnnounceUpdate(platform, "codex", NotAsked));
        // No route, nothing to offer.
        Assert.False(SetupToolCatalog.MayAnnounceUpdate(SetupPlatform.Linux, "claude", NotAsked));
        Assert.False(SetupToolCatalog.MayAnnounceUpdate(SetupPlatform.Windows, "copilot", NotAsked));

        // Claude Code's native and npm builds update themselves and never show the notice.
        Assert.False(Claude(SetupPlatform.Windows, @"C:\Users\dev\.local\bin\claude.exe"));
        Assert.False(Claude(SetupPlatform.Windows, @"C:\Users\dev\AppData\Roaming\npm\claude.cmd", @"C:\Users\dev\AppData\Roaming\npm\claude.ps1"));
        Assert.False(Claude(SetupPlatform.MacOS, "/Users/dev/.local/bin/claude", "/Users/dev/.local/share/claude/versions/2.1.336"));
        Assert.False(Claude(SetupPlatform.MacOS, "/opt/homebrew/bin/claude", "/opt/homebrew/lib/node_modules/@anthropic-ai/claude-code/cli.js"));

        // One copy from the package manager is enough: the tab's shell may be the one that finds it.
        Assert.True(Claude(SetupPlatform.Windows, @"C:\Users\dev\.local\bin\claude.exe", @"C:\Users\dev\AppData\Local\Microsoft\WinGet\Links\claude.exe"));
        Assert.True(Claude(SetupPlatform.Windows, "c:/users/dev/appdata/local/microsoft/winget/packages/Anthropic.ClaudeCode_x/claude.exe"));
        Assert.True(Claude(SetupPlatform.MacOS, "/opt/homebrew/bin/claude", "/opt/homebrew/Caskroom/claude-code/2.1.336/claude"));
        Assert.True(Claude(SetupPlatform.MacOS, "/usr/local/Caskroom/claude-code@latest/2.1.336/claude"));
        // Another program's cask is not Claude Code's.
        Assert.False(Claude(SetupPlatform.MacOS, "/opt/homebrew/Caskroom/claude/1.0.0/Claude.app/Contents/MacOS/claude"));

        // No copy found: the tab's shell may know a PATH this process does not.
        Assert.True(Claude(SetupPlatform.MacOS));
        Assert.True(Claude(SetupPlatform.Windows));
    }

    [Fact]
    public void TheRecommendedMethodIsTheVendorsNativeInstallerOffMac()
    {
        foreach (var platform in new[] { SetupPlatform.Windows, SetupPlatform.Linux })
        {
            var claude = SetupToolCatalog.For(platform).Single(tool => tool.Id == "claude");
            Assert.Equal("native", claude.Methods[0].Id);
            Assert.Null(claude.Methods[0].Requires);
        }
    }

    [Fact]
    public void OnMacHomebrewIsRecommendedWhereverItIsOffered()
    {
        var tools = SetupToolCatalog.For(SetupPlatform.MacOS);
        foreach (var tool in tools.Where(tool => tool.Methods.Any(method => method.Id == SetupToolCatalog.Homebrew)))
            Assert.Equal(SetupToolCatalog.Homebrew, tool.Methods[0].Id);
        // Every brew-first tool still offers a route that does not need Homebrew.
        foreach (var id in new[] { "git", "claude", "codex", "copilot", "opencode" })
            Assert.Contains(tools.Single(tool => tool.Id == id).Methods, method => method.Requires is null);
    }

    [Fact]
    public void HomebrewInstallPutsBrewOnTheLoginShellPath()
    {
        var brew = SetupToolCatalog.For(SetupPlatform.MacOS).Single(tool => tool.Id == SetupToolCatalog.Homebrew);
        var command = Assert.Single(brew.Methods).Command;
        Assert.StartsWith("/bin/bash -c \"$(curl -fsSL https://raw.githubusercontent.com/Homebrew/install/HEAD/install.sh)\" && ", command);
        Assert.Contains("grep -qs 'brew shellenv'", command);
        Assert.Contains("eval \"$(/opt/homebrew/bin/brew shellenv)\"", command);
        // One line on the page: printf writes the newlines, the command text has none.
        Assert.DoesNotContain('\n', command);
    }
}
