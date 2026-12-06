using ApexFutures.Models;

namespace ApexFutures.Quant;

/// <summary>
/// Свечной анализ: паттерны Нисона и SMC-структуры (FVG, снятие ликвидности).
/// Все функции получают только ЗАКРЫТЫЕ свечи (последний элемент — сигнальная свеча),
/// look-ahead нет: решение принимается на закрытии бара, вход — на открытии следующего.
///
/// Классические правила (Steve Nison, «Japanese Candlestick Charting Techniques»; SMC — ICT-концепции):
/// • Молот (Hammer): после снижения — тело у верхнего края, нижняя тень ≥ 2 тел, верхняя мала.
///• Повешенный (Hanging Man): та же форма после роста — сигнал разворота вверх вниз (для шорта).
///• Поглощение (Engulfing): тело текущей свечи полностью перекрывает тело предыдущей противоположного цвета.
///• Перечница (Piercing Line): предыдущая медвежья; текущая открывается ниже закрытия предыдущей,
///  закрывается выше её середины (но ниже открытия) — бычье поглощение «неполной силы».
///• Тёмное облако (Dark Cloud Cover): зеркально перечнице, после роста.
///• Утренняя/вечерняя звезда: крупное тело → маленькое тело (пауза) → крупное тело против первого,
///  закрывающееся выше/ниже середины первого.Gap-требование опущено (на крипте 24/7 гэпы редки).
///• FVG (Fair Value Gap, дисбаланс): три свечи, между 1-й и 3-й остаётся «щель» — бычий FVG если
///  High первой свечи ниже Low третьей; средняя свеча пробивала щель.
///• Снятие ликвидности (Liquidity Sweep / Stop Hunt): свеча пробивает экстремум последних N свечей
///  тенью и закрывается обратно внутри диапазона — сбор стопов под уровнем и разворот.
/// </summary>
public static class CandlePatterns
{
    public enum Kind
    {
        None = 0,
        Hammer,
        HangingMan,
        BullishEngulfing,
        BearishEngulfing,
        PiercingLine,
        DarkCloudCover,
        MorningStar,
        EveningStar
    }

    public static string Label(Kind k) => k switch
    {
        Kind.Hammer => "Молот",
        Kind.HangingMan => "Повешенный",
        Kind.BullishEngulfing => "Бычье поглощение",
        Kind.BearishEngulfing => "Медвежье поглощение",
        Kind.PiercingLine => "Перечница",
        Kind.DarkCloudCover => "Тёмное облако",
        Kind.MorningStar => "Утренняя звезда",
        Kind.EveningStar => "Вечерняя звезда",
        _ => string.Empty
    };

    private static decimal Body(in Candle c) => Math.Abs(c.Close - c.Open);
    private static decimal UpperWick(in Candle c) => c.High - Math.Max(c.Open, c.Close);
    private static decimal LowerWick(in Candle c) => Math.Min(c.Open, c.Close) - c.Low;
    private static bool Bullish(in Candle c) => c.Close > c.Open;
    private static bool Bearish(in Candle c) => c.Close < c.Open;

