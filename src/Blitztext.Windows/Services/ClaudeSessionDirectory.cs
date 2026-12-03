using System.Diagnostics;
using System.Text.Json;
using Blitztext.Speech;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: which Claude Code sessions run, and which one the user activated as the target
// of the codeword mode. Both files belong to the Claude Code hooks; Blitztext only reads them,
// fresh for every codeword (no cache: sessions come and go, the target is changed from outside).

/// <summary>
/// Reads <c>%USERPROFILE%\.claude\hooks\session-names.json</c> (session id → name, pid, seen) and
/// <c>voice-target.json</c> (<c>{"name":"V7","session_id":"…","setUtc":"…"}</c>). A session
/// runs when its pid belongs to a process whose name starts with "claude" – that also covers
/// "claude.exe.old.N", which Claude Code's auto-update leaves running.
/// </summary>
public static class ClaudeSessionDirectory
{
    public static string HooksDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "hooks");

    public static string SessionNamesFile => Path.Combine(HooksDirectory, "session-names.json");

    public static string VoiceTargetFile => Path.Combine(HooksDirectory, "voice-target.json");

    private sealed record Entry(string SessionId, string Name, int Pid, DateTime Seen);

    /// <summary>The running sessions and the activated target; throws when a file is unreadable.</summary>
    public static CodewordSessions Read()
    {
        var running = ReadSessionNames().Where(e => IsClaude(e.Pid)).ToList();
        // A name can be given again after a while: the newest running session with it counts.
        var names = running.OrderByDescending(e => e.Seen).Select(e => e.Name)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
        var (target, note) = ActiveTarget(running);
        return new CodewordSessions(names, target, note);
    }

    private static List<Entry> ReadSessionNames()
    {
        if (!File.Exists(SessionNamesFile)) throw new FileNotFoundException($"Keine Session-Zuordnung gefunden: {SessionNamesFile}", SessionNamesFile);
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(SessionNamesFile));
            var entries = new List<Entry>();
            foreach (var property in document.RootElement.EnumerateObject())
            {
                var value = property.Value;
                if (value.ValueKind != JsonValueKind.Object) continue;
                var name = value.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() ?? "" : "";
                var pid = value.TryGetProperty("pid", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var id) ? id : 0;
                var seen = value.TryGetProperty("seen", out var s) && s.ValueKind == JsonValueKind.String && s.TryGetDateTime(out var at) ? at : DateTime.MinValue;
                // Entries without pid cannot be told running; claude-inject could not reach them either.
                if (name.Length > 0 && pid > 0) entries.Add(new Entry(property.Name, name, pid, seen));
            }
            return entries;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Session-Zuordnung nicht lesbar ({SessionNamesFile}): {ex.Message}", ex);
        }
    }

    private static (string? Target, string Note) ActiveTarget(List<Entry> running)
    {
        if (!File.Exists(VoiceTargetFile)) return (null, "none activated");
        string? name;
        string? sessionId;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(VoiceTargetFile));
            var root = document.RootElement;
            name = root.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            sessionId = root.TryGetProperty("session_id", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Ziel-Session nicht lesbar ({VoiceTargetFile}): {ex.Message}", ex);
        }
        // The session id is exact: a name can be given to a new session later. The name counts only without an id.
        if (!string.IsNullOrWhiteSpace(sessionId))
        {
            return running.FirstOrDefault(e => e.SessionId == sessionId) is { } byId
                ? (byId.Name, $"{byId.Name} (activated, runs)")
                : (null, $"{name ?? "?"} activated, but that session does not run");
        }
        if (!string.IsNullOrWhiteSpace(name)
            && running.Where(e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.Seen).FirstOrDefault() is { } byName)
        {
            return (byName.Name, $"{byName.Name} (activated by name, runs)");
        }
        return (null, $"{name ?? "?"} activated, but it does not run");
    }

    private static bool IsClaude(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                && !process.ProcessName.StartsWith("claude-", StringComparison.OrdinalIgnoreCase);
        }
        catch (ArgumentException)
        {
            // No process with this pid: the session has ended.
            return false;
        }
        catch (InvalidOperationException)
        {
            // Ended while being looked at.
            return false;
        }
    }
}
