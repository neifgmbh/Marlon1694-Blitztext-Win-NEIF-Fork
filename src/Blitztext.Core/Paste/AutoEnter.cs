using System.Text.RegularExpressions;

namespace Blitztext.Core.Paste;

// NEIF-Anpassung: automatic Enter after a dictation, only in Claude Code.

/// <summary>
/// Decides whether Enter follows a pasted dictation. Only Claude Code in Windows Terminal gets it:
/// Claude Code puts a status symbol in front of the window title (stars when ready or working, a
/// circle or Braille spinner while busy).
/// </summary>
public static partial class AutoEnter
{
    [GeneratedRegex("^[✳✻✽✶✢·◐◓◑◒⠀-⣿] ")]
    private static partial Regex ClaudeCodeTitle();

    /// <summary>True for a Windows Terminal window whose title starts with a Claude Code status symbol.</summary>
    /// <param name="processName">Executable name, with or without ".exe", any case.</param>
    public static bool IsClaudeCodeTerminal(string? processName, string? title)
    {
        if (string.IsNullOrEmpty(processName) || string.IsNullOrEmpty(title)) return false;
        var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName;
        return string.Equals(name, "WindowsTerminal", StringComparison.OrdinalIgnoreCase) && ClaudeCodeTitle().IsMatch(title);
    }

    public sealed record Decision(bool PressEnter, string Reason);

    /// <summary>
    /// The decision once the paste has settled.
    /// </summary>
    /// <param name="tracked">The clipboard service could watch the target read the dictation.</param>
    /// <param name="readCount">How often the target read the dictation off the clipboard; 0 means the paste went nowhere.</param>
    /// <param name="settledEarly">The wait ended early because a new paste started or Blitztext quits.</param>
    /// <param name="userActedSince">Keys were typed or clicks made after the paste.</param>
    /// <param name="sameWindowInFront">The window pasted into is still in front.</param>
    /// <param name="stillClaudeCode">That window still looks like Claude Code.</param>
    public static Decision AfterPaste(bool tracked, int readCount, bool settledEarly, bool userActedSince, bool sameWindowInFront, bool stillClaudeCode)
    {
        if (!tracked) return new(false, "the paste could not be tracked (clipboard not offered lazily)");
        if (readCount == 0) return new(false, "the terminal never read the dictation");
        if (settledEarly) return new(false, "the paste was settled early (new paste or quit)");
        if (userActedSince) return new(false, "keys were typed or clicks made after the paste");
        if (!sameWindowInFront) return new(false, "another window is in front now");
        if (!stillClaudeCode) return new(false, "the window no longer looks like Claude Code");
        return new(true, "paste landed in Claude Code");
    }
}