    /// <summary>
    /// Разворотный паттерн на последней (сигнальной) закрытой свече в контексте направления сделки.
    /// bull=true ищет бычьи формы (молот, бычье поглощение, перечница, утренняя звезда),
    /// bull=false — медвежьи (повешенный, медвежье поглощение, тёмное облако, вечерняя звезда).
    /// </summary>
    public static Kind DetectReversal(ReadOnlySpan<Candle> h, bool bull)
    {
        if (h.Length < 3) return Kind.None;
        ref readonly var c = ref h[^1];
        ref readonly var p = ref h[^2];
        ref readonly var c1 = ref h[^3];
        var range = Math.Max(c.High - c.Low, 0.0000001m);

        if (bull)
        {
            // Бычье поглощение: предыдущая медвежья, текущая бычья и перекрывает её тело.
            if (Bearish(p) && Bullish(c) && c.Open <= p.Close && c.Close >= p.Open && Body(c) > Body(p) * 0.6m)
                return Kind.BullishEngulfing;

            // Утренняя звезда: крупное медвежье → маленькое тело → бычье закрытие выше середины первого.
            if (Bearish(c1) && Body(c1) >= 0.4m * range && Body(p) <= 0.35m * Body(c1)
                && Bullish(c) && c.Close > (c1.Open + c1.Close) / 2m)
                return Kind.MorningStar;

            // Перечница: предыдущая медвежья; текущая открылась ниже её закрытия, закрылась выше середины.
            if (Bearish(p) && Bullish(c) && c.Open < p.Close && c.Close > (p.Open + p.Close) / 2m && c.Close < p.Open)
                return Kind.PiercingLine;

            // Молот: после медвежьей свечи — длинная нижняя тень, маленькое тело у верхнего края.
            if (Bearish(p) && LowerWick(c) >= 2m * Body(c) && UpperWick(c) <= Body(c) && Body(c) >= 0.05m * range)
                return Kind.Hammer;
        }
        else
        {
            // Медвежье поглощение.
            if (Bullish(p) && Bearish(c) && c.Open >= p.Close && c.Close <= p.Open && Body(c) > Body(p) * 0.6m)
                return Kind.BearishEngulfing;

            // Вечерняя звезда.
            if (Bullish(c1) && Body(c1) >= 0.4m * range && Body(p) <= 0.35m * Body(c1)
                && Bearish(c) && c.Close < (c1.Open + c1.Close) / 2m)
                return Kind.EveningStar;

            // Тёмное облако: предыдущая бычья; текущая открылась выше её закрытия, закрылась ниже середины.
            if (Bullish(p) && Bearish(c) && c.Open > p.Close && c.Close < (p.Open + p.Close) / 2m && c.Close > p.Open)
                return Kind.DarkCloudCover;

            // Повешенный: после бычьей свечи — та же форма, что у молота, но сверху.
            if (Bullish(p) && LowerWick(c) >= 2m * Body(c) && UpperWick(c) <= Body(c) && Body(c) >= 0.05m * range)
                return Kind.HangingMan;
        }
        return Kind.None;
    }

    /// <summary>Бычий FVG на последних трёх закрытых свечах: High первой &lt; Low третьей (щель дисбаланса).</summary>
    public static bool BullishFvg(ReadOnlySpan<Candle> h)
        => h.Length >= 3 && h[^3].High < h[^1].Low;

    /// <summary>Медвежий FVG: Low первой &gt; High третьей.</summary>
    public static bool BearishFvg(ReadOnlySpan<Candle> h)
        => h.Length >= 3 && h[^3].Low > h[^1].High;

    /// <summary>
    /// Снятие ликвидности снизу: последняя свеча тенью пробивает минимум последних <paramref name="lookback"/> свечей
    /// (до неё) и закрывается обратно выше этого минимума — сбор стопов под свинг-лоу.
    /// </summary>
    public static bool SweepLow(ReadOnlySpan<Candle> h, int lookback = 10)
    {
        if (h.Length < lookback + 1) return false;
        ref readonly var c = ref h[^1];
        // Минимум по свечам ДО текущей (иначе текущая свеча сама задирает порог).
        var min = h[h.Length - 2].Low;
        for (var i = Math.Max(0, h.Length - 1 - lookback); i < h.Length - 2; i++)
            if (h[i].Low < min) min = h[i].Low;
        return c.Low < min && c.Close > min;
    }

    /// <summary>Снятие ликвидности сверху: тень выше максимума последних свечей, закрытие обратно ниже.</summary>
    public static bool SweepHigh(ReadOnlySpan<Candle> h, int lookback = 10)
    {
        if (h.Length < lookback + 1) return false;
        ref readonly var c = ref h[^1];
        var max = h[h.Length - 2].High;
        for (var i = Math.Max(0, h.Length - 1 - lookback); i < h.Length - 2; i++)
            if (h[i].High > max) max = h[i].High;
        return c.High > max && c.Close < max;
    }
}
