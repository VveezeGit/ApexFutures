using System.Collections.Concurrent;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Exchange;
using ApexFutures.Models;
using ApexFutures.Services;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Trading;

public sealed class TraderRegistry(
    MarketDataCache market,
    BybitOptions options,
    EncryptionService crypto,
    SubscriptionService subscriptions,
    ScannerLogService scannerLog,
    IServiceScopeFactory scopeFactory,
    ILoggerFactory loggerFactory,
    StrategySettingsService strategySettings)
{
    private int _btcHooked;

    private readonly ConcurrentDictionary<long, TraderService> _sessions = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    // Индекс «символ → пользователи с открытой позицией по нему». Тик обрабатывается только этими сессиями.
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<long, byte>> _symbolUsers = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>true, если хотя бы у одного пользователя есть открытая позиция по символу (фильтр тиков на входе в канал).</summary>
    public bool IsSymbolTracked(string symbol) =>
        _symbolUsers.TryGetValue(symbol, out var users) && !users.IsEmpty;

    private void OnPositionIndexChanged(long userId, string symbol, bool added)
    {
        if (added)
        {
            _symbolUsers.GetOrAdd(symbol, _ => new ConcurrentDictionary<long, byte>())[userId] = 0;
        }
        else if (_symbolUsers.TryGetValue(symbol, out var users))
        {
            users.TryRemove(userId, out _);
        }
    }
    private readonly ILogger _logger = loggerFactory.CreateLogger<TraderRegistry>();

    public event Action<long, Position>? OnPositionOpened;
    public event Action<long, Position>? OnPositionClosed;
    public event Action<long, PendingSignalItem>? OnSignalQueued;
    public event Action<long, string>? OnNotice;
    public void Notify(long userId, string text) { try { OnNotice?.Invoke(userId, text); } catch { } }

    public int OpenPositionsTotal => _sessions.Values.Sum(s => s.GetOpenPositions().Count);
    public int ActiveScanners => _sessions.Values.Count(s => s.IsScannerActive);

    public async Task<TraderService> GetAsync(long userId, CancellationToken ct = default)
    {
        if (_sessions.TryGetValue(userId, out var existing))
            return existing;

        await _gate.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(userId, out existing))
                return existing;

            var session = new TraderService(userId, market, options, scopeFactory, loggerFactory.CreateLogger<TraderService>(), scannerLog);
            session.OnPositionIndexChanged = OnPositionIndexChanged;
            session.OnPositionOpened += (u, p) => OnPositionOpened?.Invoke(u, p);
            session.OnPositionClosed += (u, p) => OnPositionClosed?.Invoke(u, p);
            session.OnSignalQueued += (u, s) => OnSignalQueued?.Invoke(u, s);
            session.OnNotice += (u, t) => OnNotice?.Invoke(u, t);

            await ApplyCredentialsAsync(session, ct);
            session.RiskGate = () =>
            {
                var set = strategySettings.Get(userId);
                return (set.StopNewEntries, set.MaxOpenPositions);
            };
            if (Interlocked.Exchange(ref _btcHooked, 1) == 0)
                strategySettings.BtcToggled += (id, on) =>
                {
                    if (_sessions.TryGetValue(id, out var target)) target.BtcStrategyEnabled = on;
                };
            _sessions[userId] = session;
            // Читаем после публикации сессии, чтобы не потерять параллельное переключение.
            session.BtcStrategyEnabled = strategySettings.Get(userId).Strategies[ApexFutures.Strategies.StrategyProfiles.Btc].Enabled;
            return session;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RefreshCredentialsAsync(long userId, CancellationToken ct = default)
    {
        var session = await GetAsync(userId, ct);
        await ApplyCredentialsAsync(session, ct);
    }

    private async Task ApplyCredentialsAsync(TraderService session, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var st = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == session.UserId, ct);

        BybitRestClient? liveClient = null;
        BybitRestClient? demoClient = null;
        if (st?.ApiKeyEncrypted is { Length: > 0 } k
            && st.ApiSecretEncrypted is { Length: > 0 } sec
            && st.ApiEncryptionSalt is { Length: > 0 } salt)
        {
            try
            {
                liveClient = new BybitRestClient(options with
                {
                    ApiKey = crypto.Decrypt(k, salt),
                    ApiSecret = crypto.Decrypt(sec, salt),
                    Demo = false
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Не удалось расшифровать live-ключи пользователя {UserId}: {Message}", session.UserId, ex.Message);
            }
        }

        if (st?.DemoApiKeyEncrypted is { Length: > 0 } dk
            && st.DemoApiSecretEncrypted is { Length: > 0 } dsec
            && st.DemoApiEncryptionSalt is { Length: > 0 } dsalt)
        {
            try
            {
                demoClient = new BybitRestClient(options with
                {
                    ApiKey = crypto.Decrypt(dk, dsalt),
                    ApiSecret = crypto.Decrypt(dsec, dsalt),
                    Testnet = false,
                    Demo = true
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Не удалось расшифровать demo-ключи пользователя {UserId}: {Message}", session.UserId, ex.Message);
            }
        }

        session.Configure(
            liveClient,
            demoClient,
            st?.TradingMode ?? TradingMode.Paper,
            riskUsdt: st?.RiskPerTrade ?? options.RiskUsdt,
            prefsJson: st?.PrefsJson,
            scannerRunning: st?.IsScannerRunning ?? false);
    }

    public Task ProcessTickAsync(MarketTick tick, CancellationToken ct)
    {
        if (!_symbolUsers.TryGetValue(tick.Symbol, out var users) || users.IsEmpty)
            return Task.CompletedTask;

        var targets = users.Keys
            .Select(id => _sessions.TryGetValue(id, out var s) ? s : null)
            .Where(s => s is not null)
            .Select(s => s!)
            .ToList();
        if (targets.Count == 0) return Task.CompletedTask;

        return Task.WhenAll(targets.Select(async session =>
        {
            try
            {
                await session.ProcessTickAsync(tick, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning("Ошибка обработки тика {Symbol} у пользователя {UserId}: {Message}",
                    tick.Symbol, session.UserId, ex.Message);
            }
        }));
    }

    /// <summary>После рестарта поднимает сессии пользователей с открытыми live-сделками, чтобы позиции сразу сопровождались.</summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var withTrades = await db.Trades.AsNoTracking()
                .Where(t => t.ClosedAt == null && t.TradingMode != TradingMode.Paper)
                .Select(t => t.UserId).Distinct().ToListAsync(ct);
            var withScanner = await db.UserSettings.AsNoTracking()
                .Where(s => s.IsScannerRunning)
                .Select(s => s.UserId).ToListAsync(ct);
            var withPaper = await db.Trades.AsNoTracking()
                .Where(t => t.ClosedAt == null && t.TradingMode == TradingMode.Paper && t.StopLoss != null)
                .Select(t => t.UserId).Distinct().ToListAsync(ct);
            var ids = withTrades.Union(withScanner).Union(withPaper).ToList();
            foreach (var id in ids)
            {
                var session = await GetAsync(id, ct);
                await session.EnsureStateRestoredAsync(ct); // paper-позиции поднимаются сразу, до первого скана
            }
            if (ids.Count > 0)
                _logger.LogInformation("Прогрето сессий с открытыми live-позициями: {Count}", ids.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger.LogWarning("Не удалось прогреть сессии: {Message}", ex.Message);
        }
    }

    public async Task ScanAllAsync(CancellationToken ct)
    {
        var active = _sessions.Values.Where(s => s.NeedsAttention).ToList();
        if (active.Count == 0) return;

        await Task.WhenAll(active.Select(async session =>
        {
            try
            {
                // Без доступа новые входы запрещены, но уже открытые позиции продолжаем сопровождать.
                if (session.IsScannerActive && !await subscriptions.HasAccessAsync(session.UserId, ct))
                    session.IsScannerActive = false;
                // Тариф истёк: возвращаем бесплатные ограничения
                session.ApplyPlan(await subscriptions.HasPlusAsync(session.UserId, ct));
                await session.ScanAllSymbolsAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogError("Ошибка сканера пользователя {UserId}: {Message}", session.UserId, ex.Message);
            }
        }));
    }
}
