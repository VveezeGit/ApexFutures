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
    BacktestBreakdown? Breakdown = null);

public sealed class BacktestEngine(BybitRestClient rest, QuantScalpStrategy strategy, BybitOptions options)
{
    public int DaysBack { get; set; } = 90;
    public int MaxSymbols { get; set; } = 12;
    public decimal FundingRatePer8h { get; set; } = 0.0001m;

    private const int HtfFetchPages = 10;
    private const int LtfFetchPages = 30;
    private const int MaxDegreeOfParallelism = 4;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

    private sealed record CachedCandles(Candle[] Data, DateTime FetchedUtc);
    private static readonly ConcurrentDictionary<string, CachedCandles> HistoryCache = new();

    private sealed record TradeStat(
        string Symbol, string Side, string Rank, double R,
        DateTime SignalUtc, DateTime EntryUtc, DateTime ExitUtc,
        string Pattern, bool HasFvg, bool HasSweep, int HourUtc);

    private sealed record SimResult(IReadOnlyList<TradeStat> Trades, int OpenAtEnd, DateTime From, DateTime To);

    private async Task<Candle[]> GetHistoryAsync(string symbol, string interval, int maxBars, CancellationToken ct)
    {
        var key = $"{symbol}|{interval}|{maxBars}";
        var now = DateTime.UtcNow;
        if (HistoryCache.TryGetValue(key, out var hit) && now - hit.FetchedUtc < CacheTtl)
            return hit.Data;

        var data = await rest.GetCandlesPagedAsync(symbol, interval, maxBars, ct);

        foreach (var kv in HistoryCache)
            if (now - kv.Value.FetchedUtc >= CacheTtl) HistoryCache.TryRemove(kv.Key, out _);
        if (HistoryCache.Count > 300) HistoryCache.Clear();

        HistoryCache[key] = new CachedCandles(data, now);
        return data;
    }

    public async Task<BacktestReport> RunAsync(
        string timeframePair, ScalpFilterSettings cfg, CancellationToken ct,
        bool useMakerEntry = true, int makerTimeoutBars = 1, DateTime? periodFromUtc = null, DateTime? periodToUtc = null)
    {
        if (!Timeframes.IsAllowed(timeframePair))
            throw new ArgumentException($"Связка {timeframePair} не входит в AllowedPairs.");

        var (higherTf, lowerTf) = Timeframes.Split(timeframePair);
        var htfBybit = Timeframes.ToBybit(higherTf);
        var ltfBybit = Timeframes.ToBybit(lowerTf);
        var htfDur = Timeframes.Duration(higherTf);
        var ltfDur = Timeframes.Duration(lowerTf);

        var userCfg = cfg with { UseOrderBook = false };
        var diagCfg = cfg with { UseOrderBook = false, MinRank = "C" };
        var sameRank = string.Equals(userCfg.MinRank, "C", StringComparison.OrdinalIgnoreCase);

        var main = new List<SimResult>();
        var diag = new List<SimResult>();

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
                var htfBarsNeeded = (int)(htfDur.TotalMinutes > 0 ? DaysBack * 1440 / htfDur.TotalMinutes : 0);
                var ltfMax = Math.Min(LtfFetchPages * 1000, Math.Max(1000, ltfBarsNeeded + 100));
                var htfMax = Math.Min(HtfFetchPages * 1000, Math.Max(1000, htfBarsNeeded + 350));

                var htf = await GetHistoryAsync(symbol, htfBybit, htfMax, token);
                var ltf = await GetHistoryAsync(symbol, ltfBybit, ltfMax, token);

                if (htf.Length < QuantScalpStrategy.MinHtfCandles || ltf.Length < QuantScalpStrategy.MinLtfCandles + 4)
                    return;

                var m = SimulateSymbol(symbol, htf, ltf, htfDur, ltfDur, userCfg, useMakerEntry, makerTimeoutBars, token, btcLtf);
                var d = sameRank ? m : SimulateSymbol(symbol, htf, ltf, htfDur, ltfDur, diagCfg, useMakerEntry, makerTimeoutBars, token, btcLtf);
                lock (main) { main.Add(m); diag.Add(d); }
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

        return new BacktestReport(
            cfg.RiskRewardRatio, timeframePair, n, totalR, winRate, avgR, Math.Round(maxDd, 1), pf, expectancy,
            maxLoss, openAtEnd, fromUtc, toUtc, WithOrderBook: false, rows,
            MinRank: userCfg.MinRank, SkippedByRules: skipped, RawSignals: rawTrades.Count, Breakdown: breakdown);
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
        string symbol, Candle[] htf, Candle[] ltf, TimeSpan htfDur, TimeSpan ltfDur,
        ScalpFilterSettings cfg, bool useMakerEntry, int makerTimeoutBars, CancellationToken ct, Candle[]? btc = null)
    {
        var trades = new List<TradeStat>();
        var openCount = 0;
        var h = 0;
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
            while (h < htf.Length && htf[h].Timestamp + htfDur <= ltfClose) h++;
            if (h < QuantScalpStrategy.MinHtfCandles) continue;

            var hFrom = Math.Max(0, h - QuantScalpStrategy.HtfWindow);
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
                htf.AsSpan(hFrom, h - hFrom),
                ltf.AsSpan(lFrom, i - lFrom + 1),
                null, cfg, ignoreDailyCap: true, nowUtc: ltfClose, useMakerEntry: useMakerEntry, btcLtf: btcSpan);
            if (detailed is null) continue;

