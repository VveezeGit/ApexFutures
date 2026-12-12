using System.Collections.Concurrent;
using ApexFutures.Data.Models;
using ApexFutures.Exchange;
using ApexFutures.Services;
using ApexFutures.Strategies;

namespace ApexFutures.Trading;

public sealed record StrategyDecision(string Id, long UserId, string Mode, string Symbol, string Strategy,
    string Side, bool Allowed, string Reason, DateTime CreatedUtc, DateTime ExpiresUtc, double ProcessingMs);

/// <summary>
/// Единая точка решения по сигналам дополнительных стратегий. Пользователи с одинаковыми параметрами
/// разделяют один экземпляр алгоритма; решение принимается отдельно для пользователя, режима и символа.
/// Ордера здесь не создаются: исполнение не подключено.
/// </summary>
public sealed class StrategyCoordinator
{
    private sealed class Runner
    {
        public required Func<StrategyMarketTrade, StrategyTicker?, StrategySignal?> OnTrade { get; init; }
        public required Func<StrategyTicker, DateTime?, StrategySignal?> OnTicker { get; init; }
        public required Func<string> Status { get; init; }
        public (long UserId, int Priority)[] Users { get; set; } = [];
    }

    private const int JournalSize = 100;
    private readonly RiskLockManager _locks;
    private readonly BybitServerClock _clock;
    private readonly TraderRegistry _registry;
    private readonly StrategySettingsService _settings;
    private readonly SubscriptionService _subscriptions;
    private readonly ILogger<StrategyCoordinator> _logger;
    private readonly StrategySignalGate _signalGate = new();
    private readonly object _rebuild = new();
    private readonly Dictionary<string, Runner> _runners = new();
    private volatile Runner[] _active = [];
    private readonly ConcurrentDictionary<string, StrategyTicker> _latest = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<long, ConcurrentQueue<StrategyDecision>> _journal = new();

    public StrategyCoordinator(RiskLockManager locks, BybitServerClock clock, TraderRegistry registry,
        StrategySettingsService settings, SubscriptionService subscriptions, ILogger<StrategyCoordinator> logger)
    {
        _locks = locks;
        _clock = clock;
        _registry = registry;
        _settings = settings;
        _subscriptions = subscriptions;
        _logger = logger;
        _settings.Changed += Rebuild;
        Rebuild();
    }

    public IReadOnlyList<StrategyDecision> Decisions(long userId) =>
        _journal.TryGetValue(userId, out var queue) ? queue.Reverse().ToArray() : [];

    public string? Status(long userId, string key)
    {
        lock (_rebuild)
            return _runners.FirstOrDefault(r => r.Key.StartsWith(key + "|", StringComparison.Ordinal) &&
                r.Value.Users.Any(u => u.UserId == userId)).Value?.Status();
    }

    private void Rebuild()
    {
        lock (_rebuild)
        {
            var subscribers = new Dictionary<string, (string Kind, Dictionary<string, decimal> Params, List<(long, int)> Users)>();
            foreach (var (userId, set) in _settings.Snapshot())
                foreach (var (kind, item) in set.Strategies)
                {
                    if (!item.Enabled || kind == StrategyProfiles.Btc) continue;
                    var key = kind + "|" + string.Join(";", item.Params.OrderBy(p => p.Key).Select(p => $"{p.Key}={p.Value}"));
                    if (!subscribers.TryGetValue(key, out var entry))
                        subscribers[key] = entry = (kind, new Dictionary<string, decimal>(item.Params), new List<(long, int)>());
                    entry.Users.Add((userId, item.Priority));
                }

            foreach (var stale in _runners.Keys.Where(k => !subscribers.ContainsKey(k)).ToArray())
                _runners.Remove(stale);
            foreach (var (key, entry) in subscribers)
            {
                if (!_runners.TryGetValue(key, out var runner))
                    _runners[key] = runner = Create(entry.Kind, entry.Params);
                runner.Users = entry.Users.ToArray();
            }
            _active = _runners.Values.ToArray();
        }
    }

    private static Runner Create(string kind, Dictionary<string, decimal> p)
    {
        switch (kind)
        {
            case StrategyProfiles.Impulse:
                var impulse = new ImpulseReversalStrategy(new ImpulseReversalOptions
                {
                    Enabled = true, ImpulsePct = p["impulsePct"], VolumeMultiplier = p["volumeMultiplier"],
                    Max24hMovePct = p["max24hMovePct"], TakeProfitPct = p["takeProfitPct"], StopLossPct = p["stopLossPct"]
                });
                return new Runner
                {
                    OnTrade = impulse.OnTrade, OnTicker = (_, _) => null,
                    Status = () => $"Обработано сделок рынка: {impulse.TradesSeen}. Самый резкий рывок за 2 сек: {impulse.BestMovePct:F2}% (нужно {p["impulsePct"]}%). Сигналов: {impulse.Stats.Signals}."
                };
            case StrategyProfiles.Range:
                var range = new RangeExpansionStrategy(new RangeExpansionOptions
                {
                    Enabled = true,
                    CompressionWindowSeconds = (int)p["compressionWindowSeconds"], MaxRangePct = p["maxRangePct"],
                    VolumeWindowSeconds = (int)p["volumeWindowSeconds"], VolumeMultiplier = p["volumeMultiplier"],
                    BreakoutBufferPct = p["breakoutBufferPct"], TakeProfitPct = p["takeProfitPct"],
                    StopLossPct = p["stopLossPct"], Max24hMovePct = p["max24hMovePct"],
                    CooldownMinutes = (int)p["cooldownMinutes"]
                });
                return new Runner
                {
                    OnTrade = range.OnTrade, OnTicker = (_, _) => null,
                    Status = () => $"Обработано сделок рынка: {range.TradesSeen}. Самый узкий коридор: {(range.NarrowestRangePct is { } w ? w.ToString("F2") + "%" : "ещё копится")} (нужно не шире {p["maxRangePct"]}%). Сигналов: {range.Stats.Signals}."
                };
            case StrategyProfiles.Funding:
                var funding = new PostFundingReactionStrategy(new PostFundingReactionOptions
                {
                    Enabled = true, FundingThreshold = p["fundingThreshold"], MinTurnover24h = p["minTurnover24h"],
                    MaxCandidates = (int)p["maxCandidates"], TakeProfitPct = p["takeProfitPct"], StopLossPct = p["stopLossPct"]
                });
                return new Runner
                {
                    Status = () => $"Самый большой фандинг сейчас: {funding.MaxFundingSeen():P3} (нужно {p["fundingThreshold"]:P3}). Проверяется только в момент расчёта фандинга. Сигналов: {funding.Stats.Signals}.",
                    OnTrade = (_, _) => null,
                    OnTicker = (ticker, serverUtc) =>
                    {
                        funding.OnTicker(ticker);
                        return serverUtc is { } now ? funding.OnTickerAfterFunding(ticker, now) : null;
                    }
                };
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown strategy");
        }
    }

