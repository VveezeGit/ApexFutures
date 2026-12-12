using System.Collections.Concurrent;
using ApexFutures.Data.Models;

namespace ApexFutures.Strategies;

public enum StrategyKind { BtcDeviation, ImpulseReversal, PostFundingReaction, RangeExpansion }
public sealed record StrategySignal(string Symbol, StrategyKind Strategy, string Side, decimal ReferencePrice,
    decimal TakeProfitPct, decimal StopLossPct, DateTime CreatedUtc, string Reason);

/// <summary>Atomic symbol-level mutex for strategy signal arbitration. Production use requires wiring every strategy and the full order/position lifecycle.</summary>
public sealed class RiskLockManager
{
    public sealed record LockInfo(string AccountId, TradingMode Mode, string Symbol, StrategyKind Owner, string Token,
        DateTime AcquiredUtc, string State);

    private readonly ConcurrentDictionary<string, LockInfo> _locks = new(StringComparer.OrdinalIgnoreCase);

    // Compatibility overloads are intentionally isolated to the default Paper scope.
    // Account-aware execution code must pass both accountId and TradingMode explicitly.
    public bool TryAcquire(string symbol, StrategyKind owner, out string token) =>
        TryAcquire("default", TradingMode.Paper, symbol, owner, "Signal", out token);

    public bool TryAcquire(string accountId, string symbol, StrategyKind owner, string state, out string token) =>
        TryAcquire(accountId, TradingMode.Paper, symbol, owner, state, out token);

    public bool TryAcquire(string accountId, TradingMode mode, string symbol, StrategyKind owner, string state, out string token)
    {
        token = string.Empty;
        var account = Normalize(accountId);
        var normalizedSymbol = NormalizeSymbol(symbol);
        if (account.Length == 0 || account.Length > 128 || normalizedSymbol.Length == 0 ||
            normalizedSymbol.Length > 40 || normalizedSymbol.Any(c => !char.IsAsciiLetterOrDigit(c)) ||
            !Enum.IsDefined(mode) || !Enum.IsDefined(owner)) return false;

        token = Guid.NewGuid().ToString("N");
        var key = BuildKey(account, mode, normalizedSymbol);
        var info = new LockInfo(account, mode, normalizedSymbol, owner, token, DateTime.UtcNow,
            string.IsNullOrWhiteSpace(state) ? "Reserved" : state.Trim());
        if (_locks.TryAdd(key, info)) return true;
        token = string.Empty;
        return false;
    }

    public bool IsLocked(string symbol) => IsLocked("default", TradingMode.Paper, symbol);
    public bool IsLocked(string accountId, string symbol) => IsLocked(accountId, TradingMode.Paper, symbol);
    public bool IsLocked(string accountId, TradingMode mode, string symbol) =>
        _locks.ContainsKey(BuildKey(Normalize(accountId), mode, NormalizeSymbol(symbol)));

    public bool Release(string symbol, string token) => Release("default", TradingMode.Paper, symbol, token);
    public bool Release(string accountId, string symbol, string token) =>
        Release(accountId, TradingMode.Paper, symbol, token);

    public bool Release(string accountId, TradingMode mode, string symbol, string token)
    {
        var account = Normalize(accountId);
        var normalizedSymbol = NormalizeSymbol(symbol);
        if (account.Length == 0 || account.Length > 128 || normalizedSymbol.Length == 0 ||
            normalizedSymbol.Length > 40 || normalizedSymbol.Any(c => !char.IsAsciiLetterOrDigit(c)) || !Enum.IsDefined(mode))
            return false;
        var key = BuildKey(account, mode, normalizedSymbol);
        if (string.IsNullOrWhiteSpace(token) || !_locks.TryGetValue(key, out var state) || state.Token != token)
            return false;
        return ((ICollection<KeyValuePair<string, LockInfo>>)_locks)
            .Remove(new KeyValuePair<string, LockInfo>(key, state));
    }

    public IReadOnlyCollection<LockInfo> GetDetailedSnapshot() => _locks.Values
        .OrderBy(x => x.AccountId).ThenBy(x => x.Mode).ThenBy(x => x.Symbol).ToArray();

