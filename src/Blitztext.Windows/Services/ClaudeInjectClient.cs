using System.Diagnostics;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: delivers a codeword dictation into a running Claude Code session through the
// tool "claude-inject", which types it into the session's console like the user would.

/// <summary>Result of one call of claude-inject.</summary>
public sealed record ClaudeInjectResult(int ExitCode, string Output, string Error)
{
    public bool Succeeded => ExitCode == 0;
}

/// <summary>
/// Runs claude-inject <c>--session &lt;name&gt; --text &lt;text&gt;</c> to deliver. With <see cref="DryRun"/> nothing is delivered; the planned call
/// is only logged.
/// </summary>
public sealed class ClaudeInjectClient(string toolPath)
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Where claude-inject is installed unless the settings name another path.</summary>
    public static string DefaultToolPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "tools", "claude-inject", "bin", "out", "claude-inject.exe");

    public string ToolPath { get; } = toolPath;

    public bool DryRun { get; init; }

    /// <summary>Types <paramref name="text"/> into <paramref name="session"/> and presses Enter.</summary>
    public ClaudeInjectResult Send(string session, string text)
    {
        if (DryRun)
        {
            Log.Info($"Codeword (dry run): would call claude-inject --session {session} --text <{text.Length} characters>");
            return new ClaudeInjectResult(0, "", "");
        }
        return Run(["--session", session, "--text", text]);
    }

    private ClaudeInjectResult Run(IReadOnlyList<string> arguments)
    {
        if (!File.Exists(ToolPath)) throw new FileNotFoundException($"claude-inject nicht gefunden: {ToolPath}", ToolPath);
        var start = new ProcessStartInfo(ToolPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"claude-inject konnte nicht gestartet werden: {ToolPath}");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(CallTimeout))
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { /* ended meanwhile */ }
            throw new TimeoutException($"claude-inject hat nach {CallTimeout.TotalSeconds:F0} s nicht geantwortet.");
        }
        return new ClaudeInjectResult(process.ExitCode, output.GetAwaiter().GetResult(), error.GetAwaiter().GetResult());
    }
}
