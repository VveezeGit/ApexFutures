using ApexFutures.Models;
using ApexFutures.Strategies;

namespace ApexFutures.Quant;

/// <summary>
/// Приближённая проверка трёх дополнительных стратегий на закрытых 15-минутных свечах.
/// Живая торговля использует поток сделок, поэтому результаты с ней не совпадают.
/// </summary>
public sealed record CandleTrade(DateTime Time, double R, string Symbol, string Side, string Exit);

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
        IReadOnlyDictionary<DateTime, decimal> funding, string symbol, int trend = 0)
    {
        var results = new List<CandleTrade>();
        // Последняя свеча ещё формируется.
        Simulate(kind, p, candles, 22, candles.Length - 1, funding, symbol, trend, results);
        return results;
    }

    /// <summary>
    /// Перебирает стоп, тейк, порог входа, фильтр тренда и фильтр массовых сигналов. Лучший вариант выбирается только по сделкам до split,
    /// чтобы период после него оставался честной проверкой.
    /// </summary>
    public static TunedVariant? Tune(string kind, IReadOnlyDictionary<string, decimal> baseParams,
        IReadOnlyList<CandleData> data, DateTime split, CancellationToken ct)
    {
        var (key, title, values) = kind switch
        {
            StrategyProfiles.Impulse => ("impulsePct", "импульс %", new[] { 1.0m, 1.5m, 2.5m }),
            StrategyProfiles.Range => ("maxRangePct", "ширина %", new[] { 0.65m, 1.2m, 2.0m }),
            _ => ("fundingThreshold", "ставка", new[] { 0.0001m, 0.0005m, 0.001m })
        };
        var minTrades = kind == StrategyProfiles.Funding ? 15 : 30;
        TunedVariant? best = null;
        var bestScore = double.MinValue;
        foreach (var threshold in values)
        foreach (var stop in new[] { 0.6m, 1.0m, 1.5m })
        foreach (var ratio in new[] { 1.0m, 1.5m, 2.0m })
        foreach (var trend in new[] { 0, 1, -1 })
        {
            ct.ThrowIfCancellationRequested();
            var p = new Dictionary<string, decimal>(baseParams)
            {
                [key] = threshold,
                ["stopLossPct"] = stop,
                ["takeProfitPct"] = stop * ratio
            };
            var trades = data.SelectMany(d => Run(kind, p, d.Candles, d.Funding, d.Symbol, trend)).ToList();
            var filter = trend == 0 ? "без фильтра тренда" : trend > 0 ? "по тренду" : "против тренда";
            var calm = trades.GroupBy(x => x.Time).Where(g => g.Count() < ClusterLimit).SelectMany(g => g).ToList();
            foreach (var (set, extra) in new[] { (trades, ""), (calm, ", без массовых сигналов") })
            {
                var train = set.Where(x => x.Time < split).ToList();
                if (train.Count < minTrades) continue;
                var score = train.Average(x => x.R);
                if (score <= bestScore) continue;
                bestScore = score;
                best = new TunedVariant($"{title} {threshold:0.####}, стоп {stop:0.#}%, тейк {stop * ratio:0.##}%, {filter}{extra}", ratio, set);
            }
        }
        return best;
    }

    private static string? Evaluate(string kind, IReadOnlyDictionary<string, decimal> p, Candle[] c, int i,
        IReadOnlyDictionary<DateTime, decimal> funding)
    {
        if (c[i].Open <= 0) return null;
        return kind switch
        {
            StrategyProfiles.Impulse => Impulse(p, c, i),
            StrategyProfiles.Range => Range(p, c, i),
            StrategyProfiles.Funding => Funding(p, c[i], funding),
            _ => null
        };
    }

    // Резкая свеча на объёме, следующая закрылась против неё — вход против рывка.
    private static string? Impulse(IReadOnlyDictionary<string, decimal> p, Candle[] c, int i)
    {
        var spike = c[i - 1];
        if (spike.Open <= 0) return null;
        var move = (spike.Close / spike.Open - 1m) * 100m;
        if (Math.Abs(move) < p["impulsePct"]) return null;
        var average = Average(c, i - 21, 20);
        if (average <= 0 || spike.Volume < average * p["volumeMultiplier"]) return null;
        if (move > 0) return c[i].Close < c[i].Open ? "Sell" : null;
        return c[i].Close > c[i].Open ? "Buy" : null;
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
        IReadOnlyDictionary<DateTime, decimal> funding, string symbol, int trend, List<CandleTrade> results)
    {
        var cost = 2m * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct);
        var stop = p["stopLossPct"] / 100m;
        var target = p["takeProfitPct"] / 100m;
        for (var i = from; i < closed - 1; i++)
        {
            var side = Evaluate(kind, p, c, i, funding);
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
            results.Add(new CandleTrade(c[i].Timestamp, (double)((dir * (exit - entry) / entry - cost) / stop), symbol, side, reason));
            i = Math.Min(j, last); // одна позиция по монете за раз
        }
    }
}
