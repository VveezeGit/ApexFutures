using ApexFutures.Exchange;
using ApexFutures.Strategies;
using ApexFutures.Services;

namespace ApexFutures.Trading;

/// <summary>
/// Shared market-data strategy host. Produces gated signals; order execution must be routed through
/// the user's configured trading mode and verified order/position lifecycle before enabling LIVE.
/// </summary>
public sealed class StrategyCoordinator(
    RiskLockManager locks,
    BybitServerClock serverClock,
    ImpulseReversalStrategy impulseReversal,
    PostFundingReactionStrategy postFundingReaction,
    RangeExpansionStrategy rangeExpansion,
    ScannerLogService scannerLog,
    ILogger<StrategyCoordinator> logger)
{
    public event Action<StrategySignal, string>? OnSignal;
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
        if (OnSignal is null)
        {
            var message = $"{signal.Strategy}: обнаружен сигнал {signal.Side} по {signal.Symbol}; автоматическое исполнение не подключено";
            scannerLog.AddScanner(signal.Symbol, message);
            logger.LogWarning(
                "Strategy signal detected but no execution handler is registered: {Symbol} {Strategy} {Side}. No order was placed.",
                signal.Symbol, signal.Strategy, signal.Side);
            return;
        }
        if (!locks.TryAcquire(signal.Symbol, signal.Strategy, out var token))
        {
            scannerLog.AddScanner(signal.Symbol, $"{signal.Strategy}: сигнал {signal.Side} отклонён — по инструменту уже действует блокировка");
            logger.LogDebug("Signal blocked by active symbol lock: {Symbol} ({Strategy})", signal.Symbol, signal.Strategy);
            return;
        }
        scannerLog.AddAction(signal.Symbol, $"{signal.Strategy}: сигнал {signal.Side} принят координатором; исполнение передано обработчику");
        try { OnSignal.Invoke(signal, token); }
        catch
        {
            locks.Release(signal.Symbol, token);
            throw;
        }
    }

    public bool Release(string symbol, string token) => locks.Release(symbol, token);
}
