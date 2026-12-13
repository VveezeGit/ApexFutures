using ApexFutures.Models;
using ApexFutures.Strategies;

namespace ApexFutures.Quant;

/// <summary>
/// Приближённая проверка трёх дополнительных стратегий на закрытых 15-минутных свечах.
/// Живая торговля использует поток сделок, поэтому результаты с ней не совпадают.
/// </summary>
public sealed record CandleTrade(
    DateTime Time, double R, string Symbol, string Side, string Exit,
    DateTime EntryTime = default, DateTime ExitTime = default,
    decimal EntryPrice = 0m, decimal ExitPrice = 0m, decimal StopPrice = 0m, decimal TargetPrice = 0m,
    decimal GrossReturnPct = 0m, decimal CostReturnPct = 0m, decimal GrossR = 0m, decimal CostR = 0m,
    decimal MfePct = 0m, decimal MaePct = 0m, decimal VolumeRatio = 0m, decimal SignalMovePct = 0m,
    decimal RangePct = 0m, decimal TrendPct = 0m, decimal FundingRate = 0m, int HoldBars = 0,
    bool TrendAligned = false);

public sealed record CandleData(string Symbol, Candle[] Candles, IReadOnlyDictionary<DateTime, decimal> Funding);
public sealed record TunedVariant(string Label, decimal Rr, List<CandleTrade> Trades);

public static class CandleHistory
{
    private const int MaxHoldBars = 32;
    private const int RangeCandles = 4;
    private const decimal FundingMovePct = 0.2m;
    private const int TrendBars = 96; // сутки на 15-минутных свечах
    private const int ClusterLimit = 3; // столько монет одновременно — это движение всего рынка

    public static readonly (string Kind, string Name, string Rule)[] Kinds =
    [
        (StrategyProfiles.Impulse, "Impulse Reversal", "рывок за 15 минут на объёме и свеча против него"),
        (StrategyProfiles.Funding, "Post-Funding Reaction", "движение от 0,2% в сторону высокой ставки фандинга"),
        (StrategyProfiles.Range, "Range Expansion", "выход из узкого часового коридора на объёме")
    ];

    public static List<CandleTrade> Run(string kind, IReadOnlyDictionary<string, decimal> p, Candle[] candles,
        IReadOnlyDictionary<DateTime, decimal> funding, string symbol, int trend = 0, bool followImpulse = false)
    {
        var results = new List<CandleTrade>();
        // Последняя свеча ещё формируется.
        Simulate(kind, p, candles, 22, candles.Length - 1, funding, symbol, trend, followImpulse, results);
        return results;
    }

    private const int LimitBars = 4; // сколько свечей ждём исполнения лимитного ордера

