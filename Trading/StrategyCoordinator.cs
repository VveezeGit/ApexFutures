using ApexFutures.Exchange;
using ApexFutures.Strategies;
using ApexFutures.Services;

namespace ApexFutures.Trading;

/// <summary>
/// Shared market-data strategy host. Produces gated signals; order execution must be routed through
/// the user's configured trading mode and verified order/position lifecycle before enabling LIVE.
/// </summary>
public sealed record CoordinatorHistoryEntry(long Id, DateTime TimestampUtc, string Strategy, string Symbol, string Side, decimal Price, string Status, string Reason);

public sealed class StrategyCoordinator(
    RiskLockManager locks,
    BybitServerClock serverClock,
    ImpulseReversalStrategy impulseReversal,
    PostFundingReactionStrategy postFundingReaction,
    RangeExpansionStrategy rangeExpansion,
    ScannerLogService scannerLog,
    ILogger<StrategyCoordinator> logger)
{
    private readonly StrategySignalGate _signalGate = new();
    private readonly object _historySync = new();
    private readonly Queue<CoordinatorHistoryEntry> _history = new();
    private long _historyId;
    private const int HistoryCapacity = 200;
    public event Action<StrategySignal, string>? OnSignal;

    public IReadOnlyList<CoordinatorHistoryEntry> GetHistory(int limit = 100)
    {
        lock (_historySync) return _history.Reverse().Take(Math.Clamp(limit, 1, HistoryCapacity)).ToArray();
    }

    private void Record(StrategySignal signal, string status, string reason)
    {
        lock (_historySync)
        {
            _history.Enqueue(new CoordinatorHistoryEntry(++_historyId, DateTime.UtcNow, signal.Strategy.ToString(),
                signal.Symbol, signal.Side, signal.ReferencePrice, status, reason));
            while (_history.Count > HistoryCapacity) _history.Dequeue();
        }
    }
    public IReadOnlyDictionary<string, string> ActiveLocks => locks.Snapshot();

    public void HandleTrade(MarketTick tick)
    {
        var trade = new StrategyMarketTrade(tick.Symbol, tick.Price, tick.Volume, tick.Side, tick.Timestamp);
        StrategyTicker? ticker = _latest.TryGetValue(tick.Symbol, out var latest) ? latest : null;
        Publish(impulseReversal.OnTrade(trade, ticker));
        Publish(rangeExpansion.OnTrade(trade, ticker));
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, StrategyTicker> _latest = new(StringComparer.OrdinalIgnoreCase);
    public void HandleTicker(BybitTicker tick)
    {
        var ticker = new StrategyTicker(tick.Symbol, tick.LastPrice, tick.Price24hPcnt, tick.FundingRate,
            tick.NextFundingTimeMs, tick.Turnover24h, tick.Timestamp);
        _latest[tick.Symbol] = ticker;
        postFundingReaction.OnTicker(ticker);
        if (serverClock.IsSynced)
            Publish(postFundingReaction.OnTickerAfterFunding(ticker, serverClock.UtcNow));
    }

    private void Publish(StrategySignal? signal)
    {
        if (signal is null) return;
        var nowUtc = serverClock.IsSynced ? serverClock.UtcNow : DateTime.UtcNow;
        if (!_signalGate.TryAccept(signal, nowUtc, out var gateReason))
        {
            Record(signal, "REJECTED", gateReason);
            scannerLog.AddScanner(signal.Symbol, $"{signal.Strategy}: сигнал {signal.Side} отклонён координатором — {gateReason}");
            logger.LogDebug("Strategy signal rejected by market gate: {Symbol} {Strategy} {Side}: {Reason}",
                signal.Symbol, signal.Strategy, signal.Side, gateReason);
            return;
        }

        // Snapshot the delegate once: a concurrent unsubscribe cannot turn the null check into a race.
        var handler = OnSignal;
        if (handler is null)
        {
            Record(signal, "OBSERVED", "Сигнал зарегистрирован; исполнение не подключено");
            var message = $"{signal.Strategy}: обнаружен сигнал {signal.Side} по {signal.Symbol}; автоматическое исполнение не подключено";
            scannerLog.AddScanner(signal.Symbol, message);
            logger.LogWarning(
                "Strategy signal detected but no execution handler is registered: {Symbol} {Strategy} {Side}. No order was placed.",
                signal.Symbol, signal.Strategy, signal.Side);
            return;
        }

        // This market-level coordinator has no authenticated user, exchange-account, or
        // trading-mode context. Never fall back to the default Paper lock and never dispatch
        // an executable callback without that context: doing so could bypass account isolation.
        const string contextReason = "execution refused: user/account/trading-mode context is not available";
        Record(signal, "BLOCKED", contextReason);
        scannerLog.AddScanner(signal.Symbol, $"{signal.Strategy}: сигнал {signal.Side} заблокирован — {contextReason}");
        logger.LogError(
            "Refusing to dispatch strategy signal without account context: {Symbol} {Strategy} {Side}.",
            signal.Symbol, signal.Strategy, signal.Side);
    }

    public bool Release(string symbol, string token) => locks.Release(symbol, token);
}
