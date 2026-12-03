using System.Globalization;
using System.Text.Json;
using Blitztext.Core.Codeword;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: natural conversation in the codeword mode. claude-speak writes what it does to
// speak-state.json; Blitztext reads it (fresh each time) and can ask it to stop through a named event.

/// <summary>
/// Reads <c>%USERPROFILE%\.claude\hooks\speak-state.json</c>
/// (<c>{"session":"V7","state":"speaking"|"finished"|"interrupted","updatedUtc":"…"}</c>) and sets
/// <see cref="InterruptSignalName"/>, which claude-speak watches: it stops, writes "interrupted" and
/// resets the event itself.
/// </summary>
public static class ClaudeSpeakState
{
    public const string InterruptSignalName = @"Local\ClaudeSpeakInterrupt";

    public static string StateFile => Path.Combine(ClaudeSessionDirectory.HooksDirectory, "speak-state.json");

    // Manual reset: stays set until claude-speak has seen it.
    private static readonly EventWaitHandle Interrupt = new(false, EventResetMode.ManualReset, InterruptSignalName);

    /// <summary>The last reported state; null without the file. Throws when it stays locked or is unreadable.</summary>
    public static SpeakStatus? Read()
    {
        if (!File.Exists(StateFile)) return null;
        string json;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                // claude-speak may be writing it right now: share everything, retry briefly.
                using var stream = new FileStream(StateFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                json = reader.ReadToEnd();
                break;
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 3)
            {
                Thread.Sleep(20);
            }
        }
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var session = root.TryGetProperty("session", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() ?? "" : "";
            var state = root.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            var updated = root.TryGetProperty("updatedUtc", out var u) && u.ValueKind == JsonValueKind.String
                && DateTime.TryParse(u.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
                ? at
                : throw new InvalidDataException("speak-state.json ohne gültiges updatedUtc.");
            var kind = state?.ToLowerInvariant() switch
            {
                "speaking" => SpeakState.Speaking,
                "finished" => SpeakState.Finished,
                "interrupted" => SpeakState.Interrupted,
                _ => SpeakState.Unknown,
            };
            return new SpeakStatus(session, kind, updated);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"speak-state.json nicht lesbar: {ex.Message}", ex);
        }
    }

    /// <summary>Asks claude-speak to stop speaking now.</summary>
    public static void RequestInterrupt(string session)
    {
        Interrupt.Set();
        Log.Info($"Codeword: asked claude-speak to stop ({InterruptSignalName}) for session {session}.");
    }
}