    /// <summary>
    /// Новые правила с входом лимитным ордером. Вариант выбирается только по сделкам до split,
    /// а результат после него показывается как есть, даже если он отрицательный.
    /// </summary>
    public static TunedVariant? Tune(string kind, IReadOnlyDictionary<string, decimal> baseParams,
        IReadOnlyList<CandleData> data, DateTime from, DateTime split, CancellationToken ct)
    {
        var (key, title, values, rule) = kind switch
        {
            StrategyProfiles.Impulse => ("impulsePct", "импульс %", new[] { 1.0m, 1.5m, 2.5m }, "вход по импульсу на откате"),
            StrategyProfiles.Range => ("maxRangePct", "ширина %", new[] { 0.65m, 1.2m, 2.0m }, "пробой и возврат к границе"),
            _ => ("fundingThreshold", "ставка", new[] { 0.00015m, 0.0003m, 0.0005m }, "против перегретой стороны")
        };
        var minTrades = kind == StrategyProfiles.Funding ? 15 : 30;
        TunedVariant? best = null;
        var bestScore = double.NegativeInfinity;
        foreach (var threshold in values)
        foreach (var stop in new[] { 1.0m, 1.5m })
        foreach (var ratio in new[] { 1.5m, 2.0m })
        foreach (var trend in new[] { 0, 1 })
        {
            ct.ThrowIfCancellationRequested();
            var p = new Dictionary<string, decimal>(baseParams)
            {
                [key] = threshold,
                ["stopLossPct"] = stop,
                ["takeProfitPct"] = stop * ratio
            };
            // Не больше трёх монет на один сигнал, отбор не зависит от результата.
            var trades = data.SelectMany(d => RunLimit(kind, p, d, trend))
                .GroupBy(x => x.Time)
                .SelectMany(g => g.OrderBy(x => x.Symbol, StringComparer.Ordinal).Take(ClusterLimit))
                .OrderBy(x => x.Time).ToList();
            var train = trades.Where(x => x.Time >= from && x.Time < split).ToList();
            if (train.Count < minTrades) continue;
            var score = train.Average(x => x.R);
            if (score <= bestScore) continue;
            bestScore = score;
            var test = trades.Where(x => x.Time >= split).ToList();
            var passed = score > 0 && test.Count >= 15 && test.Average(x => x.R) > 0;
            var filter = trend == 0 ? "без фильтра тренда" : "по тренду";
            best = new TunedVariant(
                $"{rule}, лимитный вход, {title} {threshold:0.#####}, стоп {stop:0.#}%, тейк {stop * ratio:0.##}%, {filter} — {(passed ? "ПРОХОДИТ" : "не проходит")}",
                ratio, trades);
        }
        return best;
    }

    private static (string Side, decimal Limit)? LimitSignal(string kind, IReadOnlyDictionary<string, decimal> p,
        Candle[] c, int i, IReadOnlyDictionary<DateTime, decimal> funding)
    {
        var bar = c[i];
        if (bar.Open <= 0) return null;
        if (kind == StrategyProfiles.Impulse)
        {
            var move = (bar.Close / bar.Open - 1m) * 100m;
            var average = Average(c, i - 20, 20);
            if (Math.Abs(move) < p["impulsePct"] || average <= 0 || bar.Volume < average * p["volumeMultiplier"]) return null;
            return (move > 0 ? "Buy" : "Sell", (bar.Open + bar.Close) / 2m);
        }
        if (kind == StrategyProfiles.Range)
        {
            var side = Range(p, c, i);
            if (side is null) return null;
            var previous = c.Skip(i - RangeCandles).Take(RangeCandles);
            return (side, side == "Buy" ? previous.Max(x => x.High) : previous.Min(x => x.Low));
        }
        if (!funding.TryGetValue(bar.Timestamp, out var rate) || Math.Abs(rate) < p["fundingThreshold"]) return null;
        return (rate > 0 ? "Sell" : "Buy", bar.Close);
    }

    private static List<CandleTrade> RunLimit(string kind, IReadOnlyDictionary<string, decimal> p, CandleData data, int trend)
    {
        var results = new List<CandleTrade>();
        var c = data.Candles;
        var closed = c.Length - 1; // последняя свеча ещё формируется
        var stop = p["stopLossPct"] / 100m;
        var target = p["takeProfitPct"] / 100m;
        for (var i = TrendBars; i < closed - 1; i++)
        {
            if (LimitSignal(kind, p, c, i, data.Funding) is not { } signal) continue;
            var dir = signal.Side == "Buy" ? 1m : -1m;
            if (trend != 0)
            {
                var sum = 0m;
                for (var k = i - TrendBars; k < i; k++) sum += c[k].Close;
                if ((signal.Side == "Buy") != (c[i].Close > sum / TrendBars)) continue;
            }
            var entry = signal.Limit;
            var fill = -1;
            // Считаем ордер исполненным, только если цена прошла дальше лимита.
            for (var k = i + 1; k <= Math.Min(closed - 1, i + LimitBars) && fill < 0; k++)
                if (dir > 0 ? c[k].Low < entry : c[k].High > entry) fill = k;
            if (fill < 0 || entry <= 0) continue;
            var sl = entry * (1m - dir * stop);
            var tp = entry * (1m + dir * target);
            var last = Math.Min(closed - 1, fill + MaxHoldBars);
            var exit = c[last].Close;
            var reason = "по времени";
            var j = fill;
            for (; j <= last; j++)
            {
                if (dir > 0 ? c[j].Low <= sl : c[j].High >= sl) { exit = sl; reason = "стоп"; break; }
                // На свече входа цель не засчитываем: порядок цен внутри неё неизвестен.
                if (j > fill && (dir > 0 ? c[j].High > tp : c[j].Low < tp)) { exit = tp; reason = "тейк"; break; }
            }
            var cost = TradingCosts.MakerFee + (reason == "тейк"
                ? TradingCosts.MakerFee
                : TradingCosts.TakerFee + TradingCosts.TakerSlippagePct);
            results.Add(new CandleTrade(c[i].Timestamp, (double)((dir * (exit - entry) / entry - cost) / stop),
                data.Symbol, signal.Side, reason));
            i = Math.Min(j, last); // одна позиция по монете за раз
        }
        return results;
    }