    public IReadOnlyDictionary<string, string> Snapshot() => _locks.Values
        .GroupBy(x => x.Symbol, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(x => x.Key, x => string.Join(", ", x.Select(v => v.Owner.ToString()).Distinct()), StringComparer.OrdinalIgnoreCase);

    private static string BuildKey(string account, TradingMode mode, string symbol) =>
        account.Length == 0 || symbol.Length == 0 ? string.Empty : $"{account}::{mode}::{symbol}";
    private static string Normalize(string? value) => (value ?? string.Empty).Trim();
    private static string NormalizeSymbol(string? symbol) => (symbol ?? string.Empty).Trim().ToUpperInvariant();
}

public sealed record StrategyMarketTrade(string Symbol, decimal Price, decimal Quantity, string Side, DateTime TimeUtc);
public sealed record StrategyTicker(string Symbol, decimal LastPrice, decimal Price24hPcnt,
    decimal FundingRate, long NextFundingTimeMs, decimal Turnover24h, DateTime TimeUtc);

public sealed class ImpulseReversalOptions
{
    public bool Enabled { get; set; }
    public decimal ImpulsePct { get; set; } = 1.5m;
    public decimal VolumeMultiplier { get; set; } = 5m;
    public decimal Max24hMovePct { get; set; } = 15m;
    public decimal TakeProfitPct { get; set; } = 0.6m;
    public decimal StopLossPct { get; set; } = 0.4m;
}
public sealed class RangeExpansionOptions
{
    public bool Enabled { get; set; }
    public int CompressionWindowSeconds { get; set; } = 180;
    public decimal MaxRangePct { get; set; } = 0.65m;
    public int VolumeWindowSeconds { get; set; } = 5;
    public decimal VolumeMultiplier { get; set; } = 3m;
    public decimal BreakoutBufferPct { get; set; } = 0.10m;
    public decimal TakeProfitPct { get; set; } = 0.90m;
    public decimal StopLossPct { get; set; } = 0.45m;
    public decimal Max24hMovePct { get; set; } = 12m;
    public int CooldownMinutes { get; set; } = 10;
}

public sealed class PostFundingReactionOptions
{
    public bool Enabled { get; set; }
    public decimal FundingThreshold { get; set; } = 0.003m;
    public decimal MinTurnover24h { get; set; } = 5_000_000m;
    public int MaxCandidates { get; set; } = 2;
    public decimal TakeProfitPct { get; set; } = 0.8m;
    public decimal StopLossPct { get; set; } = 0.45m;
}
public sealed class StrategyStats
{
    private long _signals;
    public long Signals => Interlocked.Read(ref _signals);
    public void Signal() => Interlocked.Increment(ref _signals);
}

public sealed class ImpulseReversalStrategy(ImpulseReversalOptions options)
{
    private sealed record ImpulseState(int Direction, decimal Extreme, DateTime LastExtremeUtc,
        decimal PeakAggressive500Ms, DateTime StartedUtc);

    private readonly ConcurrentDictionary<string, Queue<StrategyMarketTrade>> _trades = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Dictionary<long, decimal>> _volumeHistory = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, ImpulseState> _impulses = new(StringComparer.OrdinalIgnoreCase);
    public StrategyStats Stats { get; } = new();
    public long TradesSeen;
    public decimal BestMovePct;

