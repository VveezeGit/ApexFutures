using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace ApexFutures.Services;

public sealed record LeadLagTrade(DateTime Time, string Symbol, string Side, string Variant, double NetPct, int HoldMs);

public sealed record LeadLagVariant(string Name, int Signals, int Trades, int Wins, double NetPct);

public sealed record LeadLagStatus(
    bool Running, string? Error, DateTime? StartedUtc, long BinanceMessages, long BybitMessages, int LagMs,
    IReadOnlyList<LeadLagVariant> Variants, IReadOnlyList<LeadLagTrade> Last);

/// <summary>
/// Lead-Lag (Binance ведёт, Bybit догоняет) — ТОЛЬКО виртуальные сделки, ордера не отправляются.
/// Две версии считаются одновременно: «простая» (вход и выход по рынку) и «умная» (микроцена + перекос сделок,
/// лимитный вход и выход; лимитка исполнена, только если цена прошла сквозь неё).
/// </summary>
public sealed class LeadLagService(ILogger<LeadLagService> logger)
{
    private static readonly string[] Symbols = ["BTCUSDT", "ETHUSDT", "SOLUSDT"];
    private const double TakerFee = 0.00055;
    private const double Threshold = 2 * TakerFee + 0.0003; // комиссии + запас на спред
    private const double ExitGap = 0.0002;
    private const double MakerFee = 0.0002;
    private const double SmartEdge = 0.0006;   // 6 б.п.
    private const double FlowRatio = 3;
    private static readonly TimeSpan FlowWindow = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan EntryTtl = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan SmartMaxHold = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan MaxHold = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Stale = TimeSpan.FromSeconds(2);

    private sealed class Book
    {
        public double LeadMid, LeadMicro, Bid, Ask, Basis, MicroBasis;
        public readonly Queue<(DateTime At, double Buy, double Sell)> Flow = new();
        public readonly Smart S = new();
        public DateTime LeadAt, FollowAt, BasisFrom;
        public int Dir;                 // 0 — нет позиции, 1 long, -1 short
        public DateTime SignalAt, EntryAt;
        public DateTime? ExitSignalAt;
        public double Entry, Gap;       // Entry == 0 — ордер ещё «в пути»
    }

    private sealed class Smart
    {
        public int Dir;
        public bool Placed, Filled;
        public DateTime SignalAt, EntryAt;
        public DateTime? ExitSignalAt;
        public double Price, Target;
    }

    private readonly object _lock = new();
    private readonly Dictionary<string, Book> _books = new();
    private readonly Queue<LeadLagTrade> _last = new();
    private CancellationTokenSource? _cts;
    private DateTime? _started;
    private string? _error;
    private long _leadMsgs, _followMsgs;
    private double _lagMs;
    private readonly int[] _signals = new int[2], _trades = new int[2], _wins = new int[2];
    private readonly double[] _net = new double[2];

    public void Start(TimeSpan duration)
    {
        lock (_lock)
        {
            if (_cts is { IsCancellationRequested: false }) return;
            _books.Clear();
            foreach (var s in Symbols) _books[s] = new Book();
            _last.Clear();
            Array.Clear(_signals); Array.Clear(_trades); Array.Clear(_wins); Array.Clear(_net);
            _leadMsgs = _followMsgs = 0; _lagMs = 0; _error = null;
            _started = DateTime.UtcNow;
            var cts = _cts = new CancellationTokenSource(duration);
            _ = Task.Run(() => RunAsync(cts));
        }
    }

    public void Stop()
    {
        lock (_lock) _cts?.Cancel();
    }

    public LeadLagStatus Status()
    {
        lock (_lock)
            return new LeadLagStatus(_cts is { IsCancellationRequested: false }, _error, _started, _leadMsgs, _followMsgs, (int)_lagMs,
                new[] { "Простая", "Умная" }.Select((n, i) =>
                    new LeadLagVariant(n, _signals[i], _trades[i], _wins[i], Math.Round(_net[i] * 100, 3))).ToArray(),
                _last.Reverse().ToArray());
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        var streams = string.Join('/', Symbols.Select(s => s.ToLowerInvariant() + "@bookTicker"));
        var lead = ReadAsync(new Uri("wss://fstream.binance.com/public/stream?streams=" + streams), null, OnLead, cts.Token);
        var sub = JsonSerializer.Serialize(new { op = "subscribe", args = Symbols.Select(s => "orderbook.1." + s).ToArray() });
        var flow = ReadAsync(new Uri("wss://fstream.binance.com/market/stream?streams=" +
            string.Join('/', Symbols.Select(s => s.ToLowerInvariant() + "@aggTrade"))), null, OnFlow, cts.Token);
        var follow = ReadAsync(new Uri("wss://stream.bybit.com/v5/public/linear"), sub, OnFollow, cts.Token);
        try
        {
            await await Task.WhenAny(lead, flow, follow);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lock (_lock) _error = "Нет связи с биржей: " + ex.Message;
            logger.LogWarning("Lead-Lag остановлен: {Message}", ex.Message);
        }
        cts.Cancel();
        try { await Task.WhenAll(lead, flow, follow); } catch { }
    }