    private static string? Evaluate(string kind, IReadOnlyDictionary<string, decimal> p, Candle[] c, int i,
        IReadOnlyDictionary<DateTime, decimal> funding, bool followImpulse)
    {
        if (c[i].Open <= 0) return null;
        return kind switch
        {
            StrategyProfiles.Impulse => Impulse(p, c, i, followImpulse),
            StrategyProfiles.Range => Range(p, c, i),
            StrategyProfiles.Funding => Funding(p, c[i], funding),
            _ => null
        };
    }

    // Сравниваем два режима: подтверждение продолжения импульса и свечу разворота.
    private static string? Impulse(IReadOnlyDictionary<string, decimal> p, Candle[] c, int i, bool followImpulse)
    {
        var spike = c[i - 1];
        if (spike.Open <= 0) return null;
        var move = (spike.Close / spike.Open - 1m) * 100m;
        if (Math.Abs(move) < p["impulsePct"]) return null;
        var average = Average(c, i - 21, 20);
        if (average <= 0 || spike.Volume < average * p["volumeMultiplier"]) return null;
        if (move > 0) return (c[i].Close > c[i].Open) == followImpulse ? "Buy" : null;
        return (c[i].Close < c[i].Open) == followImpulse ? "Sell" : null;
    }

    // Узкий коридор, затем закрытие за его границей на объёме.
    private static string? Range(IReadOnlyDictionary<string, decimal> p, Candle[] c, int i)
    {
        const int n = RangeCandles;
        if (i < n) return null;
        decimal high = 0m, low = decimal.MaxValue;
        for (var k = i - n; k < i; k++)
        {
            high = Math.Max(high, c[k].High);
            low = Math.Min(low, c[k].Low);
        }
        if (low <= 0 || (high / low - 1m) * 100m > p["maxRangePct"]) return null;
        var average = Average(c, i - n, n);
        if (average <= 0 || c[i].Volume < average * p["volumeMultiplier"]) return null;
        var buffer = p["breakoutBufferPct"] / 100m;
        if (c[i].Close > high * (1m + buffer)) return "Buy";
        return c[i].Close < low * (1m - buffer) ? "Sell" : null;
    }

    // Свеча, открывшаяся в момент расчёта фандинга, пошла в сторону знака ставки.
    private static string? Funding(IReadOnlyDictionary<string, decimal> p, Candle bar,
        IReadOnlyDictionary<DateTime, decimal> funding)
    {
        if (!funding.TryGetValue(bar.Timestamp, out var rate) || Math.Abs(rate) < p["fundingThreshold"]) return null;
        var change = (bar.Close / bar.Open - 1m) * 100m;
        if (rate > 0 && change >= FundingMovePct) return "Buy";
        return rate < 0 && change <= -FundingMovePct ? "Sell" : null;
    }

    private static decimal Average(Candle[] c, int from, int count)
    {
        decimal sum = 0m;
        for (var k = from; k < from + count; k++) sum += c[k].Volume;
        return sum / count;
    }

