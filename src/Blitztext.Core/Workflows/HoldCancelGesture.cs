namespace Blitztext.Core.Workflows;

// NEIF-Anpassung: cancel gesture for hold mode.

/// <summary>
/// The cancel gesture of hold mode. The shortcut breaks as soon as its first key goes up; when the
/// remaining keys follow within <see cref="CancelAfter"/>, the dictation is pasted as usual. When the
/// rest is held for that long, the dictation is thrown away. Transcription may start at the first
/// release already; only the paste waits for the decision.
///
/// Pure bookkeeping: times are monotonic seconds passed in by the caller, so tests control the clock.
/// </summary>
public sealed class HoldCancelGesture
{
    public enum State
    {
        /// <summary>The first key went up; waiting for the rest or for the time to run out.</summary>
        Deciding,
        /// <summary>All keys went up in time: paste.</summary>
        Confirmed,
        /// <summary>The rest was held for <see cref="CancelAfter"/>: discard.</summary>
        Cancelled,
    }

    /// <param name="firstReleaseAt">When the first key of the shortcut went up.</param>
    /// <param name="cancelAfter">How long the remaining keys must be held to cancel, in seconds; above zero.</param>
    public HoldCancelGesture(double firstReleaseAt, double cancelAfter)
    {
        if (!(cancelAfter > 0)) throw new ArgumentOutOfRangeException(nameof(cancelAfter), cancelAfter, "must be above zero");
        FirstReleaseAt = firstReleaseAt;
        CancelAfter = cancelAfter;
    }

    public double FirstReleaseAt { get; }
    public double CancelAfter { get; }
    public State Current { get; private set; } = State.Deciding;

    /// <summary>When holding on turns into a cancel.</summary>
    public double CancelAt => FirstReleaseAt + CancelAfter;

    public bool IsDecided => Current != State.Deciding;

    /// <summary>
    /// The last key of the shortcut went up at <paramref name="at"/>. In time it confirms; at or after
    /// <see cref="CancelAt"/> it cancels, even if the clock check came later than the release.
    /// </summary>
    public State AllKeysReleased(double at)
    {
        if (IsDecided) return Current;
        Current = at < CancelAt ? State.Confirmed : State.Cancelled;
        return Current;
    }

    /// <summary>The clock moved on to <paramref name="now"/> with keys still held.</summary>
    public State Update(double now)
    {
        if (IsDecided) return Current;
        if (now >= CancelAt) Current = State.Cancelled;
        return Current;
    }

    /// <summary>How far the hold has come towards a cancel, 0 to 1.</summary>
    public double Progress(double now) =>
        Current == State.Cancelled ? 1 : Math.Clamp((now - FirstReleaseAt) / CancelAfter, 0, 1);
}
