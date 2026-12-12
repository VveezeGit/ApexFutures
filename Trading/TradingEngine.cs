using System.Threading.Channels;
using ApexFutures.Exchange;

namespace ApexFutures.Trading;

public sealed class TradingEngine(
    BybitWebSocketFeed feed,
    TraderRegistry registry,
    StrategyCoordinator strategyCoordinator,
    ILogger<TradingEngine> logger) : BackgroundService
{
    private long _droppedEvents;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await registry.WarmUpAsync(stoppingToken);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var token = linkedCts.Token;

        var channel = Channel.CreateBounded<MarketTick>(new BoundedChannelOptions(10_000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        }, dropped =>
        {
            var total = Interlocked.Increment(ref _droppedEvents);
            if (total == 1 || total % 500 == 0)
                logger.LogWarning("Переполнение очереди тиков! Отброшено: {Count} ({Symbol})", total, dropped.Symbol);
        });

        // Пропускаем в канал только тики по символам с открытой позицией: иначе DropOldest может выбросить нужные тики.
        void Handler(MarketTick tick)
        {
            if (registry.IsSymbolTracked(tick.Symbol))
                channel.Writer.TryWrite(tick);
        }
        feed.OnTick += Handler;
        void StrategyTradeHandler(MarketTick tick) => strategyCoordinator.HandleTrade(tick);
        void StrategyTickerHandler(BybitTicker ticker) => strategyCoordinator.HandleTicker(ticker);
        feed.OnTick += StrategyTradeHandler;
        feed.OnTicker += StrategyTickerHandler;

        var feedTask = Task.Run(async () =>
        {
            var delay = TimeSpan.FromSeconds(2);
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await feed.RunAsync(token);
                        delay = TimeSpan.FromSeconds(2);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Ошибка BybitWebSocketFeed, перезапуск через {Delay}с", delay.TotalSeconds);
                        try { await Task.Delay(delay, token); }
                        catch (OperationCanceledException) { break; }
                        delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 30));
                    }
                }
            }
            finally
            {
                channel.Writer.TryComplete();
            }
        }, token);

        var scannerTask = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await registry.ScanAllAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Ошибка в цикле MTF-сканера");
                }

                try { await Task.Delay(TimeSpan.FromSeconds(5), token); }
                catch (OperationCanceledException) { break; }
            }
        }, token);

        try
        {
            await foreach (var tick in channel.Reader.ReadAllAsync(token))
            {
                try
                {
                    await registry.ProcessTickAsync(tick, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Ошибка обработки тика {Symbol}", tick.Symbol);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            feed.OnTick -= Handler;
            feed.OnTick -= StrategyTradeHandler;
            feed.OnTicker -= StrategyTickerHandler;
            await linkedCts.CancelAsync();
        }

        await Task.WhenAll(IgnoreCancelAsync(feedTask), IgnoreCancelAsync(scannerTask));
    }

    private static async Task IgnoreCancelAsync(Task task)
    {
        try { await task; }
        catch (OperationCanceledException) { }
    }
}
