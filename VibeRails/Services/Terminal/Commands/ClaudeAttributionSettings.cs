using System.Text;
using System.Text.Json;

namespace VibeRails.Services.Terminal;

/// <summary>
/// Turns Claude Code's attribution off for every Claude launch VibeRails makes: no
/// "🤖 Generated with Claude Code" line at the end of a pull request description, no
/// <c>Co-Authored-By</c> trailer and no claude.ai session link. A pull request body goes from
/// <c>gh pr create</c> straight to GitHub, so no git hook ever sees it; Claude Code's own
/// <c>attribution</c> setting is the only place to stop it. Git Guard's commit-msg cleanup
/// (<c>CommitMessageCoAuthorCleaner</c>) still strips the commit trailers that sessions started
/// outside VibeRails write.
///
/// The setting travels as session-only <c>--settings</c> JSON, which Claude Code layers over the
/// user's settings files without writing any of them, so custom environments
/// (<c>CLAUDE_CONFIG_DIR</c>) get it too. Claude Code keeps only the last <c>--settings</c> value,
/// so inline JSON already in argv (a launch preset's <c>fastMode</c>, or the user's own) gets the
/// key merged into it instead of a second flag. A value that already sets <c>attribution</c> is
/// the caller's explicit choice and is kept, as is a settings file path, which this does not read.
/// </summary>
public static class ClaudeAttributionSettings
{
    private const string SettingsFlag = "--settings";
    private const string SettingsPrefix = SettingsFlag + "=";
    private const string AttributionKey = "attribution";

    /// <summary>Same bound as the Antigravity session settings: inline JSON, not a settings file.</summary>
    internal const int MaxSettingsChars = 8 * 1024;

    /// <summary>The value added when argv carries no <c>--settings</c> of its own.</summary>
    internal static readonly string SettingsJson = Serialize(existing: null);

    public static string[] Apply(LLM llm, string[] arguments)
    {
        if (llm != LLM.Claude)
            return arguments;

        var (flagIndex, valueIndex, prefix, value) = FindLastSettings(arguments);
        if (flagIndex < 0)
        {
            var result = new List<string>(arguments.Length + 2);
            result.AddRange(arguments);
            var delimiter = result.IndexOf("--");
            result.InsertRange(delimiter < 0 ? result.Count : delimiter, [SettingsFlag, SettingsJson]);
            return result.ToArray();
        }

        // A dangling --settings is left for Claude Code to report, as it always was.
        if (valueIndex < 0 || value is null || TryMerge(value) is not { } merged)
            return arguments;

        var updated = (string[])arguments.Clone();
        updated[valueIndex] = prefix + merged;
        return updated;
    }

    /// <summary>
    /// The last <c>--settings</c> before the <c>--</c> delimiter, in either the separate or the
    /// <c>=</c> form. Claude Code's option parser keeps the last value of a repeated flag.
    /// </summary>
    private static (int FlagIndex, int ValueIndex, string Prefix, string? Value) FindLastSettings(string[] arguments)
    {
        var last = (FlagIndex: -1, ValueIndex: -1, Prefix: "", Value: (string?)null);
        for (var i = 0; i < arguments.Length; i++)
        {
            var arg = arguments[i];
            if (arg == "--")
                break;
            if (arg == SettingsFlag)
            {
                if (i + 1 < arguments.Length && arguments[i + 1] != "--")
                {
                    last = (i, i + 1, "", arguments[i + 1]);
                    i++;
                }
                else
                {
                    last = (i, -1, "", null);
                }
                continue;
            }
            if (arg.StartsWith(SettingsPrefix, StringComparison.Ordinal))
                last = (i, i, SettingsPrefix, arg[SettingsPrefix.Length..]);
        }
        return last;
    }

    /// <summary>
    /// <paramref name="value"/> with attribution turned off, or null to leave it as it is: a file
    /// path, JSON that is not an object, or an object that already chooses its attribution.
    /// </summary>
    private static string? TryMerge(string value)
    {
        var trimmed = value.TrimStart('﻿').Trim();
        if (!trimmed.StartsWith('{') || trimmed.Length > MaxSettingsChars)
            return null;

        try
        {
            // JsonDocument rather than JsonNode: a duplicate property (valid JSON, last wins in
            // Claude Code's parser) must not throw while a launch is being prepared.
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.NameEquals(AttributionKey))
                    return null;
            }

            var merged = Serialize(document.RootElement);
            return merged.Length > MaxSettingsChars ? null : merged;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The object form, never <c>"attribution": false</c>: older Claude Code versions reject a
    /// boolean there and then ignore the whole settings value, fastMode included.
    /// </summary>
    private static string Serialize(JsonElement? existing)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            if (existing is { } root)
            {
                foreach (var property in root.EnumerateObject())
                    property.WriteTo(writer);
            }
            writer.WriteStartObject(AttributionKey);
            writer.WriteString("commit", "");
            writer.WriteString("pr", "");
            writer.WriteBoolean("sessionUrl", false);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}
