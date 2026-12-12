using ApexFutures.Exchange;

namespace ApexFutures.Trading;

public sealed class BybitServerClock(BybitRestClient client, ILogger<BybitServerClock> logger) : BackgroundService
{
    private long _offsetTicks;
    private volatile bool _synced;
    public DateTime UtcNow => DateTime.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));
    public bool IsSynced => _synced;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var before = DateTime.UtcNow;
                var server = await client.GetServerTimeUtcAsync(stoppingToken);
                var after = DateTime.UtcNow;
                var midpoint = before + TimeSpan.FromTicks((after - before).Ticks / 2);
                Interlocked.Exchange(ref _offsetTicks, (server - midpoint).Ticks);
                _synced = true;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _synced = false; logger.LogWarning("Bybit server-time sync failed: {Message}", ex.Message); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
