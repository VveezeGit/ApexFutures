using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApexFutures.Models;

namespace ApexFutures.Exchange;

public sealed record InstrumentSpec(decimal TickSize, decimal QtyStep, decimal MinOrderQty)
{
    public decimal RoundPrice(decimal price) =>
        TickSize <= 0 ? price : Math.Round(price / TickSize, 0, MidpointRounding.AwayFromZero) * TickSize;

    public decimal FloorQty(decimal qty)
    {
        if (QtyStep <= 0) return qty;
        var stepped = Math.Floor(qty / QtyStep) * QtyStep;
        return stepped < MinOrderQty ? 0m : stepped;
    }
}

public sealed class BybitApiException : Exception
{
    public int Code { get; }
    public BybitApiException() { }
    public BybitApiException(string message) : base(message) { }
    public BybitApiException(string message, Exception innerException) : base(message, innerException) { }
    public BybitApiException(int code, string message) : base($"Bybit retCode={code}: {message}") => Code = code;
}

public sealed class BybitRestClient(BybitOptions options) : IDisposable
{
    private const string Category = "linear";

    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(10)
    })
    {
        BaseAddress = new Uri(options.RestBaseUrl),
        Timeout = TimeSpan.FromSeconds(15)
    };

    private readonly string _recvWindow = options.RecvWindowMs.ToString(CultureInfo.InvariantCulture);
    private readonly ConcurrentDictionary<string, InstrumentSpec> _specs = new(StringComparer.OrdinalIgnoreCase);
    private volatile bool _isHedgeMode;

    /// <summary>Свободная маржа USDT (totalAvailableBalance унифицированного аккаунта).</summary>
    public async Task<decimal> GetAvailableBalanceAsync(CancellationToken ct = default)
    {
        var res = await GetWalletBalanceAsync(ct);
        var acc = res["list"]?[0];
        if (acc is null) return 0m;
        var avail = ParseDec(acc["totalAvailableBalance"]);
        if (avail > 0) return avail;
        var coins = acc["coin"]?.AsArray();
        if (coins is not null)
            foreach (var coin in coins)
                if (string.Equals(coin?["coin"]?.GetValue<string>(), "USDT", StringComparison.OrdinalIgnoreCase))
                    return ParseDec(coin?["availableToWithdraw"]) is var a && a > 0 ? a : ParseDec(coin?["walletBalance"]);
        return 0m;
    }

    /// <summary>Текущее плечо по символу (из списка позиций; строка есть и без открытой позиции).</summary>
    public async Task<decimal> GetSymbolLeverageAsync(string symbol, CancellationToken ct = default)
    {
        var res = await GetOpenPositionsAsync(symbol, ct);
        var lev = ParseDec(res["list"]?[0]?["leverage"]);
        return lev > 0 ? lev : 1m;
    }

    /// <summary>
    /// Реальный результат закрытия по данным биржи (с комиссиями). Берутся только записи, закрытые после открытия
    /// позиции и совпадающие по объёму; иначе возвращается null и вызывающий код считает PnL сам.
    /// </summary>
    public async Task<(decimal AvgExitPrice, decimal ClosedPnl)?> GetRealizedCloseAsync(
        string symbol, DateTime openedUtc, decimal qty, CancellationToken ct = default)
    {
        var res = await SendAsync(HttpMethod.Get, "/v5/position/closed-pnl",
            $"category={Category}&symbol={symbol}&limit=5", null, signed: true, ct);
        var list = res["list"]?.AsArray();
        if (list is null) return null;
        var openedMs = new DateTimeOffset(DateTime.SpecifyKind(openedUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        foreach (var item in list)
        {
            if (item is null) continue;
            if (!long.TryParse(item["updatedTime"]?.ToString(), out var upd) || upd < openedMs) continue;
            var closedSize = ParseDec(item["closedSize"]);
            if (closedSize <= 0) closedSize = ParseDec(item["qty"]);
            if (qty > 0 && closedSize > 0 && Math.Abs(closedSize - qty) / qty > 0.02m) continue;
            var avgExit = ParseDec(item["avgExitPrice"]);
            if (avgExit <= 0) continue;
            return (avgExit, ParseDec(item["closedPnl"]));
        }
        return null;
    }

    public Task<JsonNode> GetApiKeyInfoAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, "/v5/user/query-api", "", null, signed: true, ct);

    /// <summary>Bybit server clock in UTC; used to align funding settlement windows.</summary>
    public async Task<DateTime> GetServerTimeUtcAsync(CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/time", "", null, signed: false, ct);
        if (long.TryParse(result["timeNano"]?.ToString(), out var nanos))
            return DateTimeOffset.FromUnixTimeMilliseconds(nanos / 1_000_000).UtcDateTime;
        if (long.TryParse(result["timeSecond"]?.ToString(), out var seconds))
            return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        throw new InvalidOperationException("Bybit /v5/market/time returned no valid timestamp");
    }

    public Task<JsonNode> GetWalletBalanceAsync(CancellationToken ct = default) =>
        SendAsync(HttpMethod.Get, "/v5/account/wallet-balance", "accountType=UNIFIED", null, signed: true, ct);

    public Task<JsonNode> GetOpenPositionsAsync(string? symbol = null, CancellationToken ct = default)
    {
        var query = string.IsNullOrWhiteSpace(symbol)
            ? $"category={Category}&settleCoin=USDT"
            : $"category={Category}&symbol={symbol}";
        return SendAsync(HttpMethod.Get, "/v5/position/list", query, null, signed: true, ct);
    }

    /// <summary>
    /// Reads the complete USDT-linear position snapshot. Bybit may paginate position/list;
    /// callers doing reconciliation must not treat a partial page as an authoritative snapshot.
    /// </summary>
    /// <summary>
    /// Returns every active USDT-linear order. A failed/incomplete page must never be
    /// interpreted as an empty order book by recovery code.
    /// </summary>
    public async Task<JsonArray> GetAllOpenOrdersAsync(CancellationToken ct = default)
    {
        var all = new JsonArray();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 20; page++)
        {
            var query = "category=linear&settleCoin=USDT&limit=50";
            if (!string.IsNullOrWhiteSpace(cursor))
                query += "&cursor=" + Uri.EscapeDataString(cursor);
            var result = await SendAsync(HttpMethod.Get, "/v5/order/realtime", query, null, signed: true, ct);
            if (result["list"] is not JsonArray list)
                throw new InvalidOperationException("Bybit order/realtime returned no list; active-order snapshot is incomplete.");

            foreach (var item in list)
                if (item is not null) all.Add(item.DeepClone());

            var next = result["nextPageCursor"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(next)) return all;
            if (!seenCursors.Add(next))
                throw new InvalidOperationException("Bybit order/realtime repeated a pagination cursor; refusing incomplete order snapshot.");
            cursor = next;
        }
        throw new InvalidOperationException("Bybit order/realtime exceeded the 20-page safety limit; refusing incomplete order snapshot.");
    }

    /// <summary>
    /// Returns recent USDT-linear order history. Bybit's history endpoint is limited to 7-day
    /// windows; cancelled/rejected/deactivated records are queried separately for the latest
    /// 24 hours because current API rules exclude them from the unfiltered result set.
    /// </summary>
    public async Task<JsonArray> GetRecentOrderHistoryAsync(CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;
        var end = now.ToUnixTimeMilliseconds();
        var start = now.AddDays(-7).ToUnixTimeMilliseconds();
        var terminalStart = now.AddHours(-24).ToUnixTimeMilliseconds();
        var all = new Dictionary<string, JsonNode>(StringComparer.Ordinal);

        async Task ReadWindowAsync(long from, long to, string? statuses)
        {
            string? cursor = null;
            var seenCursors = new HashSet<string>(StringComparer.Ordinal);
            for (var page = 0; page < 20; page++)
            {
                var query = $"category={Category}&settleCoin=USDT&startTime={from}&endTime={to}&limit=50";
                if (!string.IsNullOrWhiteSpace(statuses))
                    query += "&orderStatus=" + Uri.EscapeDataString(statuses);
                if (!string.IsNullOrWhiteSpace(cursor))
                    query += "&cursor=" + Uri.EscapeDataString(cursor);

                var result = await SendAsync(HttpMethod.Get, "/v5/order/history", query, null, signed: true, ct);
                if (result["list"] is not JsonArray list)
                    throw new InvalidOperationException("Bybit order/history returned no list; order-history snapshot is incomplete.");

                foreach (var item in list)
                {
                    if (item is null) continue;
                    var id = item["orderId"]?.ToString();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    all[id] = item.DeepClone();
                }

                var next = result["nextPageCursor"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(next)) return;
                if (!seenCursors.Add(next))
                    throw new InvalidOperationException("Bybit order/history repeated a pagination cursor; refusing incomplete order snapshot.");
                cursor = next;
            }
            throw new InvalidOperationException("Bybit order/history exceeded the 20-page safety limit; refusing incomplete order snapshot.");
        }

        // The unfiltered endpoint returns filled/triggered and other non-excluded statuses.
        await ReadWindowAsync(start, end, null);
        // Since 2026-12-03, terminal no-fill statuses are omitted unless explicitly requested;
        // Bybit exposes these statuses only for the last 24 hours when filtered.
        await ReadWindowAsync(terminalStart, end, "Cancelled,Rejected,Deactivated");

        var output = new JsonArray();
        foreach (var item in all.Values) output.Add(item.DeepClone());
        return output;
    }

    /// <summary>Returns recent USDT-linear executions, traversing every page in the 7-day API window.</summary>
    public async Task<JsonArray> GetRecentExecutionsAsync(DateTime? fromUtc = null, CancellationToken ct = default)
    {
        var all = new JsonArray();
        var now = DateTimeOffset.UtcNow;
        var end = now.ToUnixTimeMilliseconds();
        var requestedStart = fromUtc.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(fromUtc.Value, DateTimeKind.Utc))
            : now.AddDays(-7);
        // Bybit execution history has a bounded query window. Clamp instead of issuing an invalid request.
        var start = Math.Max(requestedStart.ToUnixTimeMilliseconds(), now.AddDays(-7).ToUnixTimeMilliseconds());
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 20; page++)
        {
            var query = $"category={Category}&settleCoin=USDT&startTime={start}&endTime={end}&limit=100";
            if (!string.IsNullOrWhiteSpace(cursor))
                query += "&cursor=" + Uri.EscapeDataString(cursor);
            var result = await SendAsync(HttpMethod.Get, "/v5/execution/list", query, null, signed: true, ct);
            if (result["list"] is not JsonArray list)
                throw new InvalidOperationException("Bybit execution/list returned no list; execution snapshot is incomplete.");
            foreach (var item in list)
                if (item is not null) all.Add(item.DeepClone());
            var next = result["nextPageCursor"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(next)) return all;
            if (!seenCursors.Add(next))
                throw new InvalidOperationException("Bybit execution/list repeated a pagination cursor; refusing incomplete execution snapshot.");
            cursor = next;
        }
        throw new InvalidOperationException("Bybit execution/list exceeded the 20-page safety limit; refusing incomplete execution snapshot.");
    }

    public async Task<JsonArray> GetAllOpenPositionsAsync(CancellationToken ct = default)
    {
        var all = new JsonArray();
        string? cursor = null;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        for (var page = 0; page < 20; page++)
        {
            var query = "category=linear&settleCoin=USDT&limit=200";
            if (!string.IsNullOrWhiteSpace(cursor))
                query += "&cursor=" + Uri.EscapeDataString(cursor);
            var result = await SendAsync(HttpMethod.Get, "/v5/position/list", query, null, signed: true, ct);
            if (result["list"] is not JsonArray list)
                throw new InvalidOperationException("Bybit position/list returned no list; reconciliation snapshot is incomplete.");

            foreach (var item in list)
                if (item is not null) all.Add(item.DeepClone());

            var next = result["nextPageCursor"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(next)) return all;
            if (!seenCursors.Add(next))
                throw new InvalidOperationException("Bybit position/list repeated a pagination cursor; refusing incomplete reconciliation.");
            cursor = next;
        }
        throw new InvalidOperationException("Bybit position/list exceeded the 20-page safety limit; refusing incomplete reconciliation.");
    }

    public async Task<InstrumentSpec> GetInstrumentSpecAsync(string symbol, CancellationToken ct = default)
    {
        if (_specs.TryGetValue(symbol, out var cached))
            return cached;

        var result = await SendAsync(HttpMethod.Get, "/v5/market/instruments-info",
            $"category={Category}&symbol={symbol}", null, signed: false, ct);

        var item = result["List"]?[0] ?? result["list"]?[0]
                   ?? throw new InvalidOperationException($"Инструмент {symbol} не найден на Bybit");

        var spec = new InstrumentSpec(
            ParseDec(item["priceFilter"]?["tickSize"], 0.01m),
            ParseDec(item["lotSizeFilter"]?["qtyStep"], 0.001m),
            ParseDec(item["lotSizeFilter"]?["minOrderQty"], 0.001m));

        _specs[symbol] = spec;
        return spec;
    }

    public Task<Candle[]> GetCandlesAsync(string symbol, string bybitInterval, int limit, CancellationToken ct = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 1000);
        return GetCandlesRawAsync($"category={Category}&symbol={symbol}&interval={bybitInterval}&limit={safeLimit}", ct);
    }

    public async Task<Candle[]> GetCandlesPagedAsync(string symbol, string bybitInterval, int maxBars, CancellationToken ct = default)
    {
        const int PageSize = 1000;
        // Respect the caller's requested history size. Previously this forced at least
        // 1,000 bars and could return up to almost twice the requested count.
        maxBars = Math.Clamp(maxBars, 0, 30_000);
        if (maxBars == 0) return [];

        var all = new List<Candle>(maxBars);
        long? endMs = null;
        var remaining = maxBars;

        while (remaining > 0)
        {
            ct.ThrowIfCancellationRequested();
            var pageLimit = Math.Min(PageSize, remaining);
            var query = $"category={Category}&symbol={symbol}&interval={bybitInterval}&limit={pageLimit}";
            if (endMs.HasValue) query += $"&end={endMs.Value}";

            Candle[] batch;
            // 10006 — превышена частота запросов: ждём и повторяем ту же страницу.
            for (var attempt = 1; ; attempt++)
            {
                try { batch = await GetCandlesRawAsync(query, ct); break; }
                catch (BybitApiException ex) when (ex.Code == 10006 && attempt < 6)
                {
                    await Task.Delay(TimeSpan.FromSeconds(3 * attempt), ct);
                }
            }
            if (batch.Length == 0) break;

            all.AddRange(batch);
            remaining -= batch.Length;
            endMs = ((DateTimeOffset)batch[0].Timestamp).ToUnixTimeMilliseconds();

            if (batch.Length < pageLimit || remaining <= 0) break;
            await Task.Delay(TimeSpan.FromMilliseconds(120), ct);
        }

        ct.ThrowIfCancellationRequested();
        var seen = new HashSet<long>();
        var result = new List<Candle>(all.Count);
        foreach (var c in all.OrderBy(x => x.Timestamp))
        {
            var key = ((DateTimeOffset)c.Timestamp).ToUnixTimeMilliseconds();
            if (seen.Add(key)) result.Add(c);
        }
        return [.. result];
    }

    public async Task<Dictionary<DateTime, decimal>> GetFundingHistoryAsync(string symbol, int limit, CancellationToken ct = default, long? endMs = null)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/funding/history",
            $"category={Category}&symbol={symbol}&limit={Math.Clamp(limit, 1, 200)}" + (endMs is null ? "" : $"&endTime={endMs}"), null, signed: false, ct);
        var map = new Dictionary<DateTime, decimal>();
        if (result["list"] is JsonArray list)
            foreach (var item in list)
                if (long.TryParse(item?["fundingRateTimestamp"]?.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) &&
                    decimal.TryParse(item?["fundingRate"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var rate))
                    map[DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime] = rate;
        return map;
    }

    private async Task<Candle[]> GetCandlesRawAsync(string query, CancellationToken ct)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/kline", query, null, signed: false, ct);
        if (result["list"] is not JsonArray list || list.Count == 0)
            return [];

        var candles = new List<Candle>(list.Count);
        foreach (var row in list)
        {
            if (row is not JsonArray arr || arr.Count < 6) continue;
            if (!long.TryParse(arr[0]?.GetValue<string>(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                continue;

            candles.Add(new Candle(
                Timestamp: DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime,
                Open: ParseDec(arr[1]),
                High: ParseDec(arr[2]),
                Low: ParseDec(arr[3]),
                Close: ParseDec(arr[4]),
                Volume: ParseDec(arr[5])));
        }

        candles.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
        return [.. candles];
    }

    public async Task<OrderBookSnapshot?> GetOrderBookAsync(string symbol, int limit = 25, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/orderbook",
            $"category={Category}&symbol={symbol}&limit={limit}", null, signed: false, ct);

        if (result["b"] is not JsonArray bids || result["a"] is not JsonArray asks || bids.Count == 0 || asks.Count == 0)
            return null;

        decimal bestBid = 0, bestAsk = 0, bidVol = 0, askVol = 0;
        decimal maxBidPrice = 0, maxBidQty = 0, maxAskPrice = 0, maxAskQty = 0;

        for (var i = 0; i < Math.Min(15, bids.Count); i++)
        {
            if (bids[i] is not JsonArray row || row.Count < 2) continue;
            var p = ParseDec(row[0]);
            var q = ParseDec(row[1]);
            if (i == 0) bestBid = p;
            bidVol += q;
            if (q > maxBidQty) { maxBidQty = q; maxBidPrice = p; }
        }

        for (var i = 0; i < Math.Min(15, asks.Count); i++)
        {
            if (asks[i] is not JsonArray row || row.Count < 2) continue;
            var p = ParseDec(row[0]);
            var q = ParseDec(row[1]);
            if (i == 0) bestAsk = p;
            askVol += q;
            if (q > maxAskQty) { maxAskQty = q; maxAskPrice = p; }
        }

        return new OrderBookSnapshot(bestBid, bestAsk, bidVol, askVol, maxBidPrice, maxBidQty, maxAskPrice, maxAskQty);
    }

    /// <summary>Текущие ставки фандинга всех линейных контрактов одним запросом (/v5/market/tickers, поле fundingRate).</summary>
    public async Task<Dictionary<string, decimal>> GetAllFundingRatesAsync(CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/tickers", $"category={Category}", null, signed: false, ct);
        var map = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        if (result["list"] is System.Text.Json.Nodes.JsonArray arr)
        {
            foreach (var it in arr)
            {
                var sym = it?["symbol"]?.GetValue<string>();
                var fr = it?["fundingRate"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(sym) && decimal.TryParse(fr, NumberStyles.Any, CultureInfo.InvariantCulture, out var v))
                    map[sym] = v;
            }
        }
        return map;
    }

    public async Task<decimal> GetLastPriceAsync(string symbol, CancellationToken ct = default)
    {
        var result = await SendAsync(HttpMethod.Get, "/v5/market/tickers",
            $"category={Category}&symbol={symbol}", null, signed: false, ct);
        var text = result["list"]?[0]?["lastPrice"]?.GetValue<string>()
                   ?? throw new InvalidOperationException($"None ticker {symbol}");
        return decimal.Parse(text, CultureInfo.InvariantCulture);
    }

    public Task<string> PlaceMarketOrderAsync(
        string symbol, string side, decimal quantity,
        decimal? stopLoss = null, decimal? takeProfit = null, CancellationToken ct = default, string? orderLinkId = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["category"] = Category,
            ["symbol"] = symbol,
            ["side"] = side,
            ["orderType"] = "Market",
            ["qty"] = FormatDecimal(quantity),
            ["positionIdx"] = GetPositionIdx(side, reduceOnly: false),
            ["orderLinkId"] = string.IsNullOrWhiteSpace(orderLinkId) ? $"apex-{Guid.NewGuid():N}" : orderLinkId
        };
        if (stopLoss is > 0) payload["stopLoss"] = FormatDecimal(stopLoss.Value);
        if (takeProfit is > 0) payload["takeProfit"] = FormatDecimal(takeProfit.Value);
        return PlaceOrderWithModeFallbackAsync(payload, side, reduceOnly: false, ct);
    }

    public Task<string> PlaceLimitOrderAsync(
        string symbol, string side, decimal quantity, decimal price,
        decimal? stopLoss = null, decimal? takeProfit = null, bool postOnly = true, CancellationToken ct = default, string? orderLinkId = null)
    {
        var payload = new Dictionary<string, object>
        {
            ["category"] = Category,
            ["symbol"] = symbol,
            ["side"] = side,
            ["orderType"] = "Limit",
            ["qty"] = FormatDecimal(quantity),
            ["price"] = FormatDecimal(price),
            ["timeInForce"] = postOnly ? "PostOnly" : "GTC",
            ["positionIdx"] = GetPositionIdx(side, reduceOnly: false),
            ["orderLinkId"] = string.IsNullOrWhiteSpace(orderLinkId) ? $"apex-lim-{Guid.NewGuid():N}" : orderLinkId
        };
        if (stopLoss is > 0) payload["stopLoss"] = FormatDecimal(stopLoss.Value);
        if (takeProfit is > 0) payload["takeProfit"] = FormatDecimal(takeProfit.Value);
        return PlaceOrderWithModeFallbackAsync(payload, side, reduceOnly: false, ct);
    }

    public async Task SetTradingStopAsync(
        string symbol, string positionSide, decimal? stopLoss = null, decimal? takeProfit = null, CancellationToken ct = default)
    {
        var payload = new Dictionary<string, object>
        {
            ["category"] = Category,
["symbol"] = symbol,
["positionIdx"] = GetPositionIdx(positionSide, reduceOnly: false),
["tpslMode"] = "Full"
};
if (stopLoss is > 0) payload["stopLoss"] = FormatDecimal(stopLoss.Value);
if (takeProfit is > 0) payload["takeProfit"] = FormatDecimal(takeProfit.Value);
try
{
await SendAsync(HttpMethod.Post, "/v5/position/trading-stop", "", JsonSerializer.Serialize(payload), signed: true, ct);
}
catch (BybitApiException ex) when (ex.Code == 10001 && !_isHedgeMode)
{
_isHedgeMode = true;
payload["positionIdx"] = GetPositionIdx(positionSide, reduceOnly: false);
await SendAsync(HttpMethod.Post, "/v5/position/trading-stop", "", JsonSerializer.Serialize(payload), signed: true, ct);
}
}
public async Task<(string Status, decimal CumQty, decimal AvgPrice)> GetOrderStatusAsync(
string symbol, string orderId, CancellationToken ct = default)
{
var open = await SendAsync(HttpMethod.Get, "/v5/order/realtime",
$"category={Category}&symbol={symbol}&orderId={orderId}", null, signed: true, ct);
var item = open["list"]?[0];
if (item is null)
{
var hist = await SendAsync(HttpMethod.Get, "/v5/order/history",
$"category={Category}&symbol={symbol}&orderId={orderId}", null, signed: true, ct);
item = hist["list"]?[0];
}
if (item is null) return ("NotFound", 0m, 0m);
var status = item["orderStatus"]?.GetValue<string>() ?? "Unknown";
var cum = ParseDec(item["cumExecQty"]);
var avg = ParseDec(item["avgPrice"]);
return (status, cum, avg);
}
public async Task<(decimal AvgExitPrice, decimal ClosedPnl)?> GetLatestClosedPnlAsync(string symbol, CancellationToken ct = default)
{
var res = await SendAsync(HttpMethod.Get, "/v5/position/closed-pnl",
$"category={Category}&symbol={symbol}&limit=1", null, signed: true, ct);
var item = res["list"]?[0];
if (item is null) return null;
var avgExit = ParseDec(item["avgExitPrice"]);
var closedPnl = ParseDec(item["closedPnl"]);
return avgExit > 0 ? (avgExit, closedPnl) : null;
}
public Task<string> CloseMarketPositionAsync(string symbol, string oppositeSide, decimal quantity, CancellationToken ct = default)
{
var payload = new Dictionary<string, object>
{
["category"] = Category,
["symbol"] = symbol,
["side"] = oppositeSide,
["orderType"] = "Market",
["qty"] = FormatDecimal(quantity),
["reduceOnly"] = true,
["positionIdx"] = GetPositionIdx(oppositeSide, reduceOnly: true),
["orderLinkId"] = $"apex-close-{Guid.NewGuid():N}"
};
return PlaceOrderWithModeFallbackAsync(payload, oppositeSide, reduceOnly: true, ct);
}
public async Task CancelOrderAsync(string symbol, string orderId, CancellationToken ct = default)
{
var body = JsonSerializer.Serialize(new { category = Category, symbol, orderId });
await SendAsync(HttpMethod.Post, "/v5/order/cancel", "", body, signed: true, ct);
}
private int GetPositionIdx(string orderSide, bool reduceOnly)
{
if (!_isHedgeMode) return 0;
var isBuyOrder = string.Equals(orderSide, "Buy", StringComparison.OrdinalIgnoreCase);
if (!reduceOnly) return isBuyOrder ? 1 : 2;
return isBuyOrder ? 2 : 1;
}
private async Task<string> PlaceOrderWithModeFallbackAsync(
Dictionary<string, object> payload, string side, bool reduceOnly, CancellationToken ct)
{
try
{
return await PlaceOrderAsync(payload, ct);
}
catch (BybitApiException ex) when (ex.Code == 10001 && !_isHedgeMode)
{
_isHedgeMode = true;
payload["positionIdx"] = GetPositionIdx(side, reduceOnly);
return await PlaceOrderAsync(payload, ct);
}
}
private async Task<string> PlaceOrderAsync(object order, CancellationToken ct)
{
var result = await SendAsync(HttpMethod.Post, "/v5/order/create", "", JsonSerializer.Serialize(order), signed: true, ct);
return result["orderId"]?.GetValue<string>() ?? throw new InvalidOperationException("No orderId");
}
private static decimal ParseDec(JsonNode? node, decimal fallback = 0m)
{
var s = node?.ToString();
return !string.IsNullOrWhiteSpace(s) && decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var val)
? val
: fallback;
}
private static string FormatDecimal(decimal value) => value.ToString("0.########", CultureInfo.InvariantCulture);
private async Task<System.Text.Json.Nodes.JsonNode> SendAsync(HttpMethod method, string path, string query, string? body, bool signed, CancellationToken ct)
{
var maxAttempts = method == HttpMethod.Get ? 3 : 1;
for (var attempt = 1; ; attempt++)
{
try
{
return await SendOnceAsync(method, path, query, body, signed, ct);
}
catch (Exception ex) when (attempt < maxAttempts && IsTransient(ex, ct))
{
await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), ct);
}
}
}
private async Task<System.Text.Json.Nodes.JsonNode> SendOnceAsync(HttpMethod method, string path, string query, string? body, bool signed, CancellationToken ct)
{
var url = string.IsNullOrEmpty(query) ? path : $"{path}?{query}";
using var request = new HttpRequestMessage(method, url);
if (body is not null)
request.Content = new StringContent(body, Encoding.UTF8, "application/json");
if (signed)
{
if (!options.HasCredentials)
throw new InvalidOperationException("No Bybit keys");
var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
var payload = method == HttpMethod.Get ? query : body ?? string.Empty;
var signature = Sign(timestamp + options.ApiKey + _recvWindow + payload);
request.Headers.Add("X-BAPI-API-KEY", options.ApiKey);
request.Headers.Add("X-BAPI-TIMESTAMP", timestamp);
request.Headers.Add("X-BAPI-RECV-WINDOW", _recvWindow);
request.Headers.Add("X-BAPI-SIGN", signature);
}
using var response = await _http.SendAsync(request, ct);
var text = await response.Content.ReadAsStringAsync(ct);
if (!response.IsSuccessStatusCode)
throw new HttpRequestException($"Bybit HTTP {(int)response.StatusCode}: {text}", null, response.StatusCode);
var node = JsonNode.Parse(text) ?? throw new InvalidOperationException("Empty Bybit response");
var code = node["retCode"]?.GetValue<int>() ?? -1;
if (code != 0)
throw new BybitApiException(code, node["retMsg"]?.ToString() ?? "unknown");
return node["result"] ?? new JsonObject();
}
private static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
{
HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => true,
HttpRequestException { StatusCode: null } => true,
TaskCanceledException when !ct.IsCancellationRequested => true,
BybitApiException { Code: 10006 or 10016 } => true,
_ => false
};
private string Sign(string payload)
{
var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(options.ApiSecret!), Encoding.UTF8.GetBytes(payload));
return Convert.ToHexString(hash).ToLowerInvariant();
}
public void Dispose() => _http.Dispose();
}


