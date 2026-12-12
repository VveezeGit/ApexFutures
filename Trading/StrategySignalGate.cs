using ApexFutures.Strategies;

namespace ApexFutures.Trading;

/// <summary>
/// Market-level signal hygiene for the shared feed. This is deliberately not an account lock
/// and must never be treated as permission to execute an order.
/// </summary>
public sealed class StrategySignalGate
{
    private sealed record AcceptedSignal(StrategySignal Signal, DateTime AcceptedUtc);

    private static readonly TimeSpan MaxSignalAge = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxFutureSkew = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromSeconds(3);
    private readonly object _sync = new();
    private readonly Dictionary<string, AcceptedSignal> _lastBySymbol = new(StringComparer.OrdinalIgnoreCase);

    public bool TryAccept(StrategySignal signal, DateTime nowUtc, out string reason, string scope = "")
    {
        reason = string.Empty;
        if (string.IsNullOrWhiteSpace(signal.Symbol) || signal.ReferencePrice <= 0)
        {
            reason = "invalid symbol or reference price";
            return false;
        }
        if (!signal.Side.Equals("Buy", StringComparison.OrdinalIgnoreCase) &&
            !signal.Side.Equals("Sell", StringComparison.OrdinalIgnoreCase))
        {
            reason = "unsupported signal side";
            return false;
        }
        if (signal.CreatedUtc < nowUtc - MaxSignalAge || signal.CreatedUtc > nowUtc + MaxFutureSkew)
        {
            reason = "stale or future-dated signal";
            return false;
        }

        var symbol = scope + "|" + signal.Symbol.Trim().ToUpperInvariant();
        lock (_sync)
        {
            if (_lastBySymbol.TryGetValue(symbol, out var previous))
            {
                var age = nowUtc - previous.AcceptedUtc;
                if (age >= TimeSpan.Zero && age <= DuplicateWindow)
                {
                    reason = previous.Signal.Side.Equals(signal.Side, StringComparison.OrdinalIgnoreCase)
                        ? "duplicate symbol signal within arbitration window"
                        : "opposite-side signal conflict within arbitration window";
                    return false;
                }
            }

            _lastBySymbol[symbol] = new AcceptedSignal(signal, nowUtc);
            if (_lastBySymbol.Count > 10_000)
            {
                var cutoff = nowUtc - TimeSpan.FromMinutes(1);
                foreach (var key in _lastBySymbol.Where(x => x.Value.AcceptedUtc < cutoff).Select(x => x.Key).ToArray())
                    _lastBySymbol.Remove(key);
            }
            return true;
        }
    }
}
