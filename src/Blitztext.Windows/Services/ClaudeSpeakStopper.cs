using System.ComponentModel;
using System.Diagnostics;

namespace Blitztext.Windows.Services;

// NEIF-Anpassung: a recording ends running speech output of Claude Code.

/// <summary>
/// Ends every running "claude-speak" process when a recording starts. Speech output from it would
/// otherwise be picked up by the microphone and dictated along; it also is no longer wanted once
/// the user starts to answer.
/// </summary>
public static class ClaudeSpeakStopper
{
    public const string ProcessName = "claude-speak";

    /// <summary>Runs off the UI thread; listing processes takes a moment.</summary>
    public static void StopAllInBackground() => _ = Task.Run(() =>
    {
        try
        {
            StopAll();
        }
        catch (Exception ex)
        {
            // Nobody awaits this task; an unexpected failure must still show up in the log.
            Log.Error($"Stopping {ProcessName} failed: {ex.GetType().Name}: {ex.Message}");
        }
    });

    public static void StopAll()
    {
        Process[] processes;
        try
        {
            processes = Process.GetProcessesByName(ProcessName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            Log.Error($"Could not list {ProcessName} processes: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        foreach (var process in processes)
        {
            using (process)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    Log.Info($"Stopped {ProcessName} (PID {process.Id}) for the recording");
                }
                catch (InvalidOperationException)
                {
                    // Ended on its own between listing and stopping: what we wanted anyway.
                }
                catch (Exception ex) when (ex is Win32Exception or NotSupportedException or AggregateException)
                {
                    Log.Error($"Could not stop {ProcessName} (PID {process.Id}): {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }
}