    public void HandleTrade(MarketTick tick)
    {
        var runners = _active;
        if (runners.Length == 0) return;
        var trade = new StrategyMarketTrade(tick.Symbol, tick.Price, tick.Volume, tick.Side, tick.Timestamp);
        StrategyTicker? ticker = _latest.TryGetValue(tick.Symbol, out var latest) ? latest : null;
        Route(runners.Select(r => (Signal: r.OnTrade(trade, ticker), r.Users)));
    }

    public void HandleTicker(BybitTicker tick)
    {
        var ticker = new StrategyTicker(tick.Symbol, tick.LastPrice, tick.Price24hPcnt, tick.FundingRate,
            tick.NextFundingTimeMs, tick.Turnover24h, tick.Timestamp);
        _latest[tick.Symbol] = ticker;
        DateTime? serverUtc = _clock.IsSynced ? _clock.UtcNow : null;
        Route(_active.Select(r => (Signal: r.OnTicker(ticker, serverUtc), r.Users)));
    }

    private void Route(IEnumerable<(StrategySignal? Signal, (long UserId, int Priority)[] Users)> results)
    {
        var hits = results.Where(x => x.Signal is not null).ToArray();
        if (hits.Length == 0) return;
        // Приоритет решает конфликт сигналов одного рыночного события; дальше действует «первый принят».
        foreach (var user in hits.SelectMany(h => h.Users.Select(u => (u.UserId, u.Priority, Signal: h.Signal!)))
                     .GroupBy(x => x.UserId))
        {
            var ordered = user.OrderBy(x => x.Priority).ThenBy(x => x.Signal.Strategy).Select(x => x.Signal).ToArray();
            _ = DecideAsync(user.Key, ordered);
        }
    }

    private async Task DecideAsync(long userId, StrategySignal[] signals)
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var session = await _registry.GetAsync(userId);
            var mode = session.Mode;
            var plus = await _subscriptions.GetTierAsync(userId) >= SubscriptionService.TierPlus;
            foreach (var signal in signals)
            {
                var now = _clock.IsSynced ? _clock.UtcNow : DateTime.UtcNow;
                var key = KeyOf(signal.Strategy);
                string reason;
                var allowed = false;
                var set = _settings.Get(userId);
                if (!set.Strategies[key].Enabled)
                    reason = "стратегия выключена";
                else if (set.StopNewEntries)
                    reason = "включён стоп новых входов";
                else if (!plus && set.Strategies[key].Preset != StrategyProfiles.Balanced)
                    reason = "этот пресет доступен с ApexFutures+";
                else if (session.GetOpenPositions().ContainsKey(signal.Symbol))
                    reason = "по символу уже есть открытая позиция";
                else if (_locks.IsLocked(userId.ToString(), mode, signal.Symbol))
                    reason = "символ заблокирован";
                else
                {
                    allowed = _signalGate.TryAccept(signal, now, out var gateReason, $"{userId}:{mode}");
                    reason = gateReason;
                    if (allowed && !set.PaperTrade)
                        reason = "сигнал принят; учебные сделки выключены";
                    else if (allowed)
                        reason = await session.TakeStrategySignalAsync(signal, StrategyProfiles.Names[key], CancellationToken.None);
                }

                var queue = _journal.GetOrAdd(userId, _ => new ConcurrentQueue<StrategyDecision>());
                queue.Enqueue(new StrategyDecision(Guid.NewGuid().ToString("N"), userId, mode.ToString().ToUpperInvariant(),
                    signal.Symbol, StrategyProfiles.Names[key], signal.Side, allowed, reason, signal.CreatedUtc,
                    signal.CreatedUtc.AddSeconds(10), System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds));
                while (queue.Count > JournalSize && queue.TryDequeue(out _)) { }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ошибка обработки сигнала стратегии для пользователя {UserId}", userId);
        }
    }

    private static string KeyOf(StrategyKind kind) => kind switch
    {
        StrategyKind.ImpulseReversal => StrategyProfiles.Impulse,
        StrategyKind.PostFundingReaction => StrategyProfiles.Funding,
        StrategyKind.RangeExpansion => StrategyProfiles.Range,
        _ => StrategyProfiles.Btc
    };
}
