using System.Collections.Concurrent;
using ApexFutures.Models;
using ApexFutures.Quant;

namespace ApexFutures.Exchange;

public sealed class MarketDataCache(BybitRestClient rest)
{
    private readonly ConcurrentDictionary<string, (DateTime At, Candle[] Data)> _candles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (DateTime At, OrderBookSnapshot? Data)> _books = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<Candle[]>> _inflightCandles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task<OrderBookSnapshot?>> _inflightBooks = new(StringComparer.OrdinalIgnoreCase);

    public BybitRestClient Rest => rest;

    public async Task<Candle[]> GetCandlesAsync(string symbol, string interval, int limit, TimeSpan ttl, CancellationToken ct)
    {
        var key = $"{symbol}|{interval}|{limit}";
        if (_candles.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ttl && hit.Data.Length > 1)
        {
            var formingEndsAt = hit.Data[^1].Timestamp + TimeSpan.FromMinutes(int.Parse(interval));
            if (DateTime.UtcNow < formingEndsAt)
                return hit.Data;
        }

        var task = _inflightCandles.GetOrAdd(key, _ => FetchAndCacheCandlesAsync(key, symbol, interval, limit));
        return await task.WaitAsync(ct);
    }

    private async Task<Candle[]> FetchAndCacheCandlesAsync(string key, string symbol, string interval, int limit)
    {
        try
        {
            var data = await rest.GetCandlesAsync(symbol, interval, limit, CancellationToken.None);
            if (data.Length > 0)
                _candles[key] = (DateTime.UtcNow, data);
            return data;
        }
        finally
        {
            _inflightCandles.TryRemove(key, out _);
        }
    }

    public async Task<OrderBookSnapshot?> GetOrderBookAsync(string symbol, int depth, TimeSpan ttl, CancellationToken ct)
    {
        var key = $"{symbol}|{depth}";
        if (_books.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < ttl)
            return hit.Data;

        var task = _inflightBooks.GetOrAdd(key, _ => FetchAndCacheBookAsync(key, symbol, depth));
        return await task.WaitAsync(ct);
    }

    private async Task<OrderBookSnapshot?> FetchAndCacheBookAsync(string key, string symbol, int depth)
    {
        try
        {
            var data = await rest.GetOrderBookAsync(symbol, depth, CancellationToken.None);
            _books[key] = (DateTime.UtcNow, data);
            return data;
        }
        finally
        {
            _inflightBooks.TryRemove(key, out _);
        }
    }
}