    public StrategySignal? OnTrade(StrategyMarketTrade trade, StrategyTicker? ticker)
    {
        if (!options.Enabled || ticker is null || trade.Price <= 0 || trade.Quantity <= 0 ||
            Math.Abs(ticker.Price24hPcnt) >= options.Max24hMovePct / 100m)
            return null;
        Interlocked.Increment(ref TradesSeen);

        if (_cooldowns.TryGetValue(trade.Symbol, out var until) && until > trade.TimeUtc)
            return null;

        var queue = _trades.GetOrAdd(trade.Symbol, _ => new Queue<StrategyMarketTrade>());
        lock (queue)
        {
            queue.Enqueue(trade);
            while (queue.Count > 0 && (trade.TimeUtc - queue.Peek().TimeUtc).TotalSeconds > 5)
                queue.Dequeue();

            var bucket = new DateTimeOffset(trade.TimeUtc).ToUnixTimeMilliseconds() / 2_000;
            var history = _volumeHistory.GetOrAdd(trade.Symbol, _ => new Dictionary<long, decimal>());
            decimal baseline;
            lock (history)
            {
                history[bucket] = history.GetValueOrDefault(bucket) + trade.Price * trade.Quantity;
                foreach (var oldBucket in history.Keys.Where(x => x < bucket - 30).ToArray())
                    history.Remove(oldBucket);
                baseline = history.Where(x => x.Key < bucket && x.Key >= bucket - 30).Sum(x => x.Value) / 30m;
            }

            var recent = queue.Where(x => (trade.TimeUtc - x.TimeUtc).TotalSeconds <= 2).ToArray();
            if (recent.Length < 3) return null;
            if (recent[0].Price > 0)
                BestMovePct = Math.Max(BestMovePct, Math.Abs(trade.Price / recent[0].Price - 1m) * 100m);

            if (_impulses.TryGetValue(trade.Symbol, out var staleState) &&
                (trade.TimeUtc - staleState.StartedUtc).TotalSeconds > 5)
                _impulses.TryRemove(trade.Symbol, out _);

            if (!_impulses.TryGetValue(trade.Symbol, out var state))
            {
                var firstPrice = recent[0].Price;
                if (firstPrice <= 0 || baseline <= 0) return null;
                var movePct = (trade.Price / firstPrice - 1m) * 100m;
                if (Math.Abs(movePct) < options.ImpulsePct) return null;

                var direction = Math.Sign(movePct);
                var aggressiveSide = direction > 0 ? "Buy" : "Sell";
                var aggressiveNotional = recent
                    .Where(x => x.Side.Equals(aggressiveSide, StringComparison.OrdinalIgnoreCase))
                    .Sum(x => x.Price * x.Quantity);
                if (aggressiveNotional < baseline * options.VolumeMultiplier) return null;

                var extreme = direction > 0 ? recent.Max(x => x.Price) : recent.Min(x => x.Price);
                state = new ImpulseState(direction, extreme, trade.TimeUtc, 0m, trade.TimeUtc);
                _impulses[trade.Symbol] = state;
            }

            // Refresh the impulse extreme and measure the strongest 500 ms aggressive flow.
            var directionSide = state.Direction > 0 ? "Buy" : "Sell";
            var currentExtreme = state.Direction > 0
                ? recent.Max(x => x.Price)
                : recent.Min(x => x.Price);
            if ((state.Direction > 0 && currentExtreme > state.Extreme) ||
                (state.Direction < 0 && currentExtreme < state.Extreme))
                state = state with { Extreme = currentExtreme, LastExtremeUtc = trade.TimeUtc };

            decimal peak500 = 0m;
            for (var i = 0; i < 4; i++)
            {
                var from = trade.TimeUtc.AddMilliseconds(-500 * (i + 1));
                var to = trade.TimeUtc.AddMilliseconds(-500 * i);
                var notional = recent.Where(x => x.TimeUtc > from && x.TimeUtc <= to &&
                        x.Side.Equals(directionSide, StringComparison.OrdinalIgnoreCase))
                    .Sum(x => x.Price * x.Quantity);
                if (notional > peak500) peak500 = notional;
            }
            state = state with { PeakAggressive500Ms = Math.Max(state.PeakAggressive500Ms, peak500) };
            _impulses[trade.Symbol] = state;

            var sinceExtremeMs = (trade.TimeUtc - state.LastExtremeUtc).TotalMilliseconds;
            if (sinceExtremeMs is < 500 or > 1_000 || state.PeakAggressive500Ms <= 0)
                return null;

            var recentAggressive = recent
                .Where(x => (trade.TimeUtc - x.TimeUtc).TotalMilliseconds <= 500 &&
                    x.Side.Equals(directionSide, StringComparison.OrdinalIgnoreCase))
                .Sum(x => x.Price * x.Quantity);
            if (recentAggressive > state.PeakAggressive500Ms / 2m)
                return null;

            var retracePct = state.Direction > 0
                ? (state.Extreme - trade.Price) / state.Extreme * 100m
                : (trade.Price - state.Extreme) / state.Extreme * 100m;
            if (retracePct < 0.10m) return null;

            var side = state.Direction > 0 ? "Sell" : "Buy";
            Stats.Signal();
            _cooldowns[trade.Symbol] = trade.TimeUtc.AddMinutes(5);
            _impulses.TryRemove(trade.Symbol, out _);
            return new StrategySignal(trade.Symbol, StrategyKind.ImpulseReversal, side, trade.Price,
                options.TakeProfitPct, options.StopLossPct, trade.TimeUtc,
                $"Impulse reversal {retracePct:F2}%; aggressive flow decayed to {recentAggressive / state.PeakAggressive500Ms:P0} of peak");
        }
    }
}

/// <summary>
/// Detects low-range consolidation followed by a volume-confirmed range break.
/// Signal generation only: execution and position lifecycle are owned by the coordinator/execution layer.
/// </summary>
public sealed class RangeExpansionStrategy(RangeExpansionOptions options)
{
    private readonly ConcurrentDictionary<string, Queue<StrategyMarketTrade>> _history = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _cooldowns = new(StringComparer.OrdinalIgnoreCase);
    public StrategyStats Stats { get; } = new();
    public long TradesSeen;
    public decimal? NarrowestRangePct;

    public StrategySignal? OnTrade(StrategyMarketTrade trade, StrategyTicker? ticker)
    {
        if (!options.Enabled || ticker is null || trade.Price <= 0 || trade.Quantity <= 0 ||
            Math.Abs(ticker.Price24hPcnt) >= options.Max24hMovePct / 100m)
            return null;
        Interlocked.Increment(ref TradesSeen);

        var queue = _history.GetOrAdd(trade.Symbol, _ => new Queue<StrategyMarketTrade>());
        lock (queue)
        {
            queue.Enqueue(trade);
            while (queue.Count > 0 && (trade.TimeUtc - queue.Peek().TimeUtc).TotalSeconds > options.CompressionWindowSeconds + 10)
                queue.Dequeue();

            if (_cooldowns.TryGetValue(trade.Symbol, out var until) && until > trade.TimeUtc)
                return null;

            var compressionStart = trade.TimeUtc.AddSeconds(-options.CompressionWindowSeconds);
            var recentStart = trade.TimeUtc.AddSeconds(-options.VolumeWindowSeconds);
            var window = queue.Where(x => x.TimeUtc >= compressionStart && x.TimeUtc < recentStart).ToArray();
            var recent = queue.Where(x => x.TimeUtc >= recentStart).ToArray();
            if (window.Length < 30 || recent.Length < 3) return null;
            var observedSpan = (window[^1].TimeUtc - window[0].TimeUtc).TotalSeconds;
            if (observedSpan < options.CompressionWindowSeconds * 0.75) return null;

            var high = window.Max(x => x.Price);
            var low = window.Min(x => x.Price);
            if (low <= 0) return null;
            var rangePct = (high / low - 1m) * 100m;
            if (NarrowestRangePct is null || rangePct < NarrowestRangePct) NarrowestRangePct = rangePct;
            if (rangePct > options.MaxRangePct) return null;

            var elapsed = Math.Max(1m, (decimal)observedSpan);
            var baselineNotionalPerSecond = window.Sum(x => x.Price * x.Quantity) / elapsed;
            var recentNotionalPerSecond = recent.Sum(x => x.Price * x.Quantity) / Math.Max(1m, options.VolumeWindowSeconds);
            if (baselineNotionalPerSecond <= 0 || recentNotionalPerSecond < baselineNotionalPerSecond * options.VolumeMultiplier)
                return null;

            string side;
            if (trade.Price > high * (1m + options.BreakoutBufferPct / 100m)) side = "Buy";
            else if (trade.Price < low * (1m - options.BreakoutBufferPct / 100m)) side = "Sell";
            else return null;

            _cooldowns[trade.Symbol] = trade.TimeUtc.AddMinutes(Math.Clamp(options.CooldownMinutes, 1, 120));
            Stats.Signal();
            return new StrategySignal(trade.Symbol, StrategyKind.RangeExpansion, side, trade.Price,
                options.TakeProfitPct, options.StopLossPct, trade.TimeUtc,
                $"Compression {rangePct:F2}%, breakout volume x{recentNotionalPerSecond / baselineNotionalPerSecond:F1}");
        }
    }
}

public sealed class PostFundingReactionStrategy(PostFundingReactionOptions options)
{
    private sealed record FundingSnapshot(long FundingTimeMs, decimal FundingRate, decimal ReferencePrice);
    private readonly ConcurrentDictionary<string, StrategyTicker> _tickers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, long> _fired = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, FundingSnapshot> _snapshots = new(StringComparer.OrdinalIgnoreCase);
    public StrategyStats Stats { get; } = new();

    public decimal MaxFundingSeen() => _tickers.Values.Where(t => t.Turnover24h >= options.MinTurnover24h)
        .Select(t => Math.Abs(t.FundingRate)).DefaultIfEmpty(0m).Max();

