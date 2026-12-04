using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ApexFutures.Exchange;

public readonly record struct MarketTick(string Symbol, decimal Price, decimal Volume, DateTime Timestamp);

public sealed class BybitWebSocketFeed(BybitOptions options, ILogger<BybitWebSocketFeed> logger)
{
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(40);

    public bool IsConnected { get; private set; }
    public DateTime LastTickAt { get; private set; }
    public event Action<MarketTick>? OnTick;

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
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                IsConnected = false;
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

        var topics = options.Symbols.Select(s => $"publicTrade.{s}").ToArray();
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
            if (topic is null || !topic.StartsWith("publicTrade.", StringComparison.Ordinal))
                return;

            if (!root.TryGetProperty("data", out var dataProp) || dataProp.ValueKind != JsonValueKind.Array)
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

                LastTickAt = DateTime.UtcNow;
                OnTick?.Invoke(new MarketTick(symbol, price, volume, DateTime.UtcNow));
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning("Ошибка разбора сообщения WS: {Message}", ex.Message);
        }
    }
}