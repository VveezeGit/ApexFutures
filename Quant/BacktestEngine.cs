using System.Collections.Concurrent;
using ApexFutures.Exchange;
using ApexFutures.Models;
using ApexFutures.Trading;

namespace ApexFutures.Quant;

public sealed record RankBacktestRow(string Rank, int Trades, int WinRate, double TotalR, double AvgR);

public sealed record BacktestBucket(string Key, int Trades, int Wins, double WinRate, double TotalR, double AvgR);

public sealed record BacktestBreakdown(
    IReadOnlyList<BacktestBucket> Patterns,
    IReadOnlyList<BacktestBucket> Context,
    IReadOnlyList<BacktestBucket> Sessions,
    IReadOnlyList<BacktestBucket> Hours,
    IReadOnlyList<BacktestBucket> Symbols);

public sealed record BacktestBaseline(int Trades, double WinRate, double ExpectancyR, double ProfitFactor, double EdgeR);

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
    string MinRank = "B",
    int SkippedByRules = 0,
    int RawSignals = 0,
    BacktestBreakdown? Breakdown = null,
    BacktestBaseline? Baseline = null);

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
        string Pattern, bool HasFvg, bool HasSweep, int HourUtc);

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
        bool useMakerEntry = true, DateTime? periodFromUtc = null, DateTime? periodToUtc = null)
    {
        if (!Timeframes.IsAllowed(timeframePair))
            throw new ArgumentException($"Связка {timeframePair} не входит в AllowedPairs.");

        var (_, lowerTf) = Timeframes.Split(timeframePair);
        var ltfBybit = Timeframes.ToBybit(lowerTf);
        var ltfDur = Timeframes.Duration(lowerTf);

        var userCfg = cfg with { UseOrderBook = false };
        var diagCfg = cfg with { UseOrderBook = false, MinRank = "C" };
        var sameRank = string.Equals(userCfg.MinRank, "C", StringComparison.OrdinalIgnoreCase);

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

        var rows = new[] { "SS", "S+", "A", "B", "C" }.Select(rank =>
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
        var randTrades = rand.SelectMany(r => r.Trades).ToList();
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

        return new BacktestReport(
            cfg.RiskRewardRatio, timeframePair, n, totalR, winRate, avgR, Math.Round(maxDd, 1), pf, expectancy,
            maxLoss, openAtEnd, fromUtc, toUtc, WithOrderBook: false, rows,
            MinRank: userCfg.MinRank, SkippedByRules: skipped, RawSignals: rawTrades.Count, Breakdown: breakdown, Baseline: baseline);
    }

    private static readonly string[] SessionNames = ["Азия 00–08", "Европа 08–13", "США 13–21", "Ночь 21–24"];

    private static string SessionOf(int hour) => hour switch
    {
        < 8 => SessionNames[0],
        < 13 => SessionNames[1],
        < 21 => SessionNames[2],
        _ => SessionNames[3]
    };

    private static BacktestBucket MakeBucket(string key, List<TradeStat> g)
    {
        var w = g.Count(t => t.R > 0);
        var tot = g.Sum(t => t.R);
        return new BacktestBucket(
            key, g.Count, w,
            Math.Round(100.0 * w / g.Count, 1),
            Math.Round(tot, 2),
            Math.Round(tot / g.Count, 2));
    }

    private static BacktestBreakdown ComputeBreakdown(List<TradeStat> trades)
    {
        var patterns = trades.GroupBy(t => t.Pattern)
            .Select(g => MakeBucket(g.Key, g.ToList()))
            .OrderByDescending(b => b.TotalR)
            .ToList();

        var context = trades.GroupBy(t => t.HasFvg && t.HasSweep ? "FVG + Sweep" : t.HasFvg ? "Только FVG" : t.HasSweep ? "Только Sweep" : "—")
            .Select(g => MakeBucket(g.Key, g.ToList()))
            .OrderByDescending(b => b.TotalR)
            .ToList();

        var sessions = trades.GroupBy(t => SessionOf(t.HourUtc))
            .Select(g => MakeBucket(g.Key, g.ToList()))
            .OrderBy(b => Array.IndexOf(SessionNames, b.Key))
            .ToList();

        var hours = trades.GroupBy(t => t.HourUtc)
            .OrderBy(g => g.Key)
            .Select(g => MakeBucket($"{g.Key:00}:00", g.ToList()))
            .ToList();

        var symbols = trades.GroupBy(t => t.Symbol)
            .Select(g => MakeBucket(g.Key, g.ToList()))
            .OrderByDescending(b => b.TotalR)
            .ToList();

        return new BacktestBreakdown(patterns, context, sessions, hours, symbols);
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
            var (stat, bu, open) = SimulateTrade(symbol, ltf, i, sig, ltfClose, ltfDur, cfg, useMakerEntry,
                detailed.PatternFamily, detailed.HasFvg, detailed.HasSweep, btc, btcIndex);
            if (bu >= 0) busyUntil = bu;
            if (stat is null) continue;
            if (open) openCount++;
            trades.Add(stat);
        }

        return new SimResult(trades, openCount, ltf[0].Timestamp, ltf[^1].Timestamp);
    }

    private (TradeStat? Stat, int BusyUntil, bool OpenAtEnd) SimulateTrade(
        string symbol, Candle[] ltf, int i, TradingSignal sig, DateTime ltfClose, TimeSpan ltfDur,
        ScalpFilterSettings cfg, bool useMakerEntry,
        string pattern, bool hasFvg, bool hasSweep,
        Candle[]? btc = null, Dictionary<DateTime, int>? btcIndex = null)
    {
        var openAtEnd = false;
        var zExits = btc is not null && btcIndex is not null && string.Equals(cfg.Mode, "ZScore", StringComparison.OrdinalIgnoreCase);
        var zw = cfg.ZWindow;
        var zBreak = (double)cfg.ZMax - 0.3;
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
            var filled = !crossesBook && (buy ? reach < limit : reach > limit);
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
        var exitIdx = -1;
        var exitTime = default(DateTime);

        // На свече входа проверяем только SL (худший сценарий)
        ref readonly var fc = ref ltf[fillBar];
        if (buy ? fc.Low <= stop0 : fc.High >= stop0)
        {
            r = -1.0;
            exitIdx = fillBar;
            exitTime = fc.Timestamp + ltfDur;
        }
        else
        {
            for (var j = fillBar + 1; j < ltf.Length; j++)
            {
                ref readonly var c = ref ltf[j];
                var hitSl = buy ? c.Low <= stop0 : c.High >= stop0;
                var hitTp = buy ? c.High >= tp : c.Low <= tp;

                if (hitSl)
                {
                    r = -1.0;
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }
                if (hitTp)
                {
                    r = tpR;
                    exitIdx = j;
                    exitTime = c.Timestamp + ltfDur;
                    break;
                }

                // Выходы как в live: возврат Z к нулю, срыв Z, стоп по времени (на закрытии свечи).
                var soft = false;
                if (zExits && btcIndex!.TryGetValue(c.Timestamp, out var bj) && j + 1 >= zw && bj + 1 >= zw
                    && QuantScalpStrategy.TryGetCurrentZScore(ltf.AsSpan(j - zw + 1, zw), btc!.AsSpan(bj - zw + 1, zw), out var zj, zw, cfg.BetaAdjust))
                {
                    if (buy ? zj >= -0.2 : zj <= 0.2) soft = true;
                    else if (buy ? zj <= -zBreak : zj >= zBreak) soft = true;
                }
                if (!soft && cfg.TimeStopBars > 0 && j - fillBar >= cfg.TimeStopBars)
                {
                    var prog = (double)((buy ? c.Close - entry : entry - c.Close) / riskDist);
                    if (prog < (double)cfg.TimeStopMinProgressR) soft = true;
                }
                if (soft)
                {
                    var gross = buy ? c.Close - entry : entry - c.Close;
                    var fee = entry * (makerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee) + c.Close * TradingCosts.TakerFee;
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
            var fee = entry * (makerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee) + last.Close * TradingCosts.TakerFee;
            r = (double)((gross - fee) / lossPerUnit);
            exitIdx = ltf.Length - 1;
            exitTime = last.Timestamp + ltfDur;
            openAtEnd = true;
        }

        r += CalcFundingR(entryTime, exitTime, entry, buy, FundingRatePer8h, lossPerUnit);
        var stat = new TradeStat(
            symbol, sig.Side, sig.Rank, r, ltfClose, entryTime, exitTime,
            pattern, hasFvg, hasSweep, ltf[i].Timestamp.Hour);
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

        var rr = Math.Min(cfg.RiskRewardRatio > 0 ? cfg.RiskRewardRatio : 1.2m, 1.2m);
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
            var sig = new TradingSignal(symbol, buy ? "Buy" : "Sell", close, sl, tp, 60, "B", "Random", DateTime.UtcNow);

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