    private static void Simulate(string kind, IReadOnlyDictionary<string, decimal> p, Candle[] c, int from, int closed,
        IReadOnlyDictionary<DateTime, decimal> funding, string symbol, int trend, bool followImpulse, List<CandleTrade> results)
    {
        var cost = 2m * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct);
        var stop = p["stopLossPct"] / 100m;
        var target = p["takeProfitPct"] / 100m;
        for (var i = from; i < closed - 1; i++)
        {
            var side = Evaluate(kind, p, c, i, funding, followImpulse);
            if (side is null) continue;
            if (trend != 0)
            {
                if (i < TrendBars) continue;
                var sum = 0m;
                for (var k = i - TrendBars; k < i; k++) sum += c[k].Close;
                var withTrend = (side == "Buy") == (c[i].Close > sum / TrendBars);
                if (withTrend != (trend > 0)) continue;
            }
            var dir = side == "Buy" ? 1m : -1m;
            var entry = c[i + 1].Open;
            if (entry <= 0) continue;
            var sl = entry * (1m - dir * stop);
            var tp = entry * (1m + dir * target);
            var last = Math.Min(closed - 1, i + MaxHoldBars);
            var exit = c[last].Close;
            var reason = "по времени";
            var j = i + 1;
            for (; j <= last; j++)
            {
                // Если свеча задела и стоп, и цель, считаем стоп.
                if (dir > 0 ? c[j].Low <= sl : c[j].High >= sl) { exit = sl; reason = "стоп"; break; }
                if (dir > 0 ? c[j].High >= tp : c[j].Low <= tp) { exit = tp; reason = "тейк"; break; }
            }
            var grossReturn = dir * (exit - entry) / entry;
            var costReturn = cost;
            var grossR = grossReturn / stop;
            var costR = costReturn / stop;
            var signalMove = c[i].Open > 0 ? (c[i].Close / c[i].Open - 1m) * 100m : 0m;
            var avgVolume = kind == StrategyProfiles.Range ? Average(c, Math.Max(0, i - RangeCandles), Math.Min(RangeCandles, i))
                : Average(c, Math.Max(0, i - 21), Math.Min(20, i));
            var volumeRatio = avgVolume > 0 ? c[i].Volume / avgVolume : 0m;
            decimal rangePct = 0m;
            if (i >= RangeCandles)
            {
                var rangeHigh = c.Skip(i - RangeCandles).Take(RangeCandles).Max(x => x.High);
                var rangeLow = c.Skip(i - RangeCandles).Take(RangeCandles).Min(x => x.Low);
                if (rangeLow > 0) rangePct = (rangeHigh / rangeLow - 1m) * 100m;
            }
            var trendMean = i >= TrendBars ? c.Skip(i - TrendBars).Take(TrendBars).Average(x => x.Close) : c[i].Close;
            var trendPct = trendMean > 0 ? (c[i].Close / trendMean - 1m) * 100m : 0m;
            var mfe = 0m; var mae = 0m;
            for (var k = i + 1; k <= j; k++)
            {
                var favorable = dir > 0 ? (c[k].High - entry) / entry : (entry - c[k].Low) / entry;
                var adverse = dir > 0 ? (entry - c[k].Low) / entry : (c[k].High - entry) / entry;
                mfe = Math.Max(mfe, favorable);
                mae = Math.Max(mae, adverse);
            }
            var fundingRate = funding.TryGetValue(c[i].Timestamp, out var fr) ? fr : 0m;
            results.Add(new CandleTrade(
                c[i].Timestamp, (double)((grossReturn - costReturn) / stop), symbol, side, reason,
                c[i + 1].Timestamp, c[j].Timestamp, entry, exit, sl, tp,
                grossReturn * 100m, costReturn * 100m, grossR, costR,
                mfe * 100m, mae * 100m, volumeRatio, signalMove, rangePct, trendPct, fundingRate,
                j - i, (side == "Buy") == (trendPct >= 0m)));
            i = Math.Min(j, last); // одна позиция по монете за раз
        }
    }
}
