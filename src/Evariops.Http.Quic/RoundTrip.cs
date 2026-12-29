namespace Evariops.Http.Quic;

/// <summary>How long a packet takes to the client and its answer back, by those that came (RFC 9002, 5). In microseconds.</summary>
internal sealed class RoundTrip
{
    /// <summary>The least time that is worth a timer.</summary>
    public const int Granularity = 1_000;

    private const int First = 333_000; // what a path is taken for that nothing is known of

    private long _least = long.MaxValue;
    private bool _isKnown;

    public long Latest { get; private set; } = First;

    public long Smoothed { get; private set; } = First;

    public long Variation { get; private set; } = First / 2;

    /// <summary>Since when anything is known, or <see cref="long.MaxValue"/>.</summary>
    public long KnownSince { get; private set; } = long.MaxValue;

    /// <summary>After how long a packet is lost, when one behind it has come (6.1.2).</summary>
    public long LostAfter => Math.Max(Math.Max(Latest, Smoothed) * 9 / 8, Granularity);

    /// <summary>How long the client is waited for before it is asked whether it is there (6.2.1), but for what it may wait itself.</summary>
    public long Patience => Smoothed + Math.Max(4 * Variation, Granularity);

    /// <summary>A packet had its answer.</summary>
    /// <param name="time">After how long.</param>
    /// <param name="delay">What the client says that it waited of that.</param>
    /// <param name="now">The time.</param>
    public void Take(long time, long delay, long now)
    {
        Latest = Math.Max(time, 1);
        _least = Math.Min(_least, Latest);
        if (!_isKnown)
        {
            (_isKnown, KnownSince) = (true, now);
            (Smoothed, Variation) = (Latest, Latest / 2);
            return;
        }

        long adjusted = Latest >= _least + delay ? Latest - delay : Latest; // a client that says more than can be is not believed
        Variation = (3 * Variation + Math.Abs(Smoothed - adjusted)) / 4;
        Smoothed = (7 * Smoothed + adjusted) / 8;
    }

    /// <summary>The path has been of no use for long, and may be another now (5.2).</summary>
    public void Doubt() => _least = long.MaxValue;
}
