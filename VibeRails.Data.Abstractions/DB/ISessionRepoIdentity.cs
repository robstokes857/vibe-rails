namespace VibeRails.DB;

/// <summary>Optional session-start snapshot. Only a lowercase digest may cross into storage.</summary>
public interface ISessionRepoIdentity
{
    /// <summary>Returns null if the working directory has no unambiguous network remote.</summary>
    Task<string?> CaptureAsync(string workingDirectory);
}
