namespace Blitztext.Core.Codeword;

// NEIF-Anpassung: natural conversation with Claude Code in the codeword mode. claude-speak tells
// through speak-state.json what it does: while it speaks, the user may talk into it (barge-in:
// Blitztext interrupts the speech output and records for that session); for a while after it
// finished or was interrupted, the user may answer without the codeword.

public enum SpeakState
{
    Unknown,
    Speaking,
    Finished,
    Interrupted,
}

/// <summary>The last state claude-speak reported, for <see cref="Session"/>.</summary>
public sealed record SpeakStatus(string Session, SpeakState State, DateTime UpdatedUtc);

public enum ConversationKind
{
    /// <summary>claude-speak speaks: own speech interrupts it and is recorded for its session.</summary>
    BargeIn,
    /// <summary>claude-speak finished (or was interrupted) a moment ago: own speech is an answer.</summary>
    FollowUp,
}

/// <summary>Own speech now starts a recording for <see cref="Session"/> without the codeword.</summary>
/// <param name="Remaining">For <see cref="ConversationKind.FollowUp"/>: how long the window stays open.</param>
public sealed record ConversationOpening(ConversationKind Kind, string Session, TimeSpan Remaining, DateTime StatusUpdatedUtc);

public static class Conversation
{
    /// <summary>"Speaking" older than this is a leftover (claude-speak ended without saying so), not speech.</summary>
    public static readonly TimeSpan SpeakingStaleAfter = TimeSpan.FromMinutes(2);

    // Barge-in is decided on the live windows (1.5 s every 0.5 s) while claude-speak speaks through
    // the speakers. Its echo alone scored -0.03 to 0.18 in the live log; other voices alone up to 0.27
    // on such windows; the user talking over it 0.30 (whole segment) – a mix like the overlap test,
    // where windows of the user with a voice half as loud had a median of 0.23 and 0.46 at 90 %.
    // One window at BargeInSureThreshold, or two in a row at BargeInThreshold, interrupt: the second
    // keeps a single stray echo window above 0.27 from interrupting, at the cost of half a second.

    /// <summary>While claude-speak speaks: two live windows in a row at least this similar interrupt it.</summary>
    public const double BargeInThreshold = 0.28;

    /// <summary>While claude-speak speaks: one live window at least this similar interrupts it at once.</summary>
    public const double BargeInSureThreshold = 0.40;

    /// <summary>Whether the latest live window (with the one before, null when there is none) is the user talking into the speech output.</summary>
    public static bool IsBargeIn(double similarity, double? previousSimilarity) =>
        similarity >= BargeInSureThreshold || similarity >= BargeInThreshold && previousSimilarity >= BargeInThreshold;
    public const int DefaultFollowUpSeconds = 30;
    public const int MaxFollowUpSeconds = 600;

    /// <summary>The follow-up window, or the default when the setting is out of range (0 turns it off).</summary>
    public static TimeSpan FollowUpWindow(int configuredSeconds) =>
        TimeSpan.FromSeconds(configuredSeconds is >= 0 and <= MaxFollowUpSeconds ? configuredSeconds : DefaultFollowUpSeconds);

    /// <summary>
    /// Whether own speech starts a recording without the codeword at <paramref name="nowUtc"/>.
    /// A status from before <paramref name="consumedUntilUtc"/> (the start of the last recording)
    /// opens nothing: its window was used already.
    /// </summary>
    public static ConversationOpening? Evaluate(SpeakStatus? status, DateTime nowUtc, TimeSpan followUp, DateTime consumedUntilUtc)
    {
        if (status is null || string.IsNullOrWhiteSpace(status.Session) || status.UpdatedUtc <= consumedUntilUtc) return null;
        var age = nowUtc - status.UpdatedUtc;
        // A clock a little ahead (another process wrote it) counts as just now.
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        return status.State switch
        {
            SpeakState.Speaking when age < SpeakingStaleAfter =>
                new ConversationOpening(ConversationKind.BargeIn, status.Session, TimeSpan.Zero, status.UpdatedUtc),
            SpeakState.Finished or SpeakState.Interrupted when age < followUp =>
                new ConversationOpening(ConversationKind.FollowUp, status.Session, followUp - age, status.UpdatedUtc),
            _ => null,
        };
    }
}
