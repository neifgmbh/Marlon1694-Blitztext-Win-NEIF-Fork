namespace Blitztext.Core.Codeword;

/// <summary>
/// NEIF-Anpassung: the real-time second after a recognized closing word ("Over", "Abbrechen").
/// Recognition takes a moment, after which the queued audio is fed in a burst: on the stream's
/// own clock the second would be over before the pill could show its bar. This clock starts when
/// the closing word is recognized, and again while the user speaks on (until a new segment
/// decides anew); the recording ends only when both this second and the stream's are over.
/// </summary>
public sealed class ClosingClock(TimeSpan wait)
{
    private DateTime? _since;
    private object? _key;

    /// <param name="pending">What is pending (e.g. segment number and word); null when nothing is.</param>
    public void Update(object? pending, bool speechOngoing, DateTime now)
    {
        if (pending is null)
        {
            _since = null;
            _key = null;
            return;
        }
        if (!Equals(_key, pending) || speechOngoing)
        {
            _key = pending;
            _since = now;
        }
    }

    /// <summary>Time left on the clock; zero when nothing is pending or it is over.</summary>
    public TimeSpan Remaining(DateTime now)
    {
        if (_since is not { } since) return TimeSpan.Zero;
        var left = wait - (now - since);
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }
}