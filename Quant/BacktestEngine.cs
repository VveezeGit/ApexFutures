using ApexFutures.Strategies;
using System.Collections.Concurrent;
using ApexFutures.Exchange;
using ApexFutures.Models;
using ApexFutures.Trading;

namespace ApexFutures.Quant;

public sealed record RankBacktestRow(string Rank, int Trades, int WinRate, double TotalR, double AvgR);

public sealed record BacktestBucket(string Key, int Trades, int Wins, double WinRate, double TotalR, double AvgR, double TStat = 0);

/// <summary>Один срез отчёта (сторона, |Z|, час, пара...). CanFilter=false: срез описывает исход или время, по нему нельзя отфильтровать вход заранее.</summary>
public sealed record BacktestSection(string Id, string Title, string Hint, bool CanFilter, IReadOnlyList<BacktestBucket> Buckets);

/// <summary>Группа, которая тянет результат вниз; TotalWithout — ΣR всей стратегии, если бы этих сделок не было.</summary>
public sealed record BacktestKiller(string Dimension, BacktestBucket Bucket, double TotalWithout);

public sealed record BacktestBreakdown(
    IReadOnlyList<BacktestSection> Sections,
    IReadOnlyList<BacktestKiller> Killers,
    int MinReliableTrades);

/// <summary>Статистическая проверка результата: отличается ли матожидание от нуля и какой просадки ждать на самом деле.</summary>
public sealed record BacktestStats(
    double TStat, double ExpectancyCiLow, double ExpectancyCiHigh,
    double AvgWinR, double AvgLossR, double BreakevenWinRate,
    double McDrawdownP50, double McDrawdownP95, double ProbProfit);

public sealed record BacktestBaseline(int Trades, double WinRate, double ExpectancyR, double ProfitFactor, double EdgeR);
public sealed record BacktestStrategySummary(string Strategy, bool Included, int Trades, int Wins, double WinRate, double TotalR, double AvgR, string Note, IReadOnlyList<string>? Details = null);
public sealed record BacktestTradeRow(string Strategy, string Symbol, string Side, string Rank, DateTime SignalUtc, DateTime EntryUtc, DateTime ExitUtc, double R, string Exit, int HoldBars);

public sealed record BacktestReport(
    decimal TargetRr,
    string TimeframePair,
    int TotalTrades,
    double TotalR,
    double WinRate,
    double AvgR,
    double MaxDrawdownR,
    double ProfitFactor,
    double ExpectancyR,
    int MaxConsecutiveLosses,
    int OpenAtEnd,
    DateTime FromUtc,
    DateTime ToUtc,
    bool WithOrderBook,
    IReadOnlyList<RankBacktestRow> Ranks,
    string MinRank = "A",
    int SkippedByRules = 0,
    int RawSignals = 0,
    BacktestBreakdown? Breakdown = null,
    BacktestBaseline? Baseline = null,
    BacktestStats? Stats = null,
    IReadOnlyList<BacktestStrategySummary>? StrategyBreakdown = null,
    IReadOnlyList<BacktestTradeRow>? TradeDetails = null);

public sealed class BacktestEngine(BybitRestClient rest, QuantScalpStrategy strategy, BybitOptions options)
{
    public int DaysBack { get; set; } = 90;
    public int MaxSymbols { get; set; } = 12;
    public decimal FundingRatePer8h { get; set; } = 0.0001m;

    private const int LtfFetchPages = 30;
    private const int MaxDegreeOfParallelism = 4;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private sealed record CachedCandles(Candle[] Data, DateTime FetchedUtc);

    // Lazy<Task>: параллельные бэктесты ждут один и тот же запрос, а не дублируют по 30 страниц к Bybit (иначе 429).
    private static readonly ConcurrentDictionary<string, Lazy<Task<CachedCandles>>> HistoryCache = new();

    private sealed record TradeStat(
        string Symbol, string Side, string Rank, double R,
        DateTime SignalUtc, DateTime EntryUtc, DateTime ExitUtc,
        string Pattern, bool HasFvg, bool HasSweep, int HourUtc,
        double AbsZ = double.NaN, double Phi = double.NaN, double BtcTrend = double.NaN, double AtrPct = double.NaN, double RevToRisk = double.NaN,
        string Exit = "", int HoldBars = 0, string Strategy = "BTC Deviation / Z-Score");

    /// <summary>Состояние рынка на момент сигнала (считается один раз на сделку, не на каждую свечу).</summary>
    private sealed record SignalCtx(double AbsZ, double Phi, double BtcTrend, double AtrPct, double RevToRisk);

    private sealed record SimResult(IReadOnlyList<TradeStat> Trades, int OpenAtEnd, DateTime From, DateTime To);

    private async Task<Candle[]> GetHistoryAsync(string symbol, string interval, int maxBars, CancellationToken ct)
    {
        var key = $"{symbol}|{interval}|{maxBars}";

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var now = DateTime.UtcNow;

            if (HistoryCache.Count > 300)
            {
                foreach (var kv in HistoryCache)
                {
                    var t = kv.Value;
                    if (t.IsValueCreated && t.Value.IsCompletedSuccessfully && now - t.Value.Result.FetchedUtc >= CacheTtl)
                        HistoryCache.TryRemove(kv);
                }
                if (HistoryCache.Count > 300) HistoryCache.Clear();
            }

            var lazy = HistoryCache.GetOrAdd(key, _ => new Lazy<Task<CachedCandles>>(
                () => FetchHistoryAsync(symbol, interval, maxBars),
                LazyThreadSafetyMode.ExecutionAndPublication));
            try
            {
                // Общий запрос не привязан к токену первого вызвавшего; свой токен только прерывает ожидание.
                var cached = await lazy.Value.WaitAsync(ct);
                if (now - cached.FetchedUtc >= CacheTtl)
                {
                    HistoryCache.TryRemove(new KeyValuePair<string, Lazy<Task<CachedCandles>>>(key, lazy));
                    continue;
                }
                return cached.Data;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                HistoryCache.TryRemove(new KeyValuePair<string, Lazy<Task<CachedCandles>>>(key, lazy));
                throw;
            }
        }

        // Три устаревших ответа подряд маловероятны; грузим напрямую без кэша.
        return (await FetchHistoryAsync(symbol, interval, maxBars)).Data;
    }

    private async Task<CachedCandles> FetchHistoryAsync(string symbol, string interval, int maxBars)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var data = await rest.GetCandlesPagedAsync(symbol, interval, maxBars, cts.Token);
        return new CachedCandles(data, DateTime.UtcNow);
    }

    public async Task<BacktestReport> RunAsync(
        string timeframePair, ScalpFilterSettings cfg, CancellationToken ct,
        bool useMakerEntry = true, DateTime? periodFromUtc = null, DateTime? periodToUtc = null, UserStrategySet? strategies = null)
    {
        if (!Timeframes.IsAllowed(timeframePair))
            throw new ArgumentException($"Связка {timeframePair} не входит в AllowedPairs.");

        var (_, lowerTf) = Timeframes.Split(timeframePair);
        var ltfBybit = Timeframes.ToBybit(lowerTf);
        var ltfDur = Timeframes.Duration(lowerTf);

        var userCfg = cfg with { UseOrderBook = false };
        var diagCfg = cfg with { UseOrderBook = false, MinRank = "-" };
        var sameRank = string.Equals(userCfg.MinRank, "-", StringComparison.OrdinalIgnoreCase);

        var main = new List<SimResult>();
        var diag = new List<SimResult>();
        var rand = new List<SimResult>();

        var zMode = string.Equals(cfg.Mode, "ZScore", StringComparison.OrdinalIgnoreCase);
        Candle[]? btcLtf = null;
        if (zMode)
        {
            var ltfNeedB = (int)(ltfDur.TotalMinutes > 0 ? DaysBack * 1440 / ltfDur.TotalMinutes : 0);
            var ltfMaxB = Math.Min(LtfFetchPages * 1000, Math.Max(1000, ltfNeedB + 100));
            btcLtf = await GetHistoryAsync("BTCUSDT", ltfBybit, ltfMaxB, ct);
        }

        await Parallel.ForEachAsync(
            options.Symbols.Where(s => !zMode || !s.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase)).Take(MaxSymbols),
            new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = ct },
            async (symbol, token) =>
            {
                var ltfBarsNeeded = (int)(ltfDur.TotalMinutes > 0 ? DaysBack * 1440 / ltfDur.TotalMinutes : 0);
                var ltfMax = Math.Min(LtfFetchPages * 1000, Math.Max(1000, ltfBarsNeeded + 100));

                var ltf = await GetHistoryAsync(symbol, ltfBybit, ltfMax, token);

                if (ltf.Length < QuantScalpStrategy.MinLtfCandles + 4)
                    return;

                var m = SimulateSymbol(symbol, ltf, ltfDur, userCfg, useMakerEntry, token, btcLtf);
                var d = sameRank ? m : SimulateSymbol(symbol, ltf, ltfDur, diagCfg, useMakerEntry, token, btcLtf);
                var rsim = SimulateRandomSymbol(symbol, ltf, ltfDur, userCfg, useMakerEntry, m.Trades.Count, token);
                lock (main) { main.Add(m); diag.Add(d); rand.Add(rsim); }
            });

        var fromUtc = main.Count == 0 ? default : main.Min(r => r.From);
        var toUtc = main.Count == 0 ? default : main.Max(r => r.To);
        var openAtEnd = main.Sum(r => r.OpenAtEnd);

        var candidates = main.SelectMany(r => r.Trades).OrderBy(t => t.SignalUtc).ToList();
        if (periodFromUtc is { } f0) candidates = candidates.Where(t => t.SignalUtc >= f0).ToList();
        if (periodToUtc is { } t0) candidates = candidates.Where(t => t.SignalUtc < t0).ToList();
        var accepted = ApplyPortfolioRules(candidates);
        var skipped = candidates.Count - accepted.Count;
        var rawTrades = diag.SelectMany(r => r.Trades).ToList();

        double eq = 0, peak = 0, maxDd = 0, grossWinR = 0, grossLossR = 0;
        var wins = 0; var curLoss = 0; var maxLoss = 0;
        foreach (var t in accepted.OrderBy(x => x.ExitUtc))
        {
            eq += t.R;
            if (eq > peak) peak = eq;
            if (peak - eq > maxDd) maxDd = peak - eq;
            if (t.R > 0) { wins++; grossWinR += t.R; curLoss = 0; }
            else if (t.R < 0)
            {
                grossLossR += -t.R;
                curLoss++;
                if (curLoss > maxLoss) maxLoss = curLoss;
            }
        }

        var n = accepted.Count;
        var totalR = Math.Round(accepted.Sum(t => t.R), 1);
        var winRate = n > 0 ? Math.Round(100.0 * wins / n, 1) : 0;
        var avgR = n > 0 ? Math.Round(totalR / n, 2) : 0;
        var pf = grossLossR > 0 ? Math.Round(grossWinR / grossLossR, 2) : (grossWinR > 0 ? 99.0 : 0.0);
        var expectancy = n > 0 ? Math.Round((grossWinR - grossLossR) / n, 3) : 0.0;

        var rows = new[] { "ZN", "SS", "S+", "S", "A", "-" }.Select(rank =>
        {
            var g = rawTrades.Where(t => t.Rank == rank).ToList();
            if (g.Count == 0) return null;
            var w = g.Count(t => t.R > 0);
            var sum = g.Sum(t => t.R);
            return new RankBacktestRow(rank, g.Count, (int)Math.Round(100.0 * w / g.Count),
                Math.Round(sum, 1), Math.Round(sum / g.Count, 2));
        }).Where(x => x is not null).Select(x => x!).ToArray();

        var breakdown = ComputeBreakdown(accepted);

        // базовая линия: случайные входы за тот же период
        var randTrades = rand.SelectMany(r => r.Trades).Where(x => !cfg.ShortOnly || x.Side == "Sell").ToList();
        if (periodFromUtc is { } rf) randTrades = randTrades.Where(x => x.SignalUtc >= rf).ToList();
        if (periodToUtc is { } rt) randTrades = randTrades.Where(x => x.SignalUtc < rt).ToList();
        BacktestBaseline? baseline = null;
        if (randTrades.Count > 0)
        {
            var rw = randTrades.Where(x => x.R > 0).Sum(x => x.R);
            var rl = -randTrades.Where(x => x.R < 0).Sum(x => x.R);
            var rExp = Math.Round((rw - rl) / randTrades.Count, 3);
            baseline = new BacktestBaseline(
                randTrades.Count,
                Math.Round(100.0 * randTrades.Count(x => x.R > 0) / randTrades.Count, 1),
                rExp,
                rl > 0 ? Math.Round(rw / rl, 2) : (rw > 0 ? 99.0 : 0.0),
                Math.Round(expectancy - rExp, 3));
        }

        var stats = ComputeStats(accepted);
        var strategyBreakdown = new List<BacktestStrategySummary>();
        var included = accepted.GroupBy(t => t.Strategy, StringComparer.OrdinalIgnoreCase);
        foreach (var group in included)
        {
            var g = group.ToList(); var winsForStrategy = g.Count(t => t.R > 0); var sum = g.Sum(t => t.R);
            strategyBreakdown.Add(new BacktestStrategySummary(group.Key, true, g.Count(), winsForStrategy,
                Math.Round(100.0 * winsForStrategy / g.Count(), 1), Math.Round(sum, 2), Math.Round(sum / g.Count(), 3),
                "Смоделирована на исторических свечах этим бэктестером."));
        }
        if (!strategyBreakdown.Any(x => x.Strategy == "BTC Deviation / Z-Score"))
            strategyBreakdown.Add(new BacktestStrategySummary("BTC Deviation / Z-Score", true, 0, 0, 0, 0, 0,
                "Стратегия проверялась, но после фильтров/лимитов закрытых сделок не осталось."));
        if (strategies is not null)
        {
            strategyBreakdown.AddRange(await CandleBreakdownAsync(strategies, periodFromUtc, periodToUtc, ct));
            var all = strategyBreakdown.Where(x => x.Included).ToList();
            var count = all.Sum(x => x.Trades);
            var allWins = all.Sum(x => x.Wins);
            var allR = all.Sum(x => x.TotalR);
            strategyBreakdown.Add(new BacktestStrategySummary("Все включённые вместе", true, count, allWins,
                count == 0 ? 0 : Math.Round(100.0 * allWins / count, 1), Math.Round(allR, 2),
                count == 0 ? 0 : Math.Round(allR / count, 3),
                "Приближённая сумма: для трёх свечных стратегий действует общий лимит до 3 разных монет на один 15-минутный сигнал; лимит BTC/Z-Score считается отдельно."));
        }
        var tradeDetails = accepted.OrderBy(t => t.SignalUtc).Select(t => new BacktestTradeRow(t.Strategy, t.Symbol, t.Side, t.Rank,
            t.SignalUtc, t.EntryUtc, t.ExitUtc, Math.Round(t.R, 3), t.Exit, t.HoldBars)).ToList();

        return new BacktestReport(
            cfg.RiskRewardRatio, timeframePair, n, totalR, winRate, avgR, Math.Round(maxDd, 1), pf, expectancy,
            maxLoss, openAtEnd, fromUtc, toUtc, WithOrderBook: false, rows,
            MinRank: userCfg.MinRank, SkippedByRules: skipped, RawSignals: rawTrades.Count, Breakdown: breakdown, Baseline: baseline, Stats: stats, StrategyBreakdown: strategyBreakdown, TradeDetails: tradeDetails);
    }

    /// <summary>Сделки трёх дополнительных стратегий по 15-минутным свечам (только включённые).</summary>
    public async Task<(Dictionary<string, List<CandleTrade>> Trades, int Loaded, int Total)> CandleTradesAsync(
        UserStrategySet set, CancellationToken ct)
    {
        var enabled = CandleHistory.Kinds.Where(k => set.Strategies[k.Kind].Enabled).ToArray();
        var trades = enabled.ToDictionary(k => k.Kind, _ => new List<CandleTrade>());
        var symbols = options.Symbols.Take(MaxSymbols).ToArray();
        var loaded = 0;
        var candidates = new List<(string Kind, CandleTrade Trade, int Priority)>();
        foreach (var symbol in enabled.Length > 0 ? symbols : [])
        {
            try
            {
                var candles = await GetHistoryAsync(symbol, "15", DaysBack * 96 + 100, ct);
                var funding = await rest.GetFundingHistoryAsync(symbol, 200, ct);
                foreach (var k in enabled)
                {
                    var priority = set.Strategies[k.Kind].Priority;
                    candidates.AddRange(CandleHistory.Run(k.Kind, set.Strategies[k.Kind].Params, candles, funding, symbol)
                        .Select(t => (Kind: k.Kind, Trade: t, Priority: priority)));
                }
                loaded++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Монета пропускается, основной бэктест не прерывается.
            }
        }

        // Portfolio-level cap: no more than three distinct symbols per 15m signal
        // timestamp across the three candle-based strategies. Resolve collisions by
        // configured strategy priority, then stable symbol/kind ordering (never by PnL).
        var accepted = candidates
            .GroupBy(x => x.Trade.Time)
            .SelectMany(g => g
                .GroupBy(x => x.Trade.Symbol, StringComparer.OrdinalIgnoreCase)
                .Select(symbolGroup => symbolGroup
                    .OrderByDescending(x => x.Priority)
                    .ThenBy(x => x.Kind, StringComparer.Ordinal)
                    .First())
                .OrderByDescending(x => x.Priority)
                .ThenBy(x => x.Trade.Symbol, StringComparer.Ordinal)
                .Take(3))
            .ToList();
        foreach (var item in accepted)
            trades[item.Kind].Add(item.Trade);

        return (trades, loaded, symbols.Length);
    }

    /// <summary>История свечей и фандинга по монетам для подбора настроек (берётся из кэша, если уже загружена).</summary>
    public async Task<List<CandleData>> LoadCandleDataAsync(CancellationToken ct)
    {
        var data = new List<CandleData>();
        foreach (var symbol in options.Symbols.Take(MaxSymbols))
        {
            try
            {
                // 180 дней: последние 90 — подбор и Test, более старые 90 — независимая проверка.
                var candles = await GetHistoryAsync(symbol, "15", DaysBack * 2 * 96 + 100, ct);
                var funding = new Dictionary<DateTime, decimal>();
                long? end = null;
                var from = DateTime.UtcNow.AddDays(-DaysBack * 2);
                for (var page = 0; page < 12; page++)
                {
                    var batch = await rest.GetFundingHistoryAsync(symbol, 200, ct, end);
                    foreach (var item in batch) funding[item.Key] = item.Value;
                    if (batch.Count < 200 || batch.Keys.Min() <= from) break;
                    end = new DateTimeOffset(DateTime.SpecifyKind(batch.Keys.Min(), DateTimeKind.Utc)).ToUnixTimeMilliseconds() - 1;
                }
                data.Add(new CandleData(symbol, candles, funding));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Монета пропускается.
            }
        }
        return data;
    }

    private async Task<List<BacktestStrategySummary>> CandleBreakdownAsync(UserStrategySet set,
        DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        var (trades, loaded, total) = await CandleTradesAsync(set, ct);
        return CandleHistory.Kinds.Select(k =>
        {
            if (!set.Strategies[k.Kind].Enabled)
                return new BacktestStrategySummary(k.Name, false, 0, 0, 0, 0, 0, "Выключена переключателем.");
            if (loaded == 0)
                return new BacktestStrategySummary(k.Name, false, 0, 0, 0, 0, 0, "Не удалось загрузить историю Bybit.");
            var list = trades[k.Kind]
                .Where(x => (fromUtc is null || x.Time >= fromUtc) && (toUtc is null || x.Time < toUtc))
                .OrderBy(x => x.Time).ToList();
            var wins = list.Count(x => x.R > 0);
            return new BacktestStrategySummary(k.Name, true, list.Count, wins,
                list.Count == 0 ? 0 : Math.Round(100.0 * wins / list.Count, 1), Math.Round(list.Sum(x => x.R), 2),
                list.Count == 0 ? 0 : Math.Round(list.Average(x => x.R), 3),
                $"Приближённо, по 15-минутным свечам: {k.Rule}. Монет: {loaded} из {total}."
                + (k.Kind == StrategyProfiles.Funding ? " История ставок — до 200 записей на монету." : ""),
                CandleDetails(list));
        }).ToList();
    }

    private static List<string> CandleDetails(List<CandleTrade> list)
    {
        var lines = new List<string>();
        if (list.Count == 0) return lines;
        var gain = list.Where(x => x.R > 0).Sum(x => x.R);
        var loss = -list.Where(x => x.R < 0).Sum(x => x.R);
        var gross = list.Sum(x => x.GrossR);
        var costs = list.Sum(x => x.CostR);
        var wins = list.Count(x => x.R > 0);
        var avg = list.Average(x => x.R);
        var variance = list.Count > 1 ? list.Sum(x => Math.Pow(x.R - avg, 2)) / (list.Count - 1) : 0;
        var sd = Math.Sqrt(variance);
        var expectancySe = list.Count > 1 ? sd / Math.Sqrt(list.Count) : 0;
        lines.Add("=== ПОЛНАЯ ДИАГНОСТИКА СТРАТЕГИИ ===");
        lines.Add($"Сделок: {list.Count}; wins/losses: {wins}/{list.Count - wins}; WR: {100.0 * wins / list.Count:0.0}%");
        lines.Add($"Net: {list.Sum(x => x.R):+0.00;-0.00;0.00} R; gross до издержек: {gross:+0.00;-0.00;0.00} R; издержки: {costs:0.00} R");
        lines.Add($"PF: {(loss > 0 ? gain / loss : gain > 0 ? 99 : 0):0.00}; expectancy: {avg:+0.000;-0.000;0.000} R; SD: {sd:0.000}; 95% CI expectancy: [{avg - 1.96 * expectancySe:0.000}; {avg + 1.96 * expectancySe:0.000}] R");
        lines.Add($"Средняя прибыль: {(wins > 0 ? list.Where(x => x.R > 0).Average(x => x.R) : 0):0.000} R; средний убыток: {(list.Any(x => x.R < 0) ? list.Where(x => x.R < 0).Average(x => x.R) : 0):0.000} R");
        lines.Add($"Gross return: {list.Sum(x => x.GrossReturnPct):+0.000;-0.000;0.000}%; costs: {list.Sum(x => x.CostReturnPct):0.000}%; max hold: {list.Max(x => x.HoldBars)} bars");
        lines.Add($"MFE среднее/медиана: {list.Average(x => x.MfePct):0.000}% / {Median(list.Select(x => (double)x.MfePct)):0.000}%; MAE среднее/медиана: {list.Average(x => x.MaePct):0.000}% / {Median(list.Select(x => (double)x.MaePct)):0.000}%");
        lines.Add($"Издержки съели {(gross != 0 ? 100 * costs / Math.Abs(gross) : 0):0.0}% абсолютного gross R (диагностическая оценка).");
        foreach (var g in list.GroupBy(x => x.Exit).OrderBy(g => g.Key))
            lines.Add($"ВЫХОД {g.Key}: {g.Count()} сделок; {g.Sum(x => x.R):+0.00;-0.00;0.00} R; WR {100.0 * g.Count(x => x.R > 0) / g.Count():0.0}%");
        foreach (var g in list.GroupBy(x => x.Side).OrderBy(g => g.Key))
            lines.Add($"НАПРАВЛЕНИЕ {(g.Key == "Buy" ? "LONG" : "SHORT")}: {g.Count()} сделок; {g.Sum(x => x.R):+0.00;-0.00;0.00} R; WR {100.0 * g.Count(x => x.R > 0) / g.Count():0.0}%; avg {g.Average(x => x.R):+0.000;-0.000;0.000} R");
        foreach (var g in list.GroupBy(x => x.Symbol).OrderBy(g => g.Sum(x => x.R)))
            lines.Add($"МОНЕТА {g.Key}: {g.Count()} сделок; {g.Sum(x => x.R):+0.00;-0.00;0.00} R; WR {100.0 * g.Count(x => x.R > 0) / g.Count():0.0}%; avg {g.Average(x => x.R):+0.000;-0.000;0.000} R");
        foreach (var g in list.GroupBy(x => x.Time.Hour / 4).OrderBy(g => g.Key))
            lines.Add($"UTC {g.Key * 4:00}–{g.Key * 4 + 3:00}: {g.Count()} сделок; {g.Sum(x => x.R):+0.00;-0.00;0.00} R; avg {g.Average(x => x.R):+0.000;-0.000;0.000} R");
        lines.Add("РАЗБИВКА ПО КАЧЕСТВУ СИГНАЛА:");
        foreach (var g in list.GroupBy(x => x.TrendAligned ? "Совпадает с трендом" : "Против/без тренда"))
            lines.Add($"{g.Key}: {g.Count()} сделок; {g.Sum(x => x.R):+0.00;-0.00;0.00} R; avg {g.Average(x => x.R):+0.000;-0.000;0.000} R");
        lines.Add($"Volume ratio среднее: {list.Average(x => x.VolumeRatio):0.00}x; signal move среднее: {list.Average(x => Math.Abs(x.SignalMovePct)):0.000}%; range width среднее: {list.Average(x => x.RangePct):0.000}%; trend deviation среднее: {list.Average(x => x.TrendPct):+0.000;-0.000;0.000}%");
        lines.Add("=== КАЖДАЯ СДЕЛКА (все поля, UTC) ===");
        foreach (var t in list.OrderBy(x => x.Time))
            lines.Add($"{t.Time:yyyy-MM-dd HH:mm} UTC | {t.Symbol} | {(t.Side == "Buy" ? "LONG" : "SHORT")} | entry {t.EntryPrice:G} @ {t.EntryTime:HH:mm} | exit {t.ExitPrice:G} @ {t.ExitTime:HH:mm} | SL {t.StopPrice:G} | TP {t.TargetPrice:G} | {t.Exit} | net {t.R:+0.000;-0.000;0.000}R / gross {t.GrossR:+0.000;-0.000;0.000}R / cost {t.CostR:0.000}R | MFE {t.MfePct:0.000}% | MAE {t.MaePct:0.000}% | vol x{t.VolumeRatio:0.00} | signal {t.SignalMovePct:+0.000;-0.000;0.000}% | range {t.RangePct:0.000}% | trend {t.TrendPct:+0.000;-0.000;0.000}% | funding {t.FundingRate:0.000000} | hold {t.HoldBars} bars");
        return lines;
    }

    private static double Median(IEnumerable<double> values)
    {
        var a = values.OrderBy(x => x).ToArray();
        if (a.Length == 0) return 0;
        var m = a.Length / 2;
        return a.Length % 2 == 0 ? (a[m - 1] + a[m]) / 2 : a[m];
    }

    /// <summary>
    /// 95% доверительный интервал матожидания (нормальное приближение), безубыточный WR при фактических средних выигрыше и проигрыше,
    /// и bootstrap по порядку сделок (1000 перемешиваний с возвращением): реалистичная просадка P50/P95 и доля прогонов с плюсом.
    /// Фиксированный seed: один и тот же набор сделок даёт одинаковый отчёт.
    /// </summary>
    private static BacktestStats? ComputeStats(List<TradeStat> trades)
    {
        var n = trades.Count;
        if (n < 10) return null;
        var rs = trades.Select(t => t.R).ToArray();
        var mean = rs.Average();
        var variance = rs.Sum(x => (x - mean) * (x - mean)) / (n - 1);
        var se = Math.Sqrt(variance / n);
        var wins = rs.Where(x => x > 0).ToArray();
        var losses = rs.Where(x => x <= 0).ToArray();
        var avgWin = wins.Length > 0 ? wins.Average() : 0.0;
        var avgLoss = losses.Length > 0 ? -losses.Average() : 0.0;
        var be = avgWin + avgLoss > 0 ? 100.0 * avgLoss / (avgWin + avgLoss) : 0.0;

        const int iters = 1000;
        var rnd = new Random(20260101);
        var dds = new double[iters];
        var positive = 0;
        for (var it = 0; it < iters; it++)
        {
            double eq = 0, peak = 0, dd = 0;
            for (var k = 0; k < n; k++)
            {
                eq += rs[rnd.Next(n)];
                if (eq > peak) peak = eq;
                if (peak - eq > dd) dd = peak - eq;
            }
            dds[it] = dd;
            if (eq > 0) positive++;
        }
        Array.Sort(dds);

        return new BacktestStats(
            TStat: se > 0 ? Math.Round(mean / se, 2) : 0,
            ExpectancyCiLow: Math.Round(mean - 1.96 * se, 3),
            ExpectancyCiHigh: Math.Round(mean + 1.96 * se, 3),
            AvgWinR: Math.Round(avgWin, 2),
            AvgLossR: Math.Round(avgLoss, 2),
            BreakevenWinRate: Math.Round(be, 1),
            McDrawdownP50: Math.Round(dds[iters / 2], 1),
            McDrawdownP95: Math.Round(dds[(int)(0.95 * (iters - 1))], 1),
            ProbProfit: Math.Round(100.0 * positive / iters, 1));
    }

    private static readonly string[] SessionNames = ["Азия 00–08", "Европа 08–13", "США 13–21", "Ночь 21–24"];

    private static string SessionOf(int hour) => hour switch
    {
        < 8 => SessionNames[0],
        < 13 => SessionNames[1],
        < 21 => SessionNames[2],
        _ => SessionNames[3]
    };

    private const int MinReliableTrades = 20;
    private const int MinKillerTrades = 15;
    private static readonly string[] DowNames = ["Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс"];

    private static BacktestBucket MakeBucket(string key, List<TradeStat> g)
    {
        var n = g.Count;
        var w = g.Count(t => t.R > 0);
        var tot = g.Sum(t => t.R);
        var mean = tot / n;
        double t = 0;
        if (n >= 3)
        {
            var sd = Math.Sqrt(g.Sum(x => (x.R - mean) * (x.R - mean)) / (n - 1));
            if (sd > 1e-9) t = mean / (sd / Math.Sqrt(n));
        }
        return new BacktestBucket(key, n, w, Math.Round(100.0 * w / n, 1), Math.Round(tot, 2), Math.Round(mean, 2), Math.Round(t, 2));
    }

    /// <summary>ord != null: порядок по возрастанию признака (ординальные срезы), иначе худшие сверху.</summary>
    private static BacktestSection? MakeSection(string id, string title, string hint, bool canFilter,
        List<TradeStat> trades, Func<TradeStat, string?> key, Func<TradeStat, double>? ord = null)
    {
        var groups = trades.Select(t => (K: key(t), T: t)).Where(x => x.K is not null)
            .GroupBy(x => x.K!, x => x.T).ToList();
        if (groups.Count < 2) return null;
        var buckets = groups.Select(g => (Bucket: MakeBucket(g.Key, g.ToList()), Ord: ord is null ? 0 : g.Min(ord)));
        var sorted = ord is null
            ? buckets.OrderBy(x => x.Bucket.TotalR)
            : buckets.OrderBy(x => x.Ord);
        return new BacktestSection(id, title, hint, canFilter, sorted.Select(x => x.Bucket).ToList());
    }

    /// <summary>Квартили по самой выборке: границы подстраиваются под данные, а не придуманы заранее.</summary>
    private static Func<TradeStat, string?> QuartileKey(List<TradeStat> trades, Func<TradeStat, double> sel, string name, Func<double, string> fmt)
    {
        var v = trades.Select(sel).Where(x => !double.IsNaN(x)).OrderBy(x => x).ToArray();
        if (v.Length < 20) return _ => null;
        double Q(double p) => v[(int)Math.Floor(p * (v.Length - 1))];
        double q1 = Q(0.25), q2 = Q(0.5), q3 = Q(0.75);
        return t =>
        {
            var x = sel(t);
            if (double.IsNaN(x)) return null;
            return x <= q1 ? $"{name} ≤ {fmt(q1)}"
                : x <= q2 ? $"{name} {fmt(q1)}–{fmt(q2)}"
                : x <= q3 ? $"{name} {fmt(q2)}–{fmt(q3)}"
                : $"{name} > {fmt(q3)}";
        };
    }

    private static DateTime WeekStart(DateTime d)
    {
        var back = ((int)d.DayOfWeek + 6) % 7;
        return d.Date.AddDays(-back);
    }

    private static BacktestBreakdown ComputeBreakdown(List<TradeStat> trades)
    {
        var secs = new List<BacktestSection?>();
        if (trades.Count == 0) return new BacktestBreakdown([], [], MinReliableTrades);

        // Вход: что известно на момент сигнала, по этим срезам можно ставить фильтры.
        secs.Add(MakeSection("side", "Направление", "Long = Z ниже нормы (альт отстал от BTC), Short = Z выше нормы.", true, trades,
            t => t.Side == "Buy" ? "Long" : "Short"));
        secs.Add(MakeSection("z", "Сила отклонения |Z|", "Глубже вход не значит лучше: на сильных отклонениях часто идёт слом связи с BTC.", true, trades,
            t => double.IsNaN(t.AbsZ) ? null : t.AbsZ < 3.0 ? "|Z| < 3.0" : t.AbsZ < 3.5 ? "|Z| 3.0–3.5" : t.AbsZ < 4.0 ? "|Z| 3.5–4.0" : "|Z| ≥ 4.0",
            t => t.AbsZ));
        secs.Add(MakeSection("phi", "Возврат к среднему (φ)", "φ — автокорреляция спреда: чем ниже, тем быстрее ряд возвращается. Показывает, нужен ли фильтр «режим».", true, trades,
            QuartileKey(trades, t => t.Phi, "φ", v => v.ToString("0.00")), t => t.Phi));
        secs.Add(MakeSection("btc", "Тренд BTC за 24 свечи", "Модуль движения BTC. Если справа минус, поможет фильтр «стоп при тренде BTC».", true, trades,
            QuartileKey(trades, t => t.BtcTrend, "BTC", v => (v * 100).ToString("0.0") + "%"), t => t.BtcTrend));
        secs.Add(MakeSection("atr", "Волатильность (ATR/цена)", "Тихий рынок съедается комиссиями, бурный выбивает стоп.", true, trades,
            QuartileKey(trades, t => t.AtrPct, "ATR", v => (v * 100).ToString("0.00") + "%"), t => t.AtrPct));
        secs.Add(MakeSection("rev", "Ход к среднему / стоп", "Ожидаемое движение до |Z|≈0 (в σ спреда) к размеру стопа. Если слева минус, цель и стоп несогласованы: включай фильтр «ход/стоп».", true, trades,
            QuartileKey(trades, t => t.RevToRisk, "×", v => v.ToString("0.00")), t => t.RevToRisk));
        secs.Add(MakeSection("session", "Сессии (UTC)", "Час открытия сигнальной свечи.", true, trades,
            t => SessionOf(t.HourUtc), t => t.HourUtc));
        secs.Add(MakeSection("hour", "Часы (UTC)", "Только часы со сделками. Мало сделок на час: смотри на сессии и t-статистику.", true, trades,
            t => $"{t.HourUtc:00}:00", t => t.HourUtc));
        secs.Add(MakeSection("dow", "Дни недели", "По дню сигнала (UTC).", true, trades,
            t => DowNames[((int)t.SignalUtc.DayOfWeek + 6) % 7], t => ((int)t.SignalUtc.DayOfWeek + 6) % 7));
        secs.Add(MakeSection("symbol", "Пары", "Худшие сверху.", true, trades, t => t.Symbol));

        // Исход и время: объясняют, ПОЧЕМУ сделки убыточны, но заранее не известны.
        secs.Add(MakeSection("exit", "Как закрылись", "Если большинство минусов в «Z сорвался» и «SL», связь с BTC ломается чаще, чем возвращается.", false, trades,
            t => string.IsNullOrEmpty(t.Exit) ? null : t.Exit));
        secs.Add(MakeSection("hold", "Время в сделке (свечей)", "Долгие сделки обычно значат, что возврата нет.", false, trades,
            t => t.HoldBars <= 1 ? "1 свеча" : t.HoldBars <= 3 ? "2–3" : t.HoldBars <= 6 ? "4–6" : t.HoldBars <= 8 ? "7–8" : "9+",
            t => t.HoldBars));
        secs.Add(MakeSection("week", "Недели", "Стабильность во времени: один плохой режим или стратегия сломана целиком.", false, trades,
            t => WeekStart(t.SignalUtc).ToString("dd.MM"), t => WeekStart(t.SignalUtc).Ticks));

        // Режимы без Z-Score (если когда-то вернутся свечные паттерны): секции появятся сами, при единственном значении пропускаются.
        secs.Add(MakeSection("pattern", "Паттерны", "", true, trades, t => t.Pattern));
        secs.Add(MakeSection("context", "Контекст SMC", "", true, trades,
            t => t.HasFvg && t.HasSweep ? "FVG + Sweep" : t.HasFvg ? "Только FVG" : t.HasSweep ? "Только Sweep" : null));

        var sections = secs.Where(x => x is not null).Select(x => x!).ToList();
        var total = trades.Sum(t => t.R);
        var killers = sections.Where(s => s.CanFilter)
            .SelectMany(s => s.Buckets.Where(b => b.Trades >= MinKillerTrades && b.TotalR < 0)
                .Select(b => new BacktestKiller(s.Title, b, Math.Round(total - b.TotalR, 2))))
            .OrderBy(k => k.Bucket.TotalR)
            .Take(6)
            .ToList();
        return new BacktestBreakdown(sections, killers, MinReliableTrades);
    }

    private List<TradeStat> ApplyPortfolioRules(List<TradeStat> candidates)
    {
        var accepted = new List<TradeStat>();
        foreach (var t in candidates)
        {
            // sig = закрытие сигнальной свечи (= открытие следующей). Позиция считается открытой, если вход <= sig и выход строго > sig:
            // сделка, закрывшаяся ровно в sig, уже освободила слот; вход ровно в sig (другой символ) слот занимает.
            var sig = t.SignalUtc;
            if (TraderService.IsNearFundingClearing(sig)) continue;

            var day = sig.Date;
            if (accepted.Count(a => a.SignalUtc.Date == day) >= options.MaxTradesPerDay) continue;

            var dayPnl = accepted.Where(a => a.ExitUtc.Date == day && a.ExitUtc <= sig).Sum(a => a.R);
            if (dayPnl <= TraderService.DailyMaxLossR) continue;

            double mult = 1.0;
            if (options.UseCorrelationGuard)
            {
                var sameSide = accepted.Count(a => a.Side == t.Side && a.EntryUtc <= sig && a.ExitUtc > sig);
                if (sameSide >= TraderService.MaxSameDirectionPositions) continue;
                if (sameSide > 0) mult *= 0.5;
            }

            var streak = 0;
            foreach (var a in accepted.Where(a => a.ExitUtc <= sig).OrderByDescending(a => a.ExitUtc))
            {
                if (a.R < 0) streak++; else break;
            }
            if (streak >= 3) mult *= 0.5;

            accepted.Add(t with { R = t.R * mult });
        }
        return accepted;
    }

    private SimResult SimulateSymbol(
        string symbol, Candle[] ltf, TimeSpan ltfDur,
        ScalpFilterSettings cfg, bool useMakerEntry, CancellationToken ct, Candle[]? btc = null)
    {
        var trades = new List<TradeStat>();
        var openCount = 0;
        var busyUntil = -1;

        Dictionary<DateTime, int>? btcIndex = null;
        if (btc is not null)
        {
            btcIndex = new Dictionary<DateTime, int>(btc.Length);
            for (var k = 0; k < btc.Length; k++) btcIndex[btc[k].Timestamp] = k;
        }

        for (var i = QuantScalpStrategy.MinLtfCandles; i < ltf.Length - 3; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i <= busyUntil) continue;

            var ltfClose = ltf[i].Timestamp + ltfDur;

            var lFrom = Math.Max(0, i - QuantScalpStrategy.LtfWindow + 1);

            ReadOnlySpan<Candle> btcSpan = default;
            if (btc is not null)
            {
                if (!btcIndex!.TryGetValue(ltf[i].Timestamp, out var bi)) continue;
                var bFrom = Math.Max(0, bi - QuantScalpStrategy.LtfWindow + 1);
                btcSpan = btc.AsSpan(bFrom, bi - bFrom + 1);
            }

            var detailed = strategy.AnalyzeDetailed(
                symbol,
                ltf.AsSpan(lFrom, i - lFrom + 1),
                null, cfg, ignoreDailyCap: true, nowUtc: ltfClose, useMakerEntry: useMakerEntry, btcLtf: btcSpan);
            if (detailed is null) continue;

            var sig = detailed.Signal;
            var ctx = BuildCtx(ltf.AsSpan(lFrom, i - lFrom + 1), btcSpan, cfg, sig);
            var (stat, bu, open) = SimulateTrade(symbol, ltf, i, sig, ltfClose, ltfDur, cfg, useMakerEntry,
                detailed.PatternFamily, detailed.HasFvg, detailed.HasSweep, btc, btcIndex, ctx);
            if (bu >= 0) busyUntil = bu;
            if (stat is null) continue;
            if (open) openCount++;
            trades.Add(stat);
        }

        return new SimResult(trades, openCount, ltf[0].Timestamp, ltf[^1].Timestamp);
    }

    private static SignalCtx BuildCtx(ReadOnlySpan<Candle> ltfWin, ReadOnlySpan<Candle> btcWin, ScalpFilterSettings cfg, TradingSignal sig)
    {
        double z = double.NaN, phi = double.NaN, trend = double.NaN, rev = double.NaN;
        if (!btcWin.IsEmpty)
        {
            if (QuantScalpStrategy.TryGetSignalDiagnostics(ltfWin, btcWin, cfg.ZWindow, cfg.BetaAdjust, out var zz, out var pp, out var rp))
            { z = Math.Abs(zz); phi = pp; rev = rp; }
            if (btcWin.Length >= 25 && btcWin[^25].Close > 0)
                trend = Math.Abs((double)((btcWin[^1].Close - btcWin[^25].Close) / btcWin[^25].Close));
        }
        var atr = Indicators.Atr(ltfWin, 14);
        var close = ltfWin[^1].Close;
        var atrPct = atr > 0 && close > 0 ? (double)(atr / close) : double.NaN;
        var riskPct = sig.EntryPrice > 0 ? (double)(Math.Abs(sig.EntryPrice - sig.StopLoss) / sig.EntryPrice) : 0.0;
        var revToRisk = riskPct > 0 && !double.IsNaN(rev) ? rev / riskPct : double.NaN;
        return new SignalCtx(z, phi, trend, atrPct, revToRisk);
    }

    private (TradeStat? Stat, int BusyUntil, bool OpenAtEnd) SimulateTrade(
        string symbol, Candle[] ltf, int i, TradingSignal sig, DateTime ltfClose, TimeSpan ltfDur,
        ScalpFilterSettings cfg, bool useMakerEntry,
        string pattern, bool hasFvg, bool hasSweep,
        Candle[]? btc = null, Dictionary<DateTime, int>? btcIndex = null, SignalCtx? ctx = null)
    {
        var openAtEnd = false;
        var exitWhy = "";
        var zExits = btc is not null && btcIndex is not null && string.Equals(cfg.Mode, "ZScore", StringComparison.OrdinalIgnoreCase);
        var zw = cfg.ZWindow;
        var zBreak = QuantScalpStrategy.ZBreakLevel(cfg.ZMax);
        var buy = sig.Side == "Buy";

        decimal entry;
        int fillBar;
        var makerEntry = false;

        if (useMakerEntry)
        {
            // Как в live: PostOnly-лимитка живёт MakerTimeoutSeconds (25 с) и затем снимается, то есть только в начале
            // следующей свечи. Дальше одной свечи лимитка не живёт. Внутрисвечный путь неизвестен, поэтому:
            //  - если свеча открылась уже «за» лимиткой, PostOnly был бы отклонён биржей -> входа нет (как в live);
            //  - иначе цена должна успеть пройти сквозь уровень за долю свечи 25 с / длительность ТФ
            //    (линейное приближение движения от Open к экстремуму).
            var limit = sig.EntryPrice;
            var k = i + 1;
            if (k > ltf.Length - 2) return (null, -1, false);
            ref readonly var c = ref ltf[k];
            var crossesBook = buy ? c.Open < limit : c.Open > limit;
            var windowShare = (decimal)Math.Clamp(TraderService.MakerTimeoutSeconds / Math.Max(1.0, ltfDur.TotalSeconds), 0.01, 1.0);
            var reach = buy ? c.Open - windowShare * (c.Open - c.Low) : c.Open + windowShare * (c.High - c.Open);
            var through = limit * 0.0005m; // пробой лимитки минимум на 0.05% (аудит v9)
            var filled = !crossesBook && (buy ? reach < limit - through : reach > limit + through);
            if (!filled)
                return (null, k, false);
            fillBar = k; entry = limit; makerEntry = true;
        }
        else
        {
            // Рыночный вход по открытию следующей свечи: сигнал построен только на закрытых барах до i включительно.
            fillBar = i + 1;
            entry = ltf[fillBar].Open;
        }

        var stop0 = sig.StopLoss;
        if (buy ? entry <= stop0 : entry >= stop0) return (null, -1, false);
        var riskDist = Math.Abs(entry - stop0);
        if (riskDist <= 0) return (null, -1, false);

        // RR берём из самого сигнала (как в live): режим ZScore ограничивает его сверху, а настройка пользователя может быть выше.
        var sigRisk = Math.Abs(sig.EntryPrice - sig.StopLoss);
        var rr = sigRisk > 0
            ? Math.Abs(sig.TakeProfit - sig.EntryPrice) / sigRisk
            : (cfg.RiskRewardRatio > 0 ? cfg.RiskRewardRatio : 1.2m);
        var tp = buy ? entry + riskDist * rr : entry - riskDist * rr;

        var lossPerUnit = TradingCosts.LossPerUnitAtSl(entry, stop0, makerEntry);
        if (lossPerUnit <= 0) return (null, -1, false);

        // На Bybit V5 стандартный TP/SL срабатывает как рыночный ордер: выход по Taker-комиссии с проскальзыванием
        var tpNetPerUnit = TradingCosts.ProfitPerUnitAtTp(entry, tp, makerEntry, makerExit: false, includeSlippage: true);
        var tpR = (double)(tpNetPerUnit / lossPerUnit);

        var entryTime = ltf[fillBar].Timestamp;
        var r = 0.0;

        // Частичная фиксация и перенос стопа в безубыток — как в live (ProcessTickAsync/UpdateAdaptiveStopLossAsync).
        var partialFrac = cfg.PartialCloseFraction > 0m ? Math.Clamp(cfg.PartialCloseFraction, 0.1m, 0.9m) : 0m;
        var partialR = rr > 0.6m ? Math.Min(cfg.PartialTakeProfitR, rr - 0.1m) : cfg.PartialTakeProfitR;
        var partialPrice = buy ? entry + riskDist * partialR : entry - riskDist * partialR;
        var partialDone = false;
        var realizedR = 0.0;
        var curStop = stop0;
        double LegR(decimal exitPrice)
        {
            var g = buy ? exitPrice - entry : entry - exitPrice;
            var f = entry * (makerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee) + exitPrice * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct) + (makerEntry ? 0m : entry * TradingCosts.TakerSlippagePct);
            return (double)((g - f) / lossPerUnit);
        }
        var exitIdx = -1;
        var exitTime = default(DateTime);

        // На свече входа проверяем только SL (худший сценарий)
        ref readonly var fc = ref ltf[fillBar];
        if (buy ? fc.Low <= stop0 : fc.High >= stop0)
        {
            r = -1.0;
            exitWhy = "SL на свече входа";
            exitIdx = fillBar;
            exitTime = fc.Timestamp + ltfDur;
        }
        else
        {
            for (var j = fillBar + 1; j < ltf.Length; j++)
            {
                ref readonly var c = ref ltf[j];
                var hitSl = buy ? c.Low <= curStop : c.High >= curStop;

                if (hitSl)
                {
                    exitWhy = partialDone ? (cfg.MoveStopToBeAfterPartial ? "BE" : "SL после частичной") : "SL";
                    r = partialDone ? LegR(curStop) : -1.0;
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }
                // Частичная фиксация: уровень достигнут на этой свече (SL уже проверен первым — худший сценарий).
                if (!partialDone && partialFrac > 0m && (buy ? c.High >= partialPrice : c.Low <= partialPrice))
                {
                    partialDone = true;
                    realizedR = (double)partialFrac * LegR(partialPrice);
                    if (cfg.MoveStopToBeAfterPartial)
                    {
                        var feeBuf = entry * (TradingCosts.MakerFee + TradingCosts.TakerFee);
                        var be = buy ? entry + feeBuf : entry - feeBuf;
                        if (buy ? be > curStop : be < curStop) curStop = be; // действует со следующей свечи
                    }
                }
                var hitTp = buy ? c.High >= tp : c.Low <= tp;
                if (hitTp)
                {
                    exitWhy = "TP";
                    r = tpR;
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }

                // Свеча дошла до частичной фиксации, но закрылась по ту сторону безубытка: порядок внутри свечи неизвестен,
                // в live стоп уже стоял бы в BE и сработал бы -> считаем выход по BE (консервативно).
                if (partialDone && cfg.MoveStopToBeAfterPartial && curStop != stop0
                    && (buy ? c.Close <= curStop : c.Close >= curStop))
                {
                    exitWhy = "BE";
                    r = LegR(curStop);
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }

                // Выходы как в live: возврат Z к нулю, срыв Z, стоп по времени (на закрытии свечи).
                string? soft = null;
                if (zExits && btcIndex!.TryGetValue(c.Timestamp, out var bj) && j + 1 >= zw && bj + 1 >= zw
                    && QuantScalpStrategy.TryGetCurrentZScore(ltf.AsSpan(j - zw + 1, zw), btc!.AsSpan(bj - zw + 1, zw), out var zj, zw, cfg.BetaAdjust, sig.Beta))
                {
                    if (buy ? zj >= -QuantScalpStrategy.ZSoftExit : zj <= QuantScalpStrategy.ZSoftExit) soft = "Z вернулся к 0";
                    else if (buy ? zj <= -zBreak : zj >= zBreak) soft = "Z сорвался";
                }
                if (soft is null && !partialDone && cfg.TimeStopBars > 0 && j - fillBar >= cfg.TimeStopBars)
                {
                    var prog = (double)((buy ? c.Close - entry : entry - c.Close) / riskDist);
                    if (prog < (double)cfg.TimeStopMinProgressR) soft = "Тайм-стоп";
                }
                if (soft is not null)
                {
                    exitWhy = soft;
                    var gross = buy ? c.Close - entry : entry - c.Close;
                    var fee = entry * (makerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee) + c.Close * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct) + (makerEntry ? 0m : entry * TradingCosts.TakerSlippagePct);
                    r = (double)((gross - fee) / lossPerUnit);
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }
            }
        }

        if (exitIdx < 0)
        {
            ref readonly var last = ref ltf[^1];
            var gross = buy ? last.Close - entry : entry - last.Close;
            var fee = entry * (makerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee) + last.Close * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct) + (makerEntry ? 0m : entry * TradingCosts.TakerSlippagePct);
            r = (double)((gross - fee) / lossPerUnit);
            exitIdx = ltf.Length - 1;
            exitTime = last.Timestamp + ltfDur;
            exitWhy = "Конец данных";
            openAtEnd = true;
        }

        if (partialDone) r = realizedR + (double)(1m - partialFrac) * r;
        r += CalcFundingR(entryTime, exitTime, entry, buy, FundingRatePer8h, lossPerUnit);
        var stat = new TradeStat(
            symbol, sig.Side, sig.Rank, r, ltfClose, entryTime, exitTime,
            pattern, hasFvg, hasSweep, ltf[i].Timestamp.Hour,
            ctx?.AbsZ ?? double.NaN, ctx?.Phi ?? double.NaN, ctx?.BtcTrend ?? double.NaN, ctx?.AtrPct ?? double.NaN, ctx?.RevToRisk ?? double.NaN,
            exitWhy, Math.Max(0, exitIdx - fillBar), "BTC Deviation / Z-Score");
        return (stat, exitIdx, openAtEnd);
    }

    private static int StableSeed(string s)
    {
        var h = 17;
        foreach (var ch in s) h = unchecked(h * 31 + ch);
        return h;
    }

    /// <summary>
    /// Базовая линия «случайные входы»: то же число сделок, те же стоп/тейк/комиссии, но случайные время и сторона.
    /// Показывает, что даёт сама геометрия стопа и тейка без сигнала стратегии.
    /// </summary>
    private SimResult SimulateRandomSymbol(
        string symbol, Candle[] ltf, TimeSpan ltfDur, ScalpFilterSettings cfg,
        bool useMakerEntry, int count, CancellationToken ct)
    {
        var rnd = new Random(StableSeed(symbol));
        var trades = new List<TradeStat>();
        var openCount = 0;
        var lo = QuantScalpStrategy.MinLtfCandles;
        var hi = ltf.Length - 4;
        if (count <= 0 || hi <= lo)
            return new SimResult(trades, 0, ltf[0].Timestamp, ltf[^1].Timestamp);

        var rr = Math.Min(cfg.RiskRewardRatio > 0 ? cfg.RiskRewardRatio : 1.2m, cfg.ZRrCap > 0m ? cfg.ZRrCap : 1.2m);
        var attempts = 0;
        while (trades.Count < count && attempts++ < count * 30)
        {
            ct.ThrowIfCancellationRequested();
            var i = rnd.Next(lo, hi);
            var lFrom = Math.Max(0, i - QuantScalpStrategy.LtfWindow + 1);
            var atr = Indicators.Atr(ltf.AsSpan(lFrom, i - lFrom + 1), 14);
            var close = ltf[i].Close;
            if (atr <= 0 || close <= 0) continue;

            var stopDist = Math.Max(2.0m * atr, close * 0.015m);
            var buy = rnd.Next(2) == 0;
            var sl = buy ? close - stopDist : close + stopDist;
            var tp = buy ? close + stopDist * rr : close - stopDist * rr;
            var sig = new TradingSignal(symbol, buy ? "Buy" : "Sell", close, sl, tp, 60, "A", "Random", DateTime.UtcNow);

            var (stat, _, open) = SimulateTrade(symbol, ltf, i, sig, ltf[i].Timestamp + ltfDur, ltfDur, cfg,
                useMakerEntry, "Random", false, false);
            if (stat is null) continue;
            if (open) openCount++;
            trades.Add(stat);
        }
        return new SimResult(trades, openCount, ltf[0].Timestamp, ltf[^1].Timestamp);
    }

    private static double CalcFundingR(DateTime entryTime, DateTime exitTime, decimal entry, bool buy, decimal ratePer8h, decimal lossPerUnit)
    {
        var intervals = TradingCosts.FundingIntervals(entryTime, exitTime);
        if (intervals <= 0) return 0.0;
        var fund = (double)(TradingCosts.FundingPerUnit(entry, ratePer8h, intervals) / lossPerUnit);
        return buy ? -fund : fund;
    }
}
