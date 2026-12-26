using TokenSaver;
using VibeRails.Services;
using VibeRails.Services.Board;
using VibeRails.Services.Terminal;
using VibeRails.Utils;
using Xunit;

namespace Tests.Services.Terminal;

public partial class CommandServiceTests
{
    public static TheoryData<LLM> StoryTrackingProviders => new(CommandService.McpClis);

    public static TheoryData<LLM, string?> StoryTrackingLaunches
    {
        get
        {
            var data = new TheoryData<LLM, string?>();
            foreach (var llm in CommandService.McpClis)
            {
                data.Add(llm, null);
                data.Add(llm, "saved-tracking-env");
            }
            return data;
        }
    }

    public static TheoryData<LLM, string?, bool, bool> NudgeLaunches
    {
        get
        {
            var data = new TheoryData<LLM, string?, bool, bool>();
            foreach (var llm in CommandService.McpClis)
            foreach (var envName in new string?[] { null, "", "saved-tracking-env" })
            foreach (var baseEnabled in new[] { false, true })
            foreach (var customEnabled in new[] { false, true })
                data.Add(llm, envName, baseEnabled, customEnabled);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(NudgeLaunches))]
    public async Task StoryTracking_UsesTheBuiltInSwitchAndIgnoresTheLegacySetting(
        LLM llm, string? envName, bool baseEnabled, bool customEnabled)
    {
        var prepared = await CreateService(storyTrackingSettings: () => new Settings
            { CreateVibeStoryTracking = baseEnabled, CreateVibeStoryTrackingCustomEnvs = customEnabled })
            .PrepareSessionAsync(llm, envName, null);

        var expected = string.IsNullOrEmpty(envName) && baseEnabled;
        Assert.Equal(expected, prepared.Argv!.Any(arg => arg.Contains(VibeStoryTrackingPrompt.Guidance)));
        Assert.Equal(expected, prepared.LaunchCommand.Contains("Creating a story is optional and at your discretion."));
        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains(".approval_mode=") || arg.StartsWith("--allowedTools")
            || arg.StartsWith("--allow-tool") || arg.StartsWith("--allow="));
        Assert.False(prepared.Environment.ContainsKey("OPENCODE_PERMISSION"));
    }

    [Theory]
    [MemberData(nameof(StoryTrackingProviders))]
    public async Task StoryTracking_BuiltInLaunchesWithoutAnInitialMessageReceiveOptionalGuidance(LLM llm)
    {
        var service = CreateService(storyTrackingSettings: () => new Settings());
        var prepared = await service.PrepareSessionAsync(llm, null, null);

        var prompt = Assert.Single(prepared.Argv!, arg => arg.Contains("Creating a story is optional and at your discretion."));
        Assert.Contains("create_board_card", prompt);
        Assert.Contains("add_board_comment", prompt);
        Assert.Contains("attach_board_session", prompt);
        Assert.Contains("On Manual cards, the implementing agent owns the handoff", prompt);
        Assert.Contains("Leave Agent workflow moves to the manager", prompt);
        Assert.Contains(BoardPromptComposer.LaneHandoffGuidance, prompt);
        Assert.Contains("Before committing, call validate_vca", prompt);
        Assert.Contains("request_stop_bypass with a reason and intended commit message", prompt);
        Assert.Contains("Check get_stop_bypass_status; retry only after approval, without changing the staged snapshot", prompt);
        Assert.Contains("Never substitute --no-verify", prompt);
        Assert.Contains("If these tools are missing, report the runtime/version mismatch", prompt);
        Assert.Contains("This message is not a task.", prompt);
        Assert.Contains("tell the user you're ready to help", prompt);
        Assert.Contains("write a request on their behalf", prompt);
        Assert.Contains("Creating a story is optional and at your discretion.", prepared.LaunchCommand);
        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains(".approval_mode=") || arg.StartsWith("--allowedTools")
            || arg.StartsWith("--allow-tool") || arg.StartsWith("--allow="));
        Assert.False(prepared.Environment.ContainsKey("OPENCODE_PERMISSION"));
    }

    [Theory]
    [MemberData(nameof(NudgeLaunches))]
    public async Task ProjectContextAccompaniesTasksAndSummariesWithEitherNudgeSetting(
        LLM llm, string? envName, bool baseEnabled, bool customEnabled)
    {
        const string context = "Keep the user's \"quoted\" path; preserve $value, `literal`, and\nnew lines.";
        const string task = "Implement this task";
        const string summary = "Continue the previous work";
        var service = CreateService(storyTrackingSettings: () => new Settings
        {
            CreateVibeStoryTracking = baseEnabled,
            CreateVibeStoryTrackingCustomEnvs = customEnabled
        });
        var enabled = string.IsNullOrEmpty(envName) && baseEnabled;
        foreach (var continuation in new[] { "", summary })
        {
            var prepared = await service.PrepareSessionAsync(llm, envName, null, initialPrompt: task, handoff: new(continuation),
                resolveContext: nudge =>
                {
                    Assert.Equal(enabled, nudge);
                    var project = new ContextLevels.Level(ContextLevels.ProjectKey, "Project context", "Repository instructions");
                    return Task.FromResult<IReadOnlyList<ContextLevels.Level>>(nudge ? [
                        new(ContextLevels.AppKey, "App context", "Every launch"),
                        project,
                        new(ContextLevels.BoardKey, "Board context", " \n" + context + "\n ")] : [project]);
                });
            var ownPrompt = continuation.Length > 0 ? summary : task;
            var expected = "Context supplied by the user, broadest first:\n\n" +
                (enabled ? "App context:\nEvery launch\n\n" : "") + "Project context:\nRepository instructions\n\n" +
                (enabled ? "Board context:\n" + context + "\n\n" : "") + ownPrompt;
            var expectedArg = llm switch
            {
                LLM.Copilot => "--interactive=" + expected,
                LLM.Antigravity => "--prompt-interactive=" + expected,
                LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3 => "--prompt=" + expected,
                _ => expected
            };
            Assert.Equal(expectedArg, prepared.Argv![^1]);
            Assert.DoesNotContain("This message is not a task.", prepared.LaunchCommand);
            Assert.DoesNotContain(prepared.Argv, arg => arg.Contains(".approval_mode=") || arg.StartsWith("--allowedTools")
                || arg.StartsWith("--allow-tool") || arg.StartsWith("--allow="));
            Assert.False(prepared.Environment.ContainsKey("OPENCODE_PERMISSION"));
        }
    }

    [Theory]
    [MemberData(nameof(StoryTrackingProviders))]
    public async Task AppContext_EmptyBuiltInLaunchStillReceivesReadyOnlyGuidance(LLM llm)
    {
        var prepared = await CreateService(storyTrackingSettings: () => new Settings())
            .PrepareSessionAsync(llm, null, null, resolveContext: _ => Task.FromResult<IReadOnlyList<ContextLevels.Level>>([
                new(ContextLevels.AppKey, "App context", "Shared instructions"), new(ContextLevels.BoardKey, "Board context", "  ")]));

        // The empty Board level sends nothing, not even its label.
        Assert.EndsWith("Context supplied by the user, broadest first:\n\nApp context:\nShared instructions\n\n" + VibeStoryTrackingPrompt.Guidance, prepared.Argv![^1]);
        Assert.DoesNotContain("Board context", prepared.Argv[^1]);
        // Inspect the actual argv: the display command shell-escapes apostrophes on Unix.
        Assert.Contains("tell the user you're ready to help", prepared.Argv[^1]);
    }

    [Theory]
    [MemberData(nameof(StoryTrackingLaunches))]
    public async Task StoryTracking_PreservesTheInitialTaskAndUsesTheProviderPromptArgument(LLM llm, string? envName)
    {
        const string task = "Fix the user's \"quoted\" path; keep $value and `literal` intact.";
        var prepared = await CreateService(storyTrackingSettings: () => new Settings
            { CreateVibeStoryTrackingCustomEnvs = true })
            .PrepareSessionAsync(llm, envName, ["--model", "chosen"], initialPrompt: task);

        var expectedPrompt = task;
        var expectedArgument = llm switch
        {
            LLM.Copilot => "--interactive=" + expectedPrompt,
            LLM.Antigravity => "--prompt-interactive=" + expectedPrompt,
            LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3 => "--prompt=" + expectedPrompt,
            _ => expectedPrompt
        };
        Assert.Equal(expectedArgument, prepared.Argv![^1]);
        Assert.DoesNotContain("Creating a story is optional", prepared.LaunchCommand);
        if (llm is LLM.OpenCode or LLM.Glm52 or LLM.Glm53 or LLM.Glm54 or LLM.DeepSeekV4Pro or LLM.KimiK3)
        {
            // OpenCode v2 has no TUI --model flag: the caller's choice is lifted out of argv
            // into the OPENCODE_CONFIG_CONTENT inline config instead.
            Assert.DoesNotContain("--model", prepared.Argv);
            Assert.Contains(
                "\"model\":\"chosen\"",
                prepared.Environment[LlmProxyZaiConfig.ConfigContentVariable]);
        }
        else
        {
            Assert.Contains("--model", prepared.Argv);
            Assert.Contains("chosen", prepared.Argv);
        }
    }

    [Theory]
    [MemberData(nameof(StoryTrackingLaunches))]
    public async Task StoryTracking_DisabledDoesNotSupplyAnInitialPrompt(LLM llm, string? envName)
    {
        var prepared = await CreateService(storyTrackingSettings: () => new Settings
            { CreateVibeStoryTracking = false })
            .PrepareSessionAsync(llm, envName, null);

        Assert.DoesNotContain("create_board_card", prepared.LaunchCommand);
        Assert.DoesNotContain(prepared.Argv!, arg => arg.Contains("VibeRails:"));
    }

    [Theory]
    [InlineData(null, false, false)]
    [InlineData(null, false, true)]
    [InlineData(null, true, false)]
    [InlineData(null, true, true)]
    [InlineData("saved-tracking-env", false, false)]
    [InlineData("saved-tracking-env", false, true)]
    [InlineData("saved-tracking-env", true, false)]
    [InlineData("saved-tracking-env", true, true)]
    public async Task StoryTracking_PreservesSummaryPrecedenceAndExistingBoardAuthorization(
        string? envName, bool baseEnabled, bool customEnabled)
    {
        var prepared = await CreateService(storyTrackingSettings: () => new Settings
            { CreateVibeStoryTracking = baseEnabled, CreateVibeStoryTrackingCustomEnvs = customEnabled })
            .PrepareSessionAsync(LLM.Claude, envName, null, initialPrompt: "Old task", handoff: new("Continue the existing story"),
                authorizeBoardTools: true);

        Assert.Equal("--", prepared.Argv![^2]);
        Assert.Equal("Continue the existing story", prepared.Argv[^1]);
        Assert.DoesNotContain("Old task", prepared.Argv[^1]);
        Assert.DoesNotContain("Creating a story is optional", prepared.LaunchCommand);
        Assert.Contains(prepared.Argv, arg => arg.StartsWith("--allowedTools="));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \r\n\t")]
    public async Task StoryTracking_BlankInitialMessageAndSummaryUseTheDefaultPrompt(string? initialPrompt)
    {
        var prepared = await CreateService(storyTrackingSettings: () => new Settings())
            .PrepareSessionAsync(LLM.Codex, null, null, initialPrompt: initialPrompt, handoff: new(" \r\n\t"));

        Assert.Equal(VibeStoryTrackingPrompt.Guidance, prepared.Argv![^1]);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task StoryTracking_BoardAndAutomationPromptsRemainUnchanged(bool baseEnabled, bool customEnabled)
    {
        var card = new BoardCardRecord("card_1", "/p", 12, "col_build", 0, "Fix prompts", "Keep custom instructions",
            "base:codex", "medium", null, [], false, 0, DateTime.UtcNow, DateTime.UtcNow);
        var prompts = new[]
        {
            BoardPromptComposer.Compose(card, "Build", "codex", null),
            BoardPromptComposer.ComposeDiscussion(card, null, "Explain this task"),
            BoardPromptComposer.Compose(card, "Review", "codex", null, intent: "code_review"),
            BoardPromptComposer.ComposeAutomationPrompt("VB-12", "Implement this task"),
            BoardPromptComposer.ComposeAutomationPrompt("VB-12", "Review this task", "code_review"),
            BoardPromptComposer.ComposeStandaloneAutomationPrompt(null)
        };
        var service = CreateService(storyTrackingSettings: () => new Settings
            { CreateVibeStoryTracking = baseEnabled, CreateVibeStoryTrackingCustomEnvs = customEnabled });
        foreach (var envName in new string?[] { null, "saved-tracking-env" })
        foreach (var prompt in prompts)
        {
            var prepared = await service.PrepareSessionAsync(LLM.Codex, envName, null, initialPrompt: prompt);

            Assert.Equal(prompt, prepared.Argv![^1]);
            Assert.DoesNotContain("Creating a story is optional", prepared.LaunchCommand);
        }
    }

    [Fact]
    public async Task StoryTracking_RechecksSavedSettingsForEachNewLaunch()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"viberails-story-launch-{Guid.NewGuid():N}");
        try
        {
            using var store = new SettingsFile(Path.Combine(directory, "settings.json"));
            store.Save(new Settings());
            var service = CreateService(storyTrackingSettings: store.LoadFresh);
            var enabled = await service.PrepareSessionAsync(LLM.Codex, null, null);
            Assert.Contains("create_board_card", enabled.Argv![^1]);
            var customDisabled = await service.PrepareSessionAsync(LLM.Codex, "saved-tracking-env", null);
            Assert.Equal(new[] { "--config", VibeRailsMcpApproval }, customDisabled.Argv);

            // A separate root saves the setting after this service has already launched a CLI.
            using var otherRoot = new SettingsFile(Path.Combine(directory, "settings.json"));
            otherRoot.Save(new Settings { CreateVibeStoryTracking = false, CreateVibeStoryTrackingCustomEnvs = true });
            var disabled = await service.PrepareSessionAsync(LLM.Codex, null, null);
            Assert.Equal(new[] { "--config", VibeRailsMcpApproval }, disabled.Argv);
            Assert.DoesNotContain("create_board_card", disabled.LaunchCommand);
            var legacyLaunch = await service.PrepareSessionAsync(LLM.Codex, "saved-tracking-env", null);
            Assert.Equal(new[] { "--config", VibeRailsMcpApproval }, legacyLaunch.Argv);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task StoryTracking_DoesNotApplyToPlainShells()
    {
        var prepared = await CreateService(storyTrackingSettings: () => throw new InvalidOperationException())
            .PrepareSessionAsync(LLM.Shell, null, null);
        Assert.Empty(prepared.LaunchCommand);
        Assert.Null(prepared.Argv);
    }
}
