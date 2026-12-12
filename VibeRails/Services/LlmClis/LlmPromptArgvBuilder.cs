using VibeRails.DTOs;

namespace VibeRails.Services.LlmClis;

internal static class LlmPromptArgvBuilder
{
    /// <summary>
    /// Appends an initial prompt to a CLI argv list using the per-LLM convention.
    /// Copilot consumes the prompt via <c>--interactive=&lt;text&gt;</c>; Antigravity (agy)
    /// via <c>--prompt-interactive=&lt;text&gt;</c> (it has no positional-prompt form); OpenCode
    /// via <c>--prompt=&lt;text&gt;</c> (its TUI treats a positional arg as the project path);
    /// native Grok and every other CLI take the prompt as a trailing positional argument
    /// (Grok's <c>-p</c> is headless and must not be used for a TUI tab).
    ///
    /// Called only from CommandService.PrepareSessionAsync (whose shell-string branch mirrors
    /// the same switch). Spawning routes deliberately stopped appending the prompt themselves:
    /// PromptPlaceholderService resolution ({{step:...}} runs a shell command) must happen
    /// exactly once, in the process that owns the PTY, which is where PrepareSessionAsync runs.
    /// </summary>
    public static void AppendInitialPrompt(List<string> argv, LLM llm, string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return;

        ValidatePrompt(llm, prompt);

        if (llm == LLM.Copilot)
            argv.Add($"--interactive={prompt}");
        else if (llm == LLM.Antigravity)
            argv.Add($"--prompt-interactive={prompt}");
        else if (llm == LLM.OpenCode || llm == LLM.Glm52 || llm == LLM.Glm53 || llm == LLM.Glm54 || llm == LLM.DeepSeekV4Pro || llm == LLM.KimiK3)
            argv.Add($"--prompt={prompt}");
        else
        {
            argv.Add("--");
            argv.Add(prompt);
        }
    }

    /// <summary>
    /// Claude, Codex and Grok take the prompt after an end-of-options marker, so it may start with
    /// a dash. On Windows the typed launch quotes that marker (<c>'--'</c>): a bare one is consumed
    /// by PowerShell before a <c>.ps1</c> shim runs, which made the exemption unsound (VIBE-319).
    /// The argv path passes it as data and needs no quoting.
    /// </summary>
    internal static void ValidatePrompt(LLM llm, string prompt)
    {
        if (LooksLikeOption(llm, prompt))
            throw new ArgumentException("The initial message cannot start with '-' for this CLI.");
    }

    internal static bool LooksLikeOption(LLM llm, string prompt) =>
        llm is not (LLM.Claude or LLM.Codex or LLM.Grok46) && prompt.TrimStart().StartsWith('-');
}
