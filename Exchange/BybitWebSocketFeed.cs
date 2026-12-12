using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ApexFutures.Exchange;

public readonly record struct MarketTick(string Symbol, decimal Price, decimal Volume, DateTime Timestamp, string Side = "");
public readonly record struct BybitTicker(string Symbol, decimal LastPrice, decimal Price24hPcnt,
    decimal FundingRate, long NextFundingTimeMs, decimal Turnover24h, DateTime Timestamp);

public sealed class BybitWebSocketFeed(BybitOptions options, ILogger<BybitWebSocketFeed> logger)
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(40);

    public bool IsConnected { get; private set; }
    /// <summary>Last market-data event of any type, in UTC.</summary>
    public DateTime LastTickAt { get; private set; }
    /// <summary>Last publicTrade event, in UTC. Distinguishes a live socket from a stale trade stream.</summary>
    public DateTime LastTradeAt { get; private set; }
    /// <summary>Last ticker snapshot/delta, in UTC.</summary>
    public DateTime LastTickerAt { get; private set; }
    public DateTime? LastConnectedAt { get; private set; }
    public long SuccessfulConnections { get; private set; }
    public string? LastConnectionError { get; private set; }
    public event Action<MarketTick>? OnTick;
    public event Action<BybitTicker>? OnTicker;
    private readonly ConcurrentDictionary<string, BybitTicker> _tickerState = new(StringComparer.OrdinalIgnoreCase);

    public async Task RunAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndReadAsync(ct, () =>
                {
                    delay = TimeSpan.FromSeconds(1);
                    IsConnected = true;
                    LastConnectedAt = DateTime.UtcNow;
                    SuccessfulConnections++;
                    LastConnectionError = null;
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                IsConnected = false;
                LastConnectionError = ex.Message.Length > 240 ? ex.Message[..240] : ex.Message;
                logger.LogWarning("WebSocket: {Message}. Переподключение через {Delay}с", ex.Message, delay.TotalSeconds);
            }

            IsConnected = false;
            try { await Task.Delay(delay, ct); }
            catch (OperationCanceledException) { break; }

            delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
        }
    }

    private async Task ConnectAndReadAsync(CancellationToken ct, Action onConnected)
    {
        using var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = PingInterval;
        await socket.ConnectAsync(new Uri(options.PublicWsUrl), ct);

        var topics = options.Symbols.SelectMany(s => new[] { $"publicTrade.{s}", $"tickers.{s}" }).ToArray();
        foreach (var chunk in topics.Chunk(10))
        {
            var sub = JsonSerializer.SerializeToUtf8Bytes(new { op = "subscribe", args = chunk });
            await socket.SendAsync(sub, WebSocketMessageType.Text, true, ct);
        }

        onConnected();
        logger.LogInformation("WebSocket подключён: {Topics}", topics);

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingTask = PingLoopAsync(socket, sessionCts);

        try
        {
            await ReadLoopAsync(socket, sessionCts.Token);
        }
        finally
        {
            await sessionCts.CancelAsync();
            try { await pingTask; } catch { }
        }
    }

    private async Task PingLoopAsync(ClientWebSocket socket, CancellationTokenSource sessionCts)
    {
        var ping = Encoding.UTF8.GetBytes("{\"op\":\"ping\"}");
        var ct = sessionCts.Token;

        try
        {
            while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
            {
                await Task.Delay(PingInterval, ct);
                await socket.SendAsync(ping, WebSocketMessageType.Text, true, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch
        {
            await sessionCts.CancelAsync();
        }
    }

    private async Task ReadLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (!ct.IsCancellationRequested && socket.State == WebSocketState.Open)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(ReceiveTimeout);

                try
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new WebSocketException("таймаут ожидания данных от биржи (40с)");
                }

                if (result.MessageType == WebSocketMessageType.Close)
                    throw new WebSocketException("сервер закрыл соединение");

                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);

            ProcessMessage(message.GetBuffer().AsMemory(0, (int)message.Length));
        }
    }

    private void ProcessMessage(ReadOnlyMemory<byte> utf8Json)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("topic", out var topicProp))
                return;

            var topic = topicProp.GetString();
            if (topic is null || !root.TryGetProperty("data", out var dataProp)) return;
            if (topic.StartsWith("tickers.", StringComparison.Ordinal))
            {
                if (dataProp.ValueKind != JsonValueKind.Object) return;
                var symbol = topic["tickers.".Length..];
                var receivedUtc = DateTime.UtcNow;
                var exchangeUtc = root.TryGetProperty("ts", out var tsProp) &&
                    long.TryParse(tsProp.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tsMs)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime
                    : receivedUtc;

                // Bybit linear tickers are snapshot + delta. Missing properties in a delta
                // mean "unchanged", not zero; merge them with the last known ticker state.
                var previous = _tickerState.GetValueOrDefault(symbol);
                decimal ReadDecimal(string name, decimal current) =>
                    dataProp.TryGetProperty(name, out var value) &&
                    decimal.TryParse(value.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed : current;
                long ReadLong(string name, long current) =>
                    dataProp.TryGetProperty(name, out var value) &&
                    long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                        ? parsed : current;

                var merged = new BybitTicker(
                    symbol,
                    ReadDecimal("lastPrice", previous.LastPrice),
                    ReadDecimal("price24hPcnt", previous.Price24hPcnt),
                    ReadDecimal("fundingRate", previous.FundingRate),
                    ReadLong("nextFundingTime", previous.NextFundingTimeMs),
                    ReadDecimal("turnover24h", previous.Turnover24h),
                    exchangeUtc);
                _tickerState[symbol] = merged;
                LastTickAt = receivedUtc;
                LastTickerAt = receivedUtc;
                OnTicker?.Invoke(merged);
                return;
            }
            if (!topic.StartsWith("publicTrade.", StringComparison.Ordinal) || dataProp.ValueKind != JsonValueKind.Array)
                return;
            var fallbackSymbol = topic["publicTrade.".Length..];

            foreach (var trade in dataProp.EnumerateArray())
            {
                if (!trade.TryGetProperty("p", out var priceProp))
                    continue;

                if (!decimal.TryParse(priceProp.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var price))
                    continue;

                decimal volume = 0m;
                if (trade.TryGetProperty("v", out var volProp))
                    decimal.TryParse(volProp.GetString(), NumberStyles.Number, CultureInfo.InvariantCulture, out volume);

                var symbol = trade.TryGetProperty("s", out var symProp)
                    ? symProp.GetString() ?? fallbackSymbol
                    : fallbackSymbol;

                var side = trade.TryGetProperty("S", out var sideProp) ? sideProp.GetString() ?? "" : "";
                var time = trade.TryGetProperty("T", out var timeProp) && long.TryParse(timeProp.ToString(), out var ms)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime : DateTime.UtcNow;
                LastTickAt = DateTime.UtcNow;
                LastTradeAt = LastTickAt;
                OnTick?.Invoke(new MarketTick(symbol, price, volume, time, side));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Ошибка разбора сообщения WS: {Message}", ex.Message);
        }
    }
}
