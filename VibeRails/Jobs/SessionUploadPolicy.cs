using VibeRails.DB;
using VibeRails.Services;

namespace VibeRails.Jobs;

/// <summary>What the automatic upload does with one ended session (VIBE-388).</summary>
internal enum AutomaticUpload
{
    /// <summary>Upload it.</summary>
    Upload,
    /// <summary>Upload it only when it is linked to a Board card; otherwise skip it.</summary>
    UploadIfCardLinked,
    /// <summary>Never upload it automatically.</summary>
    Skip
}

/// <summary>
/// Which ended sessions <see cref="SessionDataDrainJob"/> sends to viberails.ai on its own
/// (VIBE-388, owner decision 2026-12-04). These are the context worth keeping and always upload:
/// a terminal tab's CLI picker (Shell included), <c>vb --env</c> and Sandbox launches, Quick Launch
/// and saved Agents, Board card sessions, and older sessions with no recorded start. Automation
/// noise does not. Action steps and Automation scripts (recorded as
/// source <c>automation</c>, Cli <c>Shell</c>) never upload, and an LLM Automation run uploads only
/// when it is linked to a Board card: a lane Code review run is linked, the launch menu's commit
/// preset is not. A share (session link, card share, review request) uploads any session through
/// its own queue; this policy never sees it.
/// </summary>
internal static class SessionUploadPolicy
{
    internal static AutomaticUpload For(string? startSource, string? cli)
    {
        if (startSource != SessionStart.AutomationSource)
            return AutomaticUpload.Upload;
        return string.Equals(cli, nameof(LLM.Shell), StringComparison.OrdinalIgnoreCase)
            ? AutomaticUpload.Skip
            : AutomaticUpload.UploadIfCardLinked;
    }
}
