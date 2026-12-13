using ApexFutures.Exchange;
using ApexFutures.Strategies;
using ApexFutures.Services;

namespace ApexFutures.Trading;

/// <summary>
/// Shared market-data strategy host. Accepted signals are routed independently through each
/// enabled user's selected trading mode and the existing risk/order/position lifecycle.
/// </summary>
public sealed record CoordinatorHistoryEntry(long Id, DateTime TimestampUtc, string Strategy, string Symbol, string Side, decimal Price, string Status, string Reason, long UserId, string Mode);

public sealed class StrategyCoordinator(
    RiskLockManager locks,
    BybitServerClock serverClock,
    ImpulseReversalStrategy impulseReversal,
    PostFundingReactionStrategy postFundingReaction,
    RangeExpansionStrategy rangeExpansion,
    ScannerLogService scannerLog,
    StrategySettingsService strategySettings,
    TraderRegistry traders,
    ILogger<StrategyCoordinator> logger)
{
    private readonly StrategySignalGate _signalGate = new();
    private readonly object _historySync = new();
    private readonly Queue<CoordinatorHistoryEntry> _history = new();
    private long _historyId;
    private const int HistoryCapacity = 200;
    /// <summary>Свои записи пользователя и общерыночные (UserId = 0).</summary>
    public IReadOnlyList<CoordinatorHistoryEntry> GetHistory(long userId, int limit = 100)
    {
        lock (_historySync) return _history.Reverse().Where(x => x.UserId == userId || x.UserId == 0)
            .Take(Math.Clamp(limit, 1, HistoryCapacity)).ToArray();
    }

    private void Record(StrategySignal signal, string status, string reason, long userId = 0, string mode = "—")
    {
        lock (_historySync)
        {
            _history.Enqueue(new CoordinatorHistoryEntry(++_historyId, DateTime.UtcNow, signal.Strategy.ToString(),
                signal.Symbol, signal.Side, signal.ReferencePrice, status, reason, userId, mode));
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

        // A shared market signal is fanned out only to users who explicitly enabled this
        // strategy. Each user's own session supplies account, mode, credentials, risk and order lifecycle.
        _ = DispatchToUsersAsync(signal);
    }

    private async Task DispatchToUsersAsync(StrategySignal signal)
    {
        var strategyKey = signal.Strategy switch
        {
            StrategyKind.ImpulseReversal => StrategyProfiles.Impulse,
            StrategyKind.PostFundingReaction => StrategyProfiles.Funding,
            StrategyKind.RangeExpansion => StrategyProfiles.Range,
            StrategyKind.BtcDeviation => StrategyProfiles.Btc,
            _ => string.Empty
        };
        if (strategyKey.Length == 0) return;

        var targets = strategySettings.Snapshot()
            .Where(x => x.Value.Strategies.TryGetValue(strategyKey, out var item) && item.Enabled)
            .ToArray();
        if (targets.Length == 0)
        {
            Record(signal, "NO_TARGETS", "Нет пользователей с включённой стратегией");
            return;
        }

        var opened = 0;
        var rejected = 0;
        foreach (var target in targets)
        {
            try
            {
                var session = await traders.GetAsync(target.Key, CancellationToken.None);
                var mode = session.Mode;
                var accountId = target.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (!locks.TryAcquire(accountId, mode, signal.Symbol, signal.Strategy, "Executing", out var token))
                {
                    rejected++;
                    Record(signal, "LOCKED", "символ уже занят", target.Key, mode.ToString().ToUpperInvariant());
                    continue;
                }

                try
                {
                    var userStrategy = target.Value.Strategies[strategyKey];
                    var userSignal = signal with
                    {
                        TakeProfitPct = userStrategy.Params.GetValueOrDefault("takeProfitPct", signal.TakeProfitPct),
                        StopLossPct = userStrategy.Params.GetValueOrDefault("stopLossPct", signal.StopLossPct)
                    };
                    var result = await session.ExecuteStrategySignalAsync(userSignal, target.Value, strategyKey, CancellationToken.None);
                    if (result.Ok)
                    {
                        opened++;
                        Record(signal, "EXECUTED", result.Message, target.Key, mode.ToString().ToUpperInvariant());
                    }
                    else
                    {
                        rejected++;
                        Record(signal, "REJECTED", result.Message, target.Key, mode.ToString().ToUpperInvariant());
                    }
                }
                finally
                {
                    locks.Release(accountId, mode, signal.Symbol, token);
                }
            }
            catch (Exception ex)
            {
                rejected++;
                logger.LogError(ex, "Strategy execution failed for user {UserId}: {Strategy} {Symbol}",
                    target.Key, signal.Strategy, signal.Symbol);
                Record(signal, "ERROR", "внутренняя ошибка, подробности в логе сервера", target.Key);
            }
        }

        logger.LogInformation("Strategy {Strategy} {Symbol} {Side}: dispatched to {Targets} users, opened={Opened}, rejected={Rejected}",
            signal.Strategy, signal.Symbol, signal.Side, targets.Length, opened, rejected);
    }

    public bool Release(string symbol, string token) => locks.Release(symbol, token);
}