    private static async Task ReadAsync(Uri uri, string? subscribe, Action<JsonElement> handle, CancellationToken ct)
    {
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(uri, ct);
        if (subscribe is not null)
            await socket.SendAsync(System.Text.Encoding.UTF8.GetBytes(subscribe), WebSocketMessageType.Text, true, ct);
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        var lastPing = DateTime.UtcNow;
        while (true)
        {
            // Bybit закрывает соединение без пинга
            if (subscribe is not null && DateTime.UtcNow - lastPing > TimeSpan.FromSeconds(20))
            {
                lastPing = DateTime.UtcNow;
                await socket.SendAsync("{\"op\":\"ping\"}"u8.ToArray(), WebSocketMessageType.Text, true, ct);
            }
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close) throw new WebSocketException("биржа закрыла соединение");
                message.Write(buffer, 0, result.Count);
            }
            while (!result.EndOfMessage);
            using var doc = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
            handle(doc.RootElement);
        }
    }

    private static double Num(JsonElement e) =>
        double.TryParse(e.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    private void OnLead(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var d) || !d.TryGetProperty("s", out var s)) return;
        lock (_lock)
        {
            if (!_books.TryGetValue(s.GetString() ?? "", out var book)) return;
            var bid = Num(d.GetProperty("b")); var ask = Num(d.GetProperty("a"));
            if (bid <= 0 || ask <= 0) return;
            _leadMsgs++;
            book.LeadMid = (bid + ask) / 2;
            var bidSize = Num(d.GetProperty("B")); var askSize = Num(d.GetProperty("A"));
            book.LeadMicro = bidSize + askSize > 0 ? (bid * askSize + ask * bidSize) / (bidSize + askSize) : book.LeadMid;
            if (d.TryGetProperty("E", out var ev))
                _lagMs += (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ev.GetInt64() - _lagMs) * 0.01;
            book.LeadAt = DateTime.UtcNow;
            Evaluate(s.GetString()!, book);
            EvaluateSmart(s.GetString()!, book);
        }
    }

    private void OnFlow(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var d) || !d.TryGetProperty("s", out var s)) return;
        lock (_lock)
        {
            if (!_books.TryGetValue(s.GetString() ?? "", out var book)) return;
            var value = Num(d.GetProperty("p")) * Num(d.GetProperty("q"));
            var sell = d.GetProperty("m").GetBoolean(); // покупатель — мейкер, значит агрессор продавал
            book.Flow.Enqueue((DateTime.UtcNow, sell ? 0 : value, sell ? value : 0));
        }
    }

    private void OnFollow(JsonElement root)
    {
        if (!root.TryGetProperty("data", out var d) || d.ValueKind != JsonValueKind.Object || !d.TryGetProperty("s", out var s)) return;
        lock (_lock)
        {
            if (!_books.TryGetValue(s.GetString() ?? "", out var book)) return;
            foreach (var (name, isBid) in new[] { ("b", true), ("a", false) })
            {
                if (!d.TryGetProperty(name, out var side)) continue;
                foreach (var level in side.EnumerateArray())
                {
                    if (Num(level[1]) <= 0) continue;
                    if (isBid) book.Bid = Num(level[0]); else book.Ask = Num(level[0]);
                }
            }
            _followMsgs++;
            book.FollowAt = DateTime.UtcNow;
            Evaluate(s.GetString()!, book);
            EvaluateSmart(s.GetString()!, book);
        }
    }

    private void Evaluate(string symbol, Book b)
    {
        var now = DateTime.UtcNow;
        if (b.LeadMid <= 0 || b.Bid <= 0 || b.Ask <= 0) return;
        var fresh = now - b.LeadAt < Stale && now - b.FollowAt < Stale;
        var premium = b.LeadMid / ((b.Bid + b.Ask) / 2) - 1;
        if (b.BasisFrom == default) { b.BasisFrom = now; b.Basis = premium; b.MicroBasis = premium; }
        var gap = premium - b.Basis;

        if (b.Dir == 0)
        {
            // Постоянная разница цен между биржами — не сигнал, поэтому вычитаем медленное среднее.
            b.Basis += (premium - b.Basis) * 0.002;
            if (!fresh || now - b.BasisFrom < TimeSpan.FromSeconds(30) || Math.Abs(gap) < Threshold) return;
            b.Dir = gap > 0 ? 1 : -1;
            b.SignalAt = now; b.Gap = Math.Abs(gap); b.Entry = 0; b.ExitSignalAt = null;
            _signals[0]++;
            return;
        }

        if (b.Entry == 0)
        {
            if (now - b.SignalAt < Latency) return;
            b.Entry = b.Dir > 0 ? b.Ask : b.Bid;
            b.EntryAt = now;
            return;
        }

        if (b.ExitSignalAt is null && (gap * b.Dir < ExitGap || now - b.EntryAt > MaxHold)) b.ExitSignalAt = now;
        if (b.ExitSignalAt is not { } at || now - at < Latency) return;

        var exit = b.Dir > 0 ? b.Bid : b.Ask;
        Record(0, symbol, b.Dir, b.Dir * (exit - b.Entry) / b.Entry - 2 * TakerFee, now - b.EntryAt);
        b.Dir = 0;
    }

    private void EvaluateSmart(string symbol, Book b)
    {
        var now = DateTime.UtcNow;
        while (b.Flow.Count > 0 && now - b.Flow.Peek().At > FlowWindow) b.Flow.Dequeue();
        if (b.LeadMicro <= 0 || b.Bid <= 0 || b.Ask <= 0) return;
        var premium = b.LeadMicro / ((b.Bid + b.Ask) / 2) - 1;
        if (b.BasisFrom == default) return;
        var fair = b.LeadMicro / (1 + b.MicroBasis);
        var p = b.S;

        if (p.Dir == 0)
        {
            b.MicroBasis += (premium - b.MicroBasis) * 0.002;
            if (now - b.LeadAt >= Stale || now - b.FollowAt >= Stale || now - b.BasisFrom < TimeSpan.FromSeconds(30)) return;
            double buy = 0, sell = 0;
            foreach (var f in b.Flow) { buy += f.Buy; sell += f.Sell; }
            if (fair / b.Ask - 1 > SmartEdge && buy > 0 && buy >= FlowRatio * sell) p.Dir = 1;
            else if (1 - fair / b.Bid > SmartEdge && sell > 0 && sell >= FlowRatio * buy) p.Dir = -1;
            else return;
            p.SignalAt = now; p.Placed = p.Filled = false; p.ExitSignalAt = null;
            _signals[1]++;
            return;
        }

        if (!p.Placed)
        {
            if (now - p.SignalAt < Latency) return;
            var price = p.Dir > 0 ? b.Bid : b.Ask;
            p.Price = price; p.Placed = true;
            return;
        }

        if (!p.Filled)
        {
            // Цена прошла сквозь нашу лимитку — значит, до нас дошла очередь.
            if (p.Dir > 0 ? b.Bid < p.Price : b.Ask > p.Price)
            {
                p.Filled = true; p.EntryAt = now;
                p.Target = p.Dir > 0 ? Math.Max(fair, p.Price * 1.0001) : Math.Min(fair, p.Price * 0.9999);
            }
            else if (now - p.SignalAt > Latency + EntryTtl) p.Dir = 0; // не исполнилась — отменяем
            return;
        }

        if (p.ExitSignalAt is null)
        {
            if (p.Dir > 0 ? b.Ask > p.Target : b.Bid < p.Target)
            {
                Record(1, symbol, p.Dir, p.Dir * (p.Target - p.Price) / p.Price - 2 * MakerFee, now - p.EntryAt);
                p.Dir = 0;
                return;
            }
            if (now - p.EntryAt > SmartMaxHold || p.Dir * (fair / p.Price - 1) < -ExitGap) p.ExitSignalAt = now;
            return;
        }

        if (now - p.ExitSignalAt.Value < Latency) return;
        var exit = p.Dir > 0 ? b.Bid : b.Ask;
        Record(1, symbol, p.Dir, p.Dir * (exit - p.Price) / p.Price - MakerFee - TakerFee, now - p.EntryAt);
        p.Dir = 0;
    }

    private void Record(int variant, string symbol, int dir, double net, TimeSpan hold)
    {
        _trades[variant]++; if (net > 0) _wins[variant]++; _net[variant] += net;
        _last.Enqueue(new LeadLagTrade(DateTime.UtcNow, symbol, dir > 0 ? "Long" : "Short", variant == 0 ? "Простая" : "Умная",
            Math.Round(net * 100, 3), (int)hold.TotalMilliseconds));
        while (_last.Count > 10) _last.Dequeue();
    }
}
