using System.Globalization;

namespace ApexFutures.Exchange;

public sealed record BybitOptions(
    string? ApiKey,
    string? ApiSecret,
    bool Testnet,
    string[] Symbols,
    bool TradingEnabled,
    string TimeframePair = "1h + 15m",
    decimal RiskUsdt = 10m,
    decimal RiskRewardRatio = 2.5m,
    int MinConfidence = 55,
    int MaxTradesPerDay = 10,
    bool UseCorrelationGuard = true,
    int RecvWindowMs = 5000,
    bool Demo = false)
{
    public bool HasCredentials => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(ApiSecret);

    public string RestBaseUrl => "https://" + (Demo ? "api-demo" : Testnet ? "api-testnet" : "api") + ".bybit" + ".com";

    public string PublicWsUrl => "wss://" + (Testnet ? "stream-testnet" : "stream") + ".bybit" + ".com/v5/public/linear";

    public static BybitOptions FromConfiguration(IConfiguration config)
    {
        bool Flag(string name, bool defaultValue = false)
        {
            var raw = config[name];
            return string.IsNullOrWhiteSpace(raw)
                ? defaultValue
                : string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase) || raw == "1";
        }

        decimal DecimalVal(string name, decimal defaultValue) =>
            decimal.TryParse(config[name], NumberStyles.Any, CultureInfo.InvariantCulture, out var val) && val > 0
                ? val
                : defaultValue;

        int IntVal(string name, int defaultValue) =>
            int.TryParse(config[name], NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) && val > 0
                ? val
                : defaultValue;

        var symbols = (config["SYMBOLS"] ?? "BTCUSDT,ETHUSDT,SOLUSDT,XRPUSDT,DOGEUSDT,BNBUSDT,ARBUSDT,DOTUSDT,AVAXUSDT,RUNEUSDT,LINKUSDT,ADAUSDT")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => s.ToUpperInvariant())
            .Distinct()
            .ToArray();

        return new BybitOptions(
            ApiKey: config["BYBIT_API_KEY"],
            ApiSecret: config["BYBIT_API_SECRET"],
            Testnet: Flag("BYBIT_TESTNET", defaultValue: true),
            Symbols: symbols.Length > 0 ? symbols : ["BTCUSDT"],
            TradingEnabled: Flag("TRADING_ENABLED", defaultValue: false),
            TimeframePair: config["TIMEFRAME_PAIR"] ?? "1h + 15m",
            RiskUsdt: DecimalVal("RISK_USDT", 10m),
            RiskRewardRatio: DecimalVal("RISK_REWARD_RATIO", 2.5m),
            MinConfidence: IntVal("MIN_CONFIDENCE", 55),
            MaxTradesPerDay: IntVal("MAX_TRADES_PER_DAY", 10),
            UseCorrelationGuard: Flag("USE_CORRELATION_GUARD", defaultValue: true),
            RecvWindowMs: IntVal("BYBIT_RECV_WINDOW", 5000));
    }

    public override string ToString() =>
        $"BybitOptions {{ Testnet = {Testnet}, TradingEnabled = {TradingEnabled}, Pair = {TimeframePair}, MaxTrades/Day = {MaxTradesPerDay}, Symbols = [{string.Join(", ", Symbols)}] }}";
}