    public void OnTicker(StrategyTicker ticker)
    {
        _tickers[ticker.Symbol] = ticker;
        var now = new DateTimeOffset(ticker.TimeUtc).ToUnixTimeMilliseconds();
        if (ticker.LastPrice <= 0 || ticker.NextFundingTimeMs <= 0) return;

        // Keep the final pre-settlement snapshot. Bybit advances nextFundingTime immediately
        // after settlement, so the previous event timestamp must survive that ticker update.
        if (ticker.NextFundingTimeMs > now && ticker.NextFundingTimeMs - now <= 180_000)
            _snapshots.AddOrUpdate(ticker.Symbol,
                _ => new FundingSnapshot(ticker.NextFundingTimeMs, ticker.FundingRate, ticker.LastPrice),
                (_, current) => ticker.NextFundingTimeMs != current.FundingTimeMs
                    ? new FundingSnapshot(ticker.NextFundingTimeMs, ticker.FundingRate, ticker.LastPrice)
                    : current with { FundingRate = ticker.FundingRate, ReferencePrice = ticker.LastPrice });
    }

    public IReadOnlyList<StrategyTicker> GetCandidates(DateTime serverUtc) =>
        _tickers.Values.Where(t => t.Turnover24h >= options.MinTurnover24h &&
                Math.Abs(t.FundingRate) >= options.FundingThreshold &&
                t.NextFundingTimeMs > new DateTimeOffset(serverUtc).ToUnixTimeMilliseconds() &&
                t.NextFundingTimeMs - new DateTimeOffset(serverUtc).ToUnixTimeMilliseconds() <= 180_000)
            .OrderByDescending(t => Math.Abs(t.FundingRate)).Take(Math.Clamp(options.MaxCandidates, 1, 2)).ToArray();

    public StrategySignal? OnTickerAfterFunding(StrategyTicker ticker, DateTime serverUtc)
    {
        if (!options.Enabled || ticker.Turnover24h < options.MinTurnover24h || ticker.LastPrice <= 0) return null;
        if (!_snapshots.TryGetValue(ticker.Symbol, out var snapshot)) return null;
        var now = new DateTimeOffset(serverUtc).ToUnixTimeMilliseconds();
        var delta = now - snapshot.FundingTimeMs;
        if (delta < 100 || delta > 1500) return null;
        if (_fired.TryGetValue(ticker.Symbol, out var ts) && ts == snapshot.FundingTimeMs) return null;
        if (snapshot.ReferencePrice <= 0 || Math.Abs(snapshot.FundingRate) < options.FundingThreshold) return null;

        // Only the highest-funding, sufficiently liquid contracts selected before settlement
        // may trigger a trade. This keeps the post-settlement scanner aligned with the stated
        // top-1/top-2 candidate policy instead of trading every qualifying symbol.
        var eligible = _snapshots
            .Where(x => x.Value.FundingTimeMs == snapshot.FundingTimeMs &&
                        Math.Abs(x.Value.FundingRate) >= options.FundingThreshold &&
                        _tickers.TryGetValue(x.Key, out var current) && current.Turnover24h >= options.MinTurnover24h)
            .OrderByDescending(x => Math.Abs(x.Value.FundingRate))
            .Take(Math.Clamp(options.MaxCandidates, 1, 2))
            .Select(x => x.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!eligible.Contains(ticker.Symbol)) return null;

        var changePct = (ticker.LastPrice / snapshot.ReferencePrice - 1m) * 100m;
        string side;
        if (snapshot.FundingRate <= -options.FundingThreshold && changePct <= -0.2m) side = "Sell";
        else if (snapshot.FundingRate >= options.FundingThreshold && changePct >= 0.2m) side = "Buy";
        else return null;

        if (!_fired.TryAdd(ticker.Symbol, snapshot.FundingTimeMs)) return null;
        _snapshots.TryRemove(ticker.Symbol, out _);
        Stats.Signal();
        return new StrategySignal(ticker.Symbol, StrategyKind.PostFundingReaction, side, ticker.LastPrice,
            Math.Max(options.TakeProfitPct, 1.5m * Math.Abs(snapshot.FundingRate) * 100m),
            options.StopLossPct, serverUtc,
            $"Funding {snapshot.FundingRate:P2}, post-settlement move {changePct:F2}% in {delta}ms");
    }
}
