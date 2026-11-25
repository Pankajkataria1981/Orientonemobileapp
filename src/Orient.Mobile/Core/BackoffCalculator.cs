namespace Orient.Mobile.Core;

/// <summary>
/// Exponential backoff with "full jitter" bounded between a floor and a cap (ARCHITECTURE §6.6: 30 s → 15 min).
/// Pure logic, no platform dependencies.
/// </summary>
public sealed class BackoffCalculator
{
    public static readonly TimeSpan DefaultMin = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan DefaultMax = TimeSpan.FromMinutes(15);

    private readonly TimeSpan _min;
    private readonly TimeSpan _max;
    private readonly Func<double> _random;

    public BackoffCalculator() : this(DefaultMin, DefaultMax, null) { }

    /// <param name="random">Returns a value in [0,1). Injected for deterministic tests.</param>
    public BackoffCalculator(TimeSpan min, TimeSpan max, Func<double>? random)
    {
        if (min <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(min));
        if (max < min) throw new ArgumentOutOfRangeException(nameof(max));
        _min = min;
        _max = max;
        _random = random ?? Random.Shared.NextDouble;
    }

    /// <summary>Upper bound of the delay for the given attempt number (1 = first failure).</summary>
    public TimeSpan Ceiling(int attempt)
    {
        if (attempt < 1) attempt = 1;
        // min * 2^(attempt-1), computed in double to avoid overflow, capped at max.
        var seconds = _min.TotalSeconds * Math.Pow(2, Math.Min(attempt - 1, 30));
        return TimeSpan.FromSeconds(Math.Min(seconds, _max.TotalSeconds));
    }

    /// <summary>Delay before the next attempt: uniformly random in [min, ceiling(attempt)].</summary>
    public TimeSpan NextDelay(int attempt)
    {
        var ceiling = Ceiling(attempt).TotalSeconds;
        var floor = _min.TotalSeconds;
        var r = Math.Clamp(_random(), 0, 1);
        return TimeSpan.FromSeconds(floor + (ceiling - floor) * r);
    }

    public DateTime NextAttemptUtc(int attempt, DateTime nowUtc) => nowUtc + NextDelay(attempt);
}
