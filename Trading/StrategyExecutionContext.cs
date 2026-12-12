using ApexFutures.Data.Models;
using ApexFutures.Strategies;

namespace ApexFutures.Trading;

/// <summary>
/// Explicit tenant/account/mode envelope required before a market signal may enter an
/// execution pipeline. A market-data StrategySignal alone is never executable.
/// </summary>
public sealed record StrategyExecutionContext(
    long UserId,
    string AccountId,
    TradingMode Mode,
    StrategyKind Strategy,
    string Symbol,
    string Side,
    DateTime CreatedUtc,
    DateTime ExpiresUtc,
    string IdempotencyKey,
    string TraceId)
{
    public bool TryValidate(DateTime nowUtc, out string reason)
    {
        reason = string.Empty;
        if (UserId <= 0) reason = "invalid user id";
        else if (string.IsNullOrWhiteSpace(AccountId) || AccountId.Length > 128) reason = "invalid account id";
        else if (!Enum.IsDefined(Mode)) reason = "invalid trading mode";
        else if (!Enum.IsDefined(Strategy)) reason = "invalid strategy";
        else if (string.IsNullOrWhiteSpace(Symbol) || Symbol.Length > 40 ||
                 Symbol.Any(c => !char.IsAsciiLetterOrDigit(c))) reason = "invalid symbol";
        else if (!string.Equals(Side, "Buy", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(Side, "Sell", StringComparison.OrdinalIgnoreCase)) reason = "invalid side";
        else if (CreatedUtc.Kind != DateTimeKind.Utc || ExpiresUtc.Kind != DateTimeKind.Utc || nowUtc.Kind != DateTimeKind.Utc)
            reason = "timestamps must be UTC";
        else if (ExpiresUtc <= CreatedUtc || ExpiresUtc - CreatedUtc > TimeSpan.FromMinutes(2))
            reason = "invalid signal lifetime";
        else if (nowUtc < CreatedUtc - TimeSpan.FromSeconds(5) || nowUtc >= ExpiresUtc)
            reason = "signal is not currently valid";
        else if (string.IsNullOrWhiteSpace(IdempotencyKey) || IdempotencyKey.Length > 128)
            reason = "invalid idempotency key";
        else if (string.IsNullOrWhiteSpace(TraceId) || TraceId.Length > 64)
            reason = "invalid trace id";

        return reason.Length == 0;
    }

    public static StrategyExecutionContext Create(
        long userId, string accountId, TradingMode mode, StrategySignal signal,
        string idempotencyKey, string traceId, DateTime nowUtc, TimeSpan? lifetime = null)
    {
        ArgumentNullException.ThrowIfNull(signal);
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("nowUtc must be UTC", nameof(nowUtc));

        return new StrategyExecutionContext(
            userId, accountId?.Trim() ?? string.Empty, mode, signal.Strategy,
            signal.Symbol.Trim().ToUpperInvariant(), signal.Side.Trim(),
            signal.CreatedUtc, nowUtc.Add(lifetime ?? TimeSpan.FromSeconds(30)),
            idempotencyKey, traceId);
    }
}
