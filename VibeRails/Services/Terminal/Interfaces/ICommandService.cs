using VibeRails.DTOs;

namespace VibeRails.Services.Terminal;

/// <summary>The exact text accepted at launch and the separately rendered, mandatory card references.</summary>
public sealed record SessionHandoff(string Text, string? SourceSessionId = null, string CardReferences = "");

public interface ICommandService
{
    /// <summary>
    /// Build the CLI command string and environment dictionary.
    /// Shared by both CLI and Web paths.
    /// </summary>
    Task<PreparedTerminalSession> PrepareSessionAsync(
        LLM llm, string? envName, string[]? extraArgs, string? initialPrompt = null, SessionHandoff? handoff = null,
        string? sessionId = null, bool authorizeBoardTools = false, Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? resolveContext = null);
    /// <summary>Saved definitions already snapshot their nudge/context composition.</summary>
    Task<PreparedTerminalSession> PrepareLaunchSessionAsync(LLM llm, string? envName, string[]? extraArgs,
        string? initialPrompt = null, SessionHandoff? handoff = null, string? sessionId = null, bool authorizeBoardTools = false,
        Func<bool, Task<IReadOnlyList<ContextLevels.Level>>>? resolveContext = null, bool contextIncluded = false) =>
        PrepareSessionAsync(llm, envName, extraArgs, initialPrompt, handoff, sessionId, authorizeBoardTools, resolveContext);
}
