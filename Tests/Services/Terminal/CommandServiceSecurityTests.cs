using System.Text.Json;
using VibeRails.DTOs;
using VibeRails.Services;
using VibeRails.Services.LlmClis;
using Xunit;

namespace Tests.Services.Terminal;

public partial class CommandServiceTests
{
    [Theory]
    [InlineData(LLM.Claude)]
    [InlineData(LLM.Codex)]
    [InlineData(LLM.Grok46)]
    public async Task UntrustedSummaryIsAlwaysAPositionalArgument(LLM llm)
    {
        const string summary = "--config=untrusted --settings=hooks";
        var prepared = await CreateService().PrepareSessionAsync(llm, null, null, handoff: new(summary));
        Assert.Equal("--", prepared.Argv![^2]);
        Assert.Equal(summary, prepared.Argv[^1]);
        // Quoted on Windows: PowerShell consumes a bare -- before a .ps1 shim runs (VIBE-319).
        Assert.Contains($" {VibeRails.Utils.ShellArgSanitizer.EscapeArg("--")} ", prepared.LaunchCommand);
    }

    [Theory]
    [InlineData(LLM.OpenCode)]
    [InlineData(LLM.Copilot)]
    [InlineData(LLM.Antigravity)]
    public async Task NamedPromptClisRejectOptionLookingMessages(LLM llm)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => CreateService().PrepareSessionAsync(llm, null, null, initialPrompt: "  --config=untrusted"));
    }

    [Fact]
    public void PublicJsonCannotGrantBoardTools()
    {
        var request = JsonSerializer.Deserialize("{\"cli\":\"claude\",\"authorizeBoardTools\":true}", AppJsonSerializerContext.Default.StartTerminalRequest);
        Assert.False(request!.AuthorizeBoardTools);
        var json = JsonSerializer.Serialize(new StartTerminalRequest(AuthorizeBoardTools: true), AppJsonSerializerContext.Default.StartTerminalRequest);
        Assert.DoesNotContain("authorizeBoardTools", json, StringComparison.OrdinalIgnoreCase);
    }
}
