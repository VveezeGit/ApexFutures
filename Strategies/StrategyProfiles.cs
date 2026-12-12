namespace ApexFutures.Strategies;

public sealed record ParamSpec(string Key, string Label, decimal Min, decimal Max,
    decimal Conservative, decimal Balanced, decimal Aggressive, bool Integer = false);

public sealed class UserStrategy
{
    public bool Enabled { get; set; }
    public string Preset { get; set; } = StrategyProfiles.Balanced;
    public int Priority { get; set; } = 2;
    public Dictionary<string, decimal> Params { get; set; } = new();
}

public sealed class UserStrategySet
{
    public int Version { get; set; } = 1;
    public long Revision { get; set; }
    public bool StopNewEntries { get; set; }
    /// <summary>Открывать по сигналам новых стратегий учебные (PAPER) сделки.</summary>
    public bool PaperTrade { get; set; } = true;
    /// <summary>0 — без дополнительного лимита.</summary>
    public int MaxOpenPositions { get; set; }
    public Dictionary<string, UserStrategy> Strategies { get; set; } = new();
}

/// <summary>Каталог стратегий, пресеты и допустимые диапазоны параметров.</summary>
public static class StrategyProfiles
{
    public const string Btc = "btcDeviation";
    public const string Impulse = "impulseReversal";
    public const string Funding = "postFundingReaction";
    public const string Range = "rangeExpansion";
    public const string Conservative = "conservative";
    public const string Balanced = "balanced";
    public const string Aggressive = "aggressive";
    public const string Custom = "custom";

    public static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>
    {
        [Btc] = "Отклонение относительно BTC",
        [Impulse] = "Импульсный разворот",
        [Funding] = "Постфандинговая реакция",
        [Range] = "Пробой сжатого диапазона"
    };

    // Параметры основной BTC-стратегии настраиваются существующими профилями сканера.
    public static readonly IReadOnlyDictionary<string, ParamSpec[]> Specs = new Dictionary<string, ParamSpec[]>
    {
        [Btc] = [],
        [Impulse] =
        [
            new("impulsePct", "Импульс, %", 1.0m, 3.0m, 2.0m, 1.5m, 1.1m),
            new("volumeMultiplier", "Всплеск объёма, x", 1m, 20m, 7m, 5m, 3.5m),
            new("max24hMovePct", "Макс. ход за 24ч, %", 1m, 30m, 10m, 15m, 20m),
            new("takeProfitPct", "Тейк-профит, %", 0.2m, 2m, 0.5m, 0.6m, 0.8m),
            new("stopLossPct", "Стоп-лосс, %", 0.1m, 1.5m, 0.3m, 0.4m, 0.5m)
        ],
        [Funding] =
        [
            new("fundingThreshold", "Порог фандинга (доля)", 0.0005m, 0.02m, 0.005m, 0.003m, 0.0015m),
            new("minTurnover24h", "Мин. оборот 24ч, USDT", 100_000m, 1_000_000_000m, 15_000_000m, 5_000_000m, 2_000_000m),
            new("maxCandidates", "Кандидатов", 1m, 2m, 1m, 2m, 2m, true),
            new("takeProfitPct", "Тейк-профит, %", 0.2m, 3m, 0.7m, 0.8m, 1.1m),
            new("stopLossPct", "Стоп-лосс, %", 0.1m, 1.5m, 0.35m, 0.45m, 0.6m)
        ],
        [Range] =
        [
            new("compressionWindowSeconds", "Окно сжатия, сек", 60m, 900m, 300m, 180m, 120m, true),
            new("maxRangePct", "Макс. ширина диапазона, %", 0.1m, 3m, 0.45m, 0.65m, 0.9m),
            new("volumeWindowSeconds", "Окно объёма, сек", 1m, 30m, 5m, 5m, 5m, true),
            new("volumeMultiplier", "Всплеск объёма, x", 1m, 20m, 4m, 3m, 2.2m),
            new("breakoutBufferPct", "Буфер пробоя, %", 0.01m, 1m, 0.15m, 0.10m, 0.06m),
            new("takeProfitPct", "Тейк-профит, %", 0.2m, 3m, 0.8m, 0.9m, 1.2m),
            new("stopLossPct", "Стоп-лосс, %", 0.1m, 1.5m, 0.35m, 0.45m, 0.6m),
            new("max24hMovePct", "Макс. ход за 24ч, %", 1m, 30m, 9m, 12m, 18m),
            new("cooldownMinutes", "Пауза по монете, мин", 1m, 120m, 20m, 10m, 5m, true)
        ]
    };

    public static Dictionary<string, decimal> PresetParams(string key, string preset) =>
        Specs[key].ToDictionary(s => s.Key, s => preset switch
        {
            Conservative => s.Conservative,
            Aggressive => s.Aggressive,
            _ => s.Balanced
        });

    /// <summary>Достраивает отсутствующие стратегии/параметры и отбрасывает неизвестные (миграция старых настроек).</summary>
    public static UserStrategySet Normalize(UserStrategySet? set)
    {
        set ??= new UserStrategySet();
        var result = new UserStrategySet
        {
            Revision = set.Revision,
            StopNewEntries = set.StopNewEntries,
            PaperTrade = set.PaperTrade,
            MaxOpenPositions = Math.Clamp(set.MaxOpenPositions, 0, 20)
        };
        foreach (var (key, specs) in Specs)
        {
            set.Strategies.TryGetValue(key, out var old);
            var preset = old?.Preset is Conservative or Aggressive or Custom ? old.Preset : Balanced;
            var values = PresetParams(key, preset);
            if (preset == Custom && old is not null)
                foreach (var s in specs)
                    if (old.Params.TryGetValue(s.Key, out var v)) values[s.Key] = Math.Clamp(v, s.Min, s.Max);
            result.Strategies[key] = new UserStrategy
            {
                // Основной сканер по умолчанию включён, дополнительные — выключены.
                Enabled = old?.Enabled ?? key == Btc,
                Preset = preset,
                Priority = Math.Clamp(old?.Priority ?? 2, 1, 3),
                Params = values
            };
        }
        return result;
    }

    public static string? Validate(string key, IReadOnlyDictionary<string, decimal> values)
    {
        foreach (var (name, value) in values)
        {
            var spec = Specs[key].FirstOrDefault(s => s.Key == name);
            if (spec is null) return $"Неизвестный параметр: {name}";
            if (value < spec.Min || value > spec.Max) return $"{spec.Label}: допустимо от {spec.Min} до {spec.Max}";
            if (spec.Integer && value != decimal.Truncate(value)) return $"{spec.Label}: нужно целое число";
        }
        return null;
    }
}
