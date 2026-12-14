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
        double AtrPct, string Exit, int HoldBars, string Strategy = StrategyName);

    private const string StrategyName = "TradingCount (SMC + Нисон)";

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
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        var data = await rest.GetCandlesPagedAsync(symbol, interval, maxBars, cts.Token);
        return new CachedCandles(data, DateTime.UtcNow);
    }

    public async Task<BacktestReport> RunAsync(
        string timeframePair, ScalpFilterSettings cfg, CancellationToken ct,
        bool useMakerEntry = true, DateTime? periodFromUtc = null, DateTime? periodToUtc = null,
        IReadOnlyList<string>? symbols = null, int? days = null)
    {
        if (!Timeframes.IsAllowed(timeframePair))
            throw new ArgumentException($"Связка {timeframePair} не входит в AllowedPairs.");

        var (higherTf, lowerTf) = Timeframes.Split(timeframePair);
        var htfDur = Timeframes.Duration(higherTf);
        var ltfDur = Timeframes.Duration(lowerTf);
        var span = TimeSpan.FromDays(days ?? DaysBack);
        var ltfMax = Math.Min(LtfFetchPages * 1000, (int)(span / ltfDur) + QuantScalpStrategy.MinLtfCandles + 1);
        var htfMax = Math.Min(LtfFetchPages * 1000, (int)(span / htfDur) + QuantScalpStrategy.HtfWindow + 40);

        var diagCfg = cfg with { MinRank = "-" };
        var sameRank = cfg.MinRank == "-";
        var main = new List<SimResult>();
        var diag = new List<SimResult>();

        // Фильтр поводыря BTC — тот же, что в сканере.
        var btcHtf = await GetHistoryAsync("BTCUSDT", Timeframes.ToBybit(higherTf), htfMax, ct);
        if (btcHtf.Length > 0) btcHtf = btcHtf[..^1];

        await Parallel.ForEachAsync(
            (symbols ?? options.Symbols).Take(symbols?.Count ?? MaxSymbols),
            new ParallelOptions { MaxDegreeOfParallelism = MaxDegreeOfParallelism, CancellationToken = ct },
            async (symbol, token) =>
            {
                var htf = await GetHistoryAsync(symbol, Timeframes.ToBybit(higherTf), htfMax, token);
                var ltf = await GetHistoryAsync(symbol, Timeframes.ToBybit(lowerTf), ltfMax, token);
                if (htf.Length <= QuantScalpStrategy.MinHtfCandles || ltf.Length <= QuantScalpStrategy.MinLtfCandles) return;
                // Последняя свеча ещё формируется.
                htf = htf[..^1];
                ltf = ltf[..^1];

                var m = SimulateSymbol(symbol, htf, ltf, btcHtf, htfDur, ltfDur, cfg, token);
                var d = sameRank ? m : SimulateSymbol(symbol, htf, ltf, btcHtf, htfDur, ltfDur, diagCfg, token);
                lock (main) { main.Add(m); diag.Add(d); }
            });

        bool InPeriod(TradeStat t) =>
            (periodFromUtc is not { } f || t.SignalUtc >= f) && (periodToUtc is not { } to || t.SignalUtc < to);

        var fromUtc = main.Count == 0 ? default : main.Min(r => r.From);
        var toUtc = main.Count == 0 ? default : main.Max(r => r.To);
        var openAtEnd = main.Sum(r => r.OpenAtEnd);
        var accepted = main.SelectMany(r => r.Trades).Where(InPeriod).OrderBy(t => t.SignalUtc).ToList();
        var rawTrades = diag.SelectMany(r => r.Trades).Where(InPeriod).ToList();

        double eq = 0, peak = 0, maxDd = 0, grossWinR = 0, grossLossR = 0;
        var wins = 0; var curLoss = 0; var maxLoss = 0;
        foreach (var t in accepted.OrderBy(x => x.SignalUtc))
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

        var strategyBreakdown = new List<BacktestStrategySummary>
        {
            new(StrategyName, true, n, wins, winRate, totalR, avgR, "Логика входа, стопа и тейка перенесена из TradingCountBot.")
        };
        var tradeDetails = accepted.Select(t => new BacktestTradeRow(t.Strategy, t.Symbol, t.Side, t.Rank,
            t.SignalUtc, t.EntryUtc, t.ExitUtc, Math.Round(t.R, 3), t.Exit, t.HoldBars)).ToList();

        return new BacktestReport(
            cfg.RiskRewardRatio, timeframePair, n, totalR, winRate, avgR, Math.Round(maxDd, 1), pf, expectancy,
            maxLoss, openAtEnd, fromUtc, toUtc, WithOrderBook: false, rows,
            MinRank: cfg.MinRank, SkippedByRules: 0, RawSignals: rawTrades.Count, Breakdown: ComputeBreakdown(accepted),
            Baseline: null, Stats: ComputeStats(accepted), StrategyBreakdown: strategyBreakdown, TradeDetails: tradeDetails);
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
        secs.Add(MakeSection("side", "Направление", "Long по восходящему тренду, Short по нисходящему.", true, trades,
            t => t.Side == "Buy" ? "Long" : "Short"));
        secs.Add(MakeSection("atr", "Волатильность (ATR/цена)", "Тихий рынок съедается комиссиями, бурный выбивает стоп.", true, trades,
            QuartileKey(trades, t => t.AtrPct, "ATR", v => (v * 100).ToString("0.00") + "%"), t => t.AtrPct));
        secs.Add(MakeSection("session", "Сессии (UTC)", "Час открытия сигнальной свечи.", true, trades,
            t => SessionOf(t.HourUtc), t => t.HourUtc));
        secs.Add(MakeSection("hour", "Часы (UTC)", "Только часы со сделками. Мало сделок на час: смотри на сессии и t-статистику.", true, trades,
            t => $"{t.HourUtc:00}:00", t => t.HourUtc));
        secs.Add(MakeSection("dow", "Дни недели", "По дню сигнала (UTC).", true, trades,
            t => DowNames[((int)t.SignalUtc.DayOfWeek + 6) % 7], t => ((int)t.SignalUtc.DayOfWeek + 6) % 7));
        secs.Add(MakeSection("symbol", "Пары", "Худшие сверху.", true, trades, t => t.Symbol));

        // Исход и время: объясняют, ПОЧЕМУ сделки убыточны, но заранее не известны.
        secs.Add(MakeSection("exit", "Как закрылись", "Исход сделки: стоп или тейк.", false, trades,
            t => string.IsNullOrEmpty(t.Exit) ? null : t.Exit));
        secs.Add(MakeSection("hold", "Время в сделке (свечей)", "Долгие сделки обычно значат, что возврата нет.", false, trades,
            t => t.HoldBars <= 1 ? "1 свеча" : t.HoldBars <= 3 ? "2–3" : t.HoldBars <= 6 ? "4–6" : t.HoldBars <= 8 ? "7–8" : "9+",
            t => t.HoldBars));
        secs.Add(MakeSection("week", "Недели", "Стабильность во времени: один плохой режим или стратегия сломана целиком.", false, trades,
            t => WeekStart(t.SignalUtc).ToString("dd.MM"), t => WeekStart(t.SignalUtc).Ticks));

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

    /// <summary>Исполнение как в TradingCountBot: лимитный вход 3 свечи, дальше только стоп или тейк; в одной свече оба — стоп.</summary>
    private SimResult SimulateSymbol(
        string symbol, Candle[] htf, Candle[] ltf, Candle[] btc, TimeSpan htfDur, TimeSpan ltfDur,
        ScalpFilterSettings cfg, CancellationToken ct)
    {
        const int entryTtl = 3;
        var trades = new List<TradeStat>();
        var open = 0;
        var h = 0;
        var b = 0;
        var busyUntil = -1;

        for (var i = QuantScalpStrategy.MinLtfCandles - 1; i < ltf.Length; i++)
        {
            if ((i & 0xFF) == 0) ct.ThrowIfCancellationRequested();
            if (i <= busyUntil) continue;

            var close = ltf[i].Timestamp + ltfDur;
            while (h < htf.Length && htf[h].Timestamp + htfDur <= close) h++;
            if (h < QuantScalpStrategy.MinHtfCandles) continue;

            var hFrom = Math.Max(0, h - QuantScalpStrategy.HtfWindow);
            var lFrom = Math.Max(0, i - QuantScalpStrategy.LtfWindow + 1);
            var win = ltf.AsSpan(lFrom, i - lFrom + 1);
            var sig = strategy.Analyze(htf.AsSpan(hFrom, h - hFrom), win, cfg);
            if (sig.Type == SignalType.None) continue;

            var buy = sig.Type == SignalType.Buy;
            if (cfg.BtcFilter && !symbol.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase))
            {
                while (b < btc.Length && btc[b].Timestamp + htfDur <= close) b++;
                if (!QuantScalpStrategy.LeaderAllows(buy ? "Buy" : "Sell", btc.AsSpan(0, b))) continue;
            }
            decimal entry = sig.EntryPrice, sl = sig.StopLoss, tp = sig.TakeProfit;
            var lastWait = Math.Min(ltf.Length - 1, i + entryTtl);
            var fill = -1;
            for (var j = i + 1; j <= lastWait; j++)
                if (buy ? ltf[j].Low < entry : ltf[j].High > entry) { fill = j; break; }
            if (fill < 0) { busyUntil = lastWait; continue; }

            var loss = TradingCosts.LossPerUnitAtSl(entry, sl, makerEntry: true, includeSlippage: false);
            var tpR = loss > 0 ? (double)(TradingCosts.ProfitPerUnitAtTp(entry, tp, makerEntry: true, makerExit: true, includeSlippage: false) / loss) : 0;

            var exit = "";
            double r = 0;
            var exitIdx = ltf.Length - 1;
            if (buy ? ltf[fill].Low <= sl : ltf[fill].High >= sl) { exit = "SL"; r = -1.0; exitIdx = fill; }
            else
            {
                for (var j = fill + 1; j < ltf.Length; j++)
                {
                    var c = ltf[j];
                    if (buy ? c.Low <= sl : c.High >= sl) { exit = "SL"; r = -1.0; exitIdx = j; break; }
                    if (buy ? c.High >= tp : c.Low <= tp) { exit = "TP"; r = tpR; exitIdx = j; break; }
                }
            }

            busyUntil = exitIdx;
            if (exit.Length == 0) { open++; continue; }

            var atr = QuantScalpStrategy.Atr(win, QuantScalpStrategy.AtrPeriod);
            trades.Add(new TradeStat(symbol, buy ? "Buy" : "Sell", QuantScalpStrategy.ToRank(sig.Confidence), r,
                close, ltf[fill].Timestamp, ltf[exitIdx].Timestamp + ltfDur,
                sig.Pattern, sig.HasFvg, sig.HasSweep, ltf[i].Timestamp.Hour,
                entry > 0 ? (double)(atr / entry) : double.NaN, exit, exitIdx - fill + 1));
        }

        return new SimResult(trades, open, ltf[0].Timestamp, ltf[^1].Timestamp);
    }
}
