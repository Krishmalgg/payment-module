using System.Collections.Concurrent;

namespace PaymentModule.Application.Features.Payments.Queries.GetPaymentStatus;

/// <summary>
/// Lets each order be checked with its gateway at most once per <see cref="MinInterval"/>, so a
/// customer pressing "refresh" repeatedly cannot flood the gateway's API (and its rate limit).
/// In between, the stored status is returned. Registered as a singleton.
/// </summary>
public sealed class ProviderCheckThrottle
{
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, DateTime> _lastCheck = new();
    private readonly Func<DateTime> _clock;

    public ProviderCheckThrottle() : this(() => DateTime.UtcNow) { }

    public ProviderCheckThrottle(Func<DateTime> clock) => _clock = clock;

    /// <summary>True when <paramref name="orderId"/> may be checked now; records the check.</summary>
    public bool TryEnter(string orderId)
    {
        var now = _clock();

        // Forget old entries now and then, so the map cannot grow without bound.
        if (_lastCheck.Count > 10_000)
        {
            foreach (var (key, at) in _lastCheck)
                if (now - at > MinInterval) _lastCheck.TryRemove(key, out _);
        }

        while (true)
        {
            if (!_lastCheck.TryGetValue(orderId, out var last))
            {
                if (_lastCheck.TryAdd(orderId, now)) return true;
                continue;
            }

            if (now - last < MinInterval) return false;
            if (_lastCheck.TryUpdate(orderId, now, last)) return true;
        }
    }
}