            var sig = detailed.Signal;
            var buy = sig.Side == "Buy";

            decimal entry;
            int fillBar;
            var makerEntry = false;

            if (useMakerEntry)
            {
                // Консервативное исполнение лимитки PostOnly из старого бота:
                // цена должна пройти СКВОЗЬ уровень в течение makerTimeoutBars (3 свечи).
                var limit = sig.EntryPrice;
                fillBar = -1;
                entry = 0m;
                var lastChance = Math.Min(ltf.Length - 2, i + Math.Max(1, makerTimeoutBars));
                for (var k = i + 1; k <= lastChance; k++)
                {
                    ref readonly var c = ref ltf[k];
                    if (buy ? c.Low < limit : c.High > limit)
                    {
                        fillBar = k; entry = limit; makerEntry = true; break;
                    }
                }
                if (fillBar < 0)
                {
                    busyUntil = lastChance;
                    continue;
                }
            }
            else
            {
                fillBar = i + 1;
                entry = ltf[fillBar].Open;
            }

            var stop0 = sig.StopLoss;
            if (buy ? entry <= stop0 : entry >= stop0) continue;
            var riskDist = Math.Abs(entry - stop0);
            if (riskDist <= 0) continue;

            // RR берём из самого сигнала (как в live): режим ZScore ограничивает его сверху, а настройка пользователя может быть выше.
            var sigRisk = Math.Abs(sig.EntryPrice - sig.StopLoss);
            var rr = sigRisk > 0
                ? Math.Abs(sig.TakeProfit - sig.EntryPrice) / sigRisk
                : (cfg.RiskRewardRatio > 0 ? cfg.RiskRewardRatio : 1.2m);
            var tp = buy ? entry + riskDist * rr : entry - riskDist * rr;

            var lossPerUnit = TradingCosts.LossPerUnitAtSl(entry, stop0, makerEntry);
            if (lossPerUnit <= 0) continue;

            // В старом боте TP закрывается лимиткой (MakerFee), SL — по рынку (TakerFee + slippage)
            var tpNetPerUnit = TradingCosts.ProfitPerUnitAtTp(entry, tp, makerEntry, makerExit: true, includeSlippage: true);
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
                openCount++;
            }

            r += CalcFundingR(entryTime, exitTime, entry, buy, FundingRatePer8h, lossPerUnit);
            trades.Add(new TradeStat(
                symbol, sig.Side, sig.Rank, r, ltfClose, entryTime, exitTime,
                detailed.PatternFamily, detailed.HasFvg, detailed.HasSweep, ltf[i].Timestamp.Hour));
            busyUntil = exitIdx;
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
