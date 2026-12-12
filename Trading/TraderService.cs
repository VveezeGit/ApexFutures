using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Exchange;
using ApexFutures.Models;
using ApexFutures.Quant;
using ApexFutures.Services;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Trading;

public sealed record SessionPrefs(
    bool IsAutoMode = true,
    bool UseMakerEntry = false,
    string TimeframePair = "15m + 5m",
    string MinRank = "A",
    decimal TargetRr = 2.0m,
    bool OrderBook = true,
    bool Rsi = true,
    string Mode = "ZScore",
    decimal ZEntry = 3.5m,
    decimal ZMax = 4.5m,
    int ZWindow = 48,
    decimal BtcMoveMax = 0.012m,
    decimal RegimeMaxPhi = 0m,
    decimal BtcTrendMax = 0m,
    bool BetaAdjust = false,
    decimal PartialCloseFraction = 0m,
    decimal PartialTakeProfitR = 0.75m,
    bool MoveStopToBeAfterPartial = true,
    bool AutoRiskMode = true,
    decimal RiskBudgetUsdt = 20m,
    decimal BaseRiskPct = 5m,
    DateTime? BudgetStartUtc = null,
    bool DailyLossLimitOn = false,
    bool ShortOnly = false);

public sealed record ZCandidate(string Symbol, double ZScore, double AbsZ, double ProgressPct);

public sealed class TraderService
{
    public const int MakerTimeoutSeconds = 25;
    public const int MaxSameDirectionPositions = 2;
    public const double DailyMaxLossR = -3.0;
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromSeconds(12);
    private TimeSpan PendingSignalTtl
    {
        get
        {
            var (_, low) = Timeframes.Split(TimeframePair);
            return TimeSpan.FromMinutes(Math.Clamp(Timeframes.Duration(low).TotalMinutes * 0.8, 3, 15));
        }
    }

    private readonly MarketDataCache _market;
    private readonly BybitOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TraderService> _logger;
    private readonly QuantScalpStrategy _strategy;
    private readonly ScannerLogService _scannerLog;

    private readonly ConcurrentDictionary<string, Position> _positions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, decimal> _lastPrice = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PendingSignalItem> _pendingSignals = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _lastScannedBarClose = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _symbolLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _riskLock = new();
    private DateOnly _currentDay = DateOnly.FromDateTime(DateTime.UtcNow);
    private int _tradesToday;
    private double _dailyPnlR;
    private int _consecutiveLosses;

    private BybitRestClient? _liveClient;
    private BybitRestClient? _demoClient;
    private BybitRestClient? _tradeClient;
    private DateTime _lastReconcileUtc = DateTime.MinValue;
    private int _reconciling;
    private int _needsLiveSync;
    private int _riskRestored;
    private readonly SemaphoreSlim _restoreLock = new(1, 1);

    /// <summary>Индекс «символ → пользователи с открытой позицией» ведёт реестр: вызывается при добавлении/удалении позиции.</summary>
    public Action<long, string, bool>? OnPositionIndexChanged { get; set; }

    private void AddPosition(Position pos)
    {
        _positions[pos.Symbol] = pos;
        OnPositionIndexChanged?.Invoke(UserId, pos.Symbol, true);
    }

    public IEnumerable<string> OpenPositionSymbols => _positions.Keys;

    public long UserId { get; }
    public TradingMode Mode { get; private set; } = TradingMode.Paper;
    public bool IsLive => Mode != TradingMode.Paper;
    public bool HasTradeClient => _tradeClient is not null;
    public bool HasLiveClient => _liveClient is not null;
    public bool HasDemoClient => _demoClient is not null;
    public bool IsScannerActive { get; set; }

    public string? PauseNote { get; private set; }
    public DateTime? LastScanUtc { get; private set; }
    public int LastScanSymbols { get; private set; }
    public double BestAbsZ { get; private set; }
    public IReadOnlyList<ZCandidate> TopCandidates { get; private set; } = [];
    public string? BestZSymbol { get; private set; }

    // Журнал сканера: только последние 5 строк (при работе 24/7 история не копится). Подряд идущие одинаковые строки не дублируются.
    // Параллельно пишется в общий серверный кольцевой буфер (страница «Логи сканера»).
    private const int ScanLogMax = 5;
    private readonly object _scanLogLock = new();
    private readonly List<(DateTime T, string Text)> _scanLog = new();

    private void ScanLogAdd(string text, ScannerLogCategory category = ScannerLogCategory.Scanner, string symbol = "")
    {
        lock (_scanLogLock)
        {
            if (_scanLog.Count > 0 && _scanLog[^1].Text == text) return;
            _scanLog.Add((DateTime.UtcNow, text));
            if (_scanLog.Count > ScanLogMax) _scanLog.RemoveAt(0);
        }
        try { _scannerLog.Add(category, symbol, text); } catch { }
    }

    public (DateTime T, string Text)[] ScanLogSnapshot()
    {
        lock (_scanLogLock) return _scanLog.ToArray();
    }

    public bool NeedsAttention => IsScannerActive || !_positions.IsEmpty || Volatile.Read(ref _needsLiveSync) == 1;
    public bool IsAutoMode { get; set; } = true;
    public bool UseMakerEntry { get; set; }
    public string TimeframePair { get; set; }
    public string MinRank { get; set; } = "A";
    public decimal TargetRr { get; set; }
    public decimal RiskUsdt { get; private set; }
    public bool AutoRiskMode { get; set; } = true;
    public decimal RiskBudgetUsdt { get; set; } = 20m;
    public decimal BaseRiskPct { get; set; } = 5m;
    public DateTime? BudgetStartUtc { get; set; }
    public bool DailyLossLimitOn { get; set; } = false;

    /// <summary>Размер 1R в USDT: в авто-режиме — доля бюджета, в ручном — фиксированный риск.</summary>
    public decimal BaseRiskForR => AutoRiskMode ? Math.Max(0.1m, RiskBudgetUsdt * BaseRiskPct / 100m) : (RiskUsdt > 0 ? RiskUsdt : 10m);

    /// <summary>Выключает сканер и сохраняет это в БД; снимает суточные блокировки при ручном запуске.</summary>
    public void OnScannerStartedByUser()
    {
        _symBlockedUntil.Clear();
        _symLossStreak.Clear();
    }

    /// <summary>Совокупный PnL текущего режима (Paper или Live/Demo) с момента начала бюджета.</summary>
    public async Task<decimal> GetBudgetPnlAsync(CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var paper = Mode == TradingMode.Paper;
            if (BudgetStartUtc is null)
            {
                // Старая история сделок не должна съедать новый бюджет: отсчёт начинается с первого обращения.
                BudgetStartUtc = DateTime.UtcNow;
                var st = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == UserId, ct);
                if (st is not null)
                {
                    st.PrefsJson = ToPrefsJson();
                    await db.SaveChangesAsync(ct);
                }
                return 0m;
            }
            var from = BudgetStartUtc.Value;
            var list = await db.Trades.AsNoTracking()
                .Where(t => t.UserId == UserId && t.IsPaper == paper && t.ClosedAt != null && t.ClosedAt >= from && t.Pnl != null)
                .Select(t => t.Pnl!.Value).ToListAsync(ct);
            return list.Sum();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("User {UserId}: не удалось посчитать PnL бюджета: {Msg}", UserId, ex.Message);
            return 0m;
        }
    }

    public void ResetBudget()
    {
        BudgetStartUtc = DateTime.UtcNow;
    }

    public void SetRiskUsdt(decimal value)
    {
        if (value > 0) RiskUsdt = value;
    }
    public ScalpFilterSettings Filters { get; set; }

    /// <summary>Лимит сделок в день по тарифу (null — подписка активна).</summary>
    public int? PlanDailyCap { get; set; }
    private int DayCap => PlanDailyCap is { } c ? Math.Min(c, _options.MaxTradesPerDay) : _options.MaxTradesPerDay;

    /// <summary>Бесплатный доступ (в т.ч. после окончания подписки): PAPER, только «Осторожная», лимит сделок в день.</summary>
    public void ApplyPlan(bool hasPlus)
    {
        PlanDailyCap = hasPlus ? null : SubscriptionService.FreeDailyTradeLimit;
        if (hasPlus) return;
        if (Mode != TradingMode.Paper) SetTradingMode(TradingMode.Paper);
        TimeframePair = "1h + 15m";
        MinRank = "S+";
        DailyLossLimitOn = false;
        Filters = Filters with
        {
            Mode = "ZScore", ZEntry = 3.5m, ZMax = 4.5m, ZWindow = 36, BtcMoveMax = 0.015m, RegimeMaxPhi = 0.70m,
            BtcTrendMax = 0.04m, UseOrderBook = true, UseRsi = true, MinRank = "S+", ShortOnly = false
        };
    }

    public event Action<long, Position>? OnPositionOpened;
    public event Action<long, Position>? OnPositionClosed;
    public event Action<long, PendingSignalItem>? OnSignalQueued;
    public event Action<long, string>? OnNotice;

    private readonly ConcurrentDictionary<string, int> _symLossStreak = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _symBlockedUntil = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _lastBarScanUtc;
    private bool _stallNotified;
    private string? _pauseNotified;
    public const int SymbolLossStreakLimit = 4;
    public IReadOnlyDictionary<string, DateTime> BlockedSymbols => _symBlockedUntil;

    private void Notice(string text)
    {
        try { OnNotice?.Invoke(UserId, text); } catch { }
    }

    public TraderService(
        long userId,
        MarketDataCache market,
        BybitOptions options,
        IServiceScopeFactory scopeFactory,
        ILogger<TraderService> logger,
        ScannerLogService scannerLog)
    {
        UserId = userId;
        _market = market;
        _options = options;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _scannerLog = scannerLog;

        _strategy = new QuantScalpStrategy(options.MaxTradesPerDay);
        TimeframePair = Timeframes.IsAllowed(options.TimeframePair) ? options.TimeframePair : Timeframes.DefaultPair;
        TargetRr = options.RiskRewardRatio > 0 ? options.RiskRewardRatio : 2.0m;
        RiskUsdt = options.RiskUsdt > 0 ? options.RiskUsdt : 10m;
        Filters = new ScalpFilterSettings(RiskRewardRatio: TargetRr, MinRank: MinRank);
    }

    public void Configure(
        BybitRestClient? liveClient,
        BybitRestClient? demoClient,
        TradingMode mode,
        decimal riskUsdt,
        string? prefsJson = null,
        bool scannerRunning = false)
    {
        // Атомарная подмена + отложенное освобождение: другой поток может прямо сейчас выполнять HTTP-запрос старым клиентом.
        var oldLive = Interlocked.Exchange(ref _liveClient, liveClient);
        if (oldLive is not null && !ReferenceEquals(oldLive, liveClient))
            DisposeClientLater(oldLive);

        var oldDemo = Interlocked.Exchange(ref _demoClient, demoClient);
        if (oldDemo is not null && !ReferenceEquals(oldDemo, demoClient))
            DisposeClientLater(oldDemo);

        RiskUsdt = riskUsdt > 0 ? riskUsdt : _options.RiskUsdt;
        if (!string.IsNullOrWhiteSpace(prefsJson))
            ApplyPrefsJson(prefsJson);

        IsScannerActive = scannerRunning;
        SetTradingMode(mode);
    }

    private static void DisposeClientLater(BybitRestClient client)
    {
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(60)); } catch { }
            try { client.Dispose(); } catch { }
        });
    }

    public void SetTradingMode(TradingMode requested)
    {
        var next = requested;
        if (next == TradingMode.Live && (!_options.TradingEnabled || _liveClient is null))
            next = TradingMode.Paper;
        else if (next == TradingMode.Demo && (!_options.TradingEnabled || _demoClient is null))
            next = TradingMode.Paper;

        var switchedToExchange = next != TradingMode.Paper && Mode != next;
        Mode = next;
        _tradeClient = next switch
        {
            TradingMode.Live => _liveClient,
            TradingMode.Demo => _demoClient,
            _ => null
        };

        if (switchedToExchange || (next != TradingMode.Paper && _positions.IsEmpty))
        {
            Interlocked.Exchange(ref _riskRestored, 0);
            Interlocked.Exchange(ref _needsLiveSync, 1);
        }
        else if (next == TradingMode.Paper)
        {
            Interlocked.Exchange(ref _riskRestored, 0);
        }
    }

    public async Task PersistScannerStateAsync(bool running, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var st = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == UserId, ct);
            if (st is not null && st.IsScannerRunning != running)
            {
                st.IsScannerRunning = running;
                await db.SaveChangesAsync(ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("User {UserId}: не удалось сохранить состояние сканера: {Msg}", UserId, ex.Message);
        }
    }

    public string ToPrefsJson() => JsonSerializer.Serialize(new SessionPrefs(
        IsAutoMode: IsAutoMode,
        UseMakerEntry: UseMakerEntry,
        TimeframePair: TimeframePair,
        MinRank: MinRank,
        TargetRr: TargetRr,
        OrderBook: Filters.UseOrderBook,
        Rsi: Filters.UseRsi,
        Mode: Filters.Mode,
        ZEntry: Filters.ZEntry,
        ZMax: Filters.ZMax,
        ZWindow: Filters.ZWindow,
        BtcMoveMax: Filters.BtcMoveMax,
        RegimeMaxPhi: Filters.RegimeMaxPhi,
        BtcTrendMax: Filters.BtcTrendMax,
        BetaAdjust: Filters.BetaAdjust,
        PartialCloseFraction: Filters.PartialCloseFraction,
        PartialTakeProfitR: Filters.PartialTakeProfitR,
        MoveStopToBeAfterPartial: Filters.MoveStopToBeAfterPartial,
        AutoRiskMode: AutoRiskMode,
        RiskBudgetUsdt: RiskBudgetUsdt,
        BaseRiskPct: BaseRiskPct,
        BudgetStartUtc: BudgetStartUtc,
        DailyLossLimitOn: DailyLossLimitOn,
        ShortOnly: Filters.ShortOnly));

    public void ApplyPrefsJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return;
        try
        {
            var p = JsonSerializer.Deserialize<SessionPrefs>(json);
            if (p is null) return;

            IsAutoMode = p.IsAutoMode;
            UseMakerEntry = p.UseMakerEntry;
            if (!string.IsNullOrWhiteSpace(p.TimeframePair) && Timeframes.IsAllowed(p.TimeframePair))
                TimeframePair = p.TimeframePair;
            if (!string.IsNullOrWhiteSpace(p.MinRank))
                MinRank = p.MinRank.Trim().ToUpperInvariant();
            if (p.TargetRr is > 0 and <= 10)
                TargetRr = p.TargetRr;

            AutoRiskMode = p.AutoRiskMode;
            if (p.RiskBudgetUsdt is >= 1m and <= 1_000_000m) RiskBudgetUsdt = p.RiskBudgetUsdt;
            if (p.BaseRiskPct is >= 0.5m and <= 25m) BaseRiskPct = p.BaseRiskPct;
            BudgetStartUtc = p.BudgetStartUtc;
            DailyLossLimitOn = p.DailyLossLimitOn;

            Filters = Filters with
            {
                UseOrderBook = p.OrderBook,
                UseRsi = p.Rsi,
                Mode = string.IsNullOrWhiteSpace(p.Mode) ? Filters.Mode : p.Mode,
                ZEntry = p.ZEntry is >= 1.5m and <= 4m ? p.ZEntry : Filters.ZEntry,
                ZMax = p.ZMax is >= 3m and <= 7m && p.ZMax > p.ZEntry ? p.ZMax : Filters.ZMax,
                ZWindow = p.ZWindow is >= QuantScalpStrategy.ZWindowMin and <= QuantScalpStrategy.ZWindowMax ? p.ZWindow : Filters.ZWindow,
                BtcMoveMax = p.BtcMoveMax is >= 0.003m and <= 0.05m ? p.BtcMoveMax : Filters.BtcMoveMax,
                RegimeMaxPhi = p.RegimeMaxPhi is >= 0m and <= 0.99m ? p.RegimeMaxPhi : Filters.RegimeMaxPhi,
                BtcTrendMax = p.BtcTrendMax is >= 0m and <= 0.2m ? p.BtcTrendMax : Filters.BtcTrendMax,
                BetaAdjust = p.BetaAdjust,
                ShortOnly = p.ShortOnly,
                PartialCloseFraction = p.PartialCloseFraction is >= 0m and <= 0.9m ? p.PartialCloseFraction : Filters.PartialCloseFraction,
                PartialTakeProfitR = p.PartialTakeProfitR is >= 0.5m and <= 5m ? p.PartialTakeProfitR : Filters.PartialTakeProfitR,
                MoveStopToBeAfterPartial = p.MoveStopToBeAfterPartial,
                RiskRewardRatio = TargetRr,
                MinRank = MinRank
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning("User {UserId}: не удалось прочитать PrefsJson: {Message}", UserId, ex.Message);
        }
    }
    /// <summary>Тестовый сигнал PAPER: проходит стандартный пайплайн (авто-вход или очередь с кнопкой в Telegram).</summary>
    public async Task<(bool Ok, string Message)> TriggerTestPaperSignalAsync(CancellationToken ct)
    {
        if (Mode != TradingMode.Paper)
            return (false, "Доступно только в режиме PAPER");
        await EnsureStateRestoredAsync(ct);

        var symbol = _options.Symbols.FirstOrDefault(x =>
            !x.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase) && !_positions.ContainsKey(x));
        if (symbol is null)
            return (false, "Нет свободной пары для теста");

        var price = GetLastPrice(symbol);
        if (price <= 0)
        {
            try { price = await _market.Rest.GetLastPriceAsync(symbol, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return (false, "Не удалось получить цену: " + ex.Message); }
        }
        if (price <= 0) return (false, "Нет цены по " + symbol);

        var stopDist = price * 0.012m;
        var rr = TargetRr > 0 ? TargetRr : 1.2m;
        var rank = new[] { "A", "S", "S+" }[Random.Shared.Next(3)];
        var score = rank switch { "S+" => 78, "S" => 68, _ => 58 };
        var signal = new TradingSignal(symbol, "Buy", price, price - stopDist, price + stopDist * rr, score, rank,
            "Z-Score Long [TEST] · Z=-2.65", DateTime.UtcNow);

        ScanLogAdd($"🧪 Тестовый сигнал {symbol}, ранг {rank}", ScannerLogCategory.Action, symbol);
        if (IsAutoMode)
        {
            var opened = await OpenPositionFromSignalAsync(signal, ct);
            return opened
                ? (true, $"Тестовая позиция {symbol} открыта (ранг {rank})")
                : (false, "Не удалось открыть тестовую позицию (лимиты/бюджет риска)");
        }

        var item = new PendingSignalItem(Guid.NewGuid().ToString("N")[..12], signal, DateTime.UtcNow);
        _pendingSignals[item.Id] = item;
        OnSignalQueued?.Invoke(UserId, item);
        return (true, $"Тестовый сигнал {symbol} (ранг {rank}) отправлен в очередь");
    }

    public IReadOnlyDictionary<string, Position> GetOpenPositions() => _positions;

    public decimal GetLastPrice(string symbol) => _lastPrice.TryGetValue(symbol, out var p) ? p : 0m;

    public PendingSignalItem? GetLatestPendingSignal()
    {
        CleanupExpiredSignals();
        return _pendingSignals.Values.OrderByDescending(x => x.QueuedAt).FirstOrDefault();
    }

    public void SkipPendingSignal(string id) => _pendingSignals.TryRemove(id, out _);

    public async Task<(bool Ok, string Message)> AcceptPendingSignalAsync(string id, CancellationToken ct)
    {
        await EnsureStateRestoredAsync(ct);
        CleanupExpiredSignals();
        if (!_pendingSignals.TryRemove(id, out var item))
            return (false, "Сигнал устарел или уже обработан");

        if (_positions.ContainsKey(item.Signal.Symbol))
            return (false, $"По {item.Signal.Symbol} уже есть открытая позиция");

        var opened = await OpenPositionFromSignalAsync(item.Signal, ct);
        ScanLogAdd(opened
            ? $"✅ {item.Signal.Symbol} {item.Signal.Side}: позиция открыта по принятому сигналу"
            : $"⚠️ {item.Signal.Symbol}: принятый сигнал не привёл к открытию позиции (лимиты/баланс)",
            opened ? ScannerLogCategory.Action : ScannerLogCategory.Error, item.Signal.Symbol);
        return opened
            ? (true, $"Ордер по {item.Signal.Symbol} ({item.Signal.Side}) исполнен")
            : (false, $"Не удалось открыть позицию по {item.Signal.Symbol} (проверьте лимиты/баланс)");
    }

    public async Task ProcessTickAsync(MarketTick tick, CancellationToken ct)
    {
        if (tick.Price <= 0) return;
        _lastPrice[tick.Symbol] = tick.Price;

        if (!_positions.TryGetValue(tick.Symbol, out var pos))
            return;

        var symLock = _symbolLocks.GetOrAdd(tick.Symbol, _ => new SemaphoreSlim(1, 1));
        // Не выбрасываем тик молча, если сканер/другой тик держит семафор: ждём недолго (paper — дольше, SL/TP считаются только по тикам).
        if (!await symLock.WaitAsync(pos.IsPaper ? 250 : 50, ct))
            return;

        try
        {
            if (!_positions.TryGetValue(tick.Symbol, out pos))
                return;

            var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
            var price = tick.Price;
            var riskDist = pos.InitialRiskDistance > 0 ? pos.InitialRiskDistance : Math.Abs(pos.EntryPrice - pos.StopLoss);
            if (riskDist <= 0) return;

            var currentR = buy ? (price - pos.EntryPrice) / riskDist : (pos.EntryPrice - price) / riskDist;

            if (!pos.PartialTaken && Filters.PartialCloseFraction > 0)
            {
                // Уровень частичной фиксации не может лежать за тейком: в режиме ZScore R:R ограничен сверху (1.2),
                // и при PartialTakeProfitR выше цели позиция закрывалась бы по TP, не дойдя до фикса.
                // Clamp: не выше 75% пути к TP — остатку остаётся запас на дойдение до цели.
                var posRr = pos.InitialRiskDistance > 0
                    ? Math.Abs(pos.TakeProfit - pos.EntryPrice) / pos.InitialRiskDistance
                    : 99m;
                var triggerR = Math.Min(Filters.PartialTakeProfitR, posRr * 0.75m);
                if (currentR >= triggerR)
                    await ExecutePartialTakeProfitAsync(pos, price, ct);
            }

            if (Filters.MoveStopToBeAfterPartial)
            {
                await UpdateAdaptiveStopLossAsync(pos, price, currentR, riskDist, ct);
            }

            var hitSl = buy ? price <= pos.StopLoss : price >= pos.StopLoss;
            var hitTp = buy ? price >= pos.TakeProfit : price <= pos.TakeProfit;

            if (hitSl || hitTp)
            {
                if (pos.IsPaper)
                {
                    var exitPrice = hitSl ? pos.StopLoss : pos.TakeProfit;
                    var closeReason = hitSl ? (pos.PartialTaken ? "BE/Stop" : "StopLoss") : "TakeProfit";
                    await FinalizeCloseAsync(pos, exitPrice, closeReason, sendExchangeOrder: false, ct);
                }
                else
                {
                    _lastReconcileUtc = DateTime.MinValue;
                }
            }
        }
        finally
        {
            symLock.Release();
        }
    }

    public async Task ScanAllSymbolsAsync(CancellationToken ct)
    {
        await EnsureStateRestoredAsync(ct);
        CleanupExpiredSignals();

        if (IsLive && _tradeClient is not null)
        {
            var forceSync = Interlocked.Exchange(ref _needsLiveSync, 0) == 1;
            if (forceSync || DateTime.UtcNow - _lastReconcileUtc >= ReconcileInterval)
            {
                await ReconcileLivePositionsAsync(forceSync, ct);
            }
        }

        await ManageOpenPositionsAsync(ct);

        if (!IsScannerActive) return;

        RollDayIfNeeded();
        if (!CanOpenNewTrade(out var pauseReason))
        {
            // Не выключаем сканер насовсем: лимиты сбрасываются в 00:00 UTC, и сканирование продолжится само.
            if (pauseReason is not null && PauseNote != pauseReason)
                _logger.LogWarning("User {UserId}: новые входы на паузе до следующего дня — {Reason}", UserId, pauseReason);
            PauseNote = pauseReason ?? $"Лимит сделок в день ({DayCap}) исчерпан — пауза до 00:00 UTC";
            ScanLogAdd("⏸ Пауза входов: " + PauseNote);
            if (_pauseNotified != PauseNote)
            {
                _pauseNotified = PauseNote;
                Notice("⏸ Сканер на паузе: " + PauseNote);
            }
            return;
        }

        PauseNote = null;
        _pauseNotified = null;
        LastScanUtc = DateTime.UtcNow;
        _lastBarScanUtc ??= DateTime.UtcNow;
        if (!_stallNotified && DateTime.UtcNow - _lastBarScanUtc.Value > TimeSpan.FromMinutes(30))
        {
            _stallNotified = true;
            Notice("⚠️ Сканер не обработал ни одной новой свечи уже 30+ минут. Возможна проблема с данными биржи — проверьте терминал.");
            ScanLogAdd("⚠️ Сканер не обработал ни одной новой свечи уже 30+ минут — возможна проблема с данными биржи", ScannerLogCategory.Error, "");
        }
        var scannedNow = 0;
        double bestZ = 0; string? bestZSym = null;
        var cands = new List<ZCandidate>();
        var (_, lowerTf) = Timeframes.Split(TimeframePair);
        var ltfBybit = Timeframes.ToBybit(lowerTf);
        var ltfDur = Timeframes.Duration(lowerTf);
        var ltfTtl = TimeSpan.FromSeconds(Math.Clamp(ltfDur.TotalSeconds / 6, 5, 45));

        foreach (var symbol in _options.Symbols)
        {
            if (ct.IsCancellationRequested || !IsScannerActive) break;
            if (_positions.ContainsKey(symbol)) continue; // не держим семафор символа с открытой позицией — он нужен тикам
            var symLock = _symbolLocks.GetOrAdd(symbol, _ => new SemaphoreSlim(1, 1));
            await symLock.WaitAsync(ct);
            try
            {
                var ltf = await _market.GetCandlesAsync(symbol, ltfBybit, QuantScalpStrategy.LtfWindow + 5, ltfTtl, ct);
                if (ltf.Length < QuantScalpStrategy.MinLtfCandles + 1) continue;
                if (_positions.ContainsKey(symbol)) continue;
                if (_symBlockedUntil.TryGetValue(symbol, out var blockedUntil))
                {
                    if (DateTime.UtcNow < blockedUntil) continue;
                    _symBlockedUntil.TryRemove(symbol, out _);
                    _symLossStreak[symbol] = 0;
                }

                var lastClosedCandle = ltf[^2];
                var barCloseUtc = lastClosedCandle.Timestamp + ltfDur;
                if (_lastScannedBarClose.TryGetValue(symbol, out var prevScanned) && prevScanned >= barCloseUtc)
                    continue;

                if (IsNearFundingClearing(DateTime.UtcNow))
                {
                    ScanLogAdd("⏳ Окно клиринга фандинга: новые входы временно не открываются");
                    continue;
                }
                if (!CanOpenNewTrade(out _))
                    break;

                var book = Filters.UseOrderBook
                    ? await _market.GetOrderBookAsync(symbol, 25, TimeSpan.FromSeconds(3), ct)
                    : null;

                var effectiveCfg = Filters with { RiskRewardRatio = TargetRr, MinRank = MinRank };
                Candle[]? btcCandles = null;
                var zSym = double.NaN;
                if (string.Equals(effectiveCfg.Mode, "ZScore", StringComparison.OrdinalIgnoreCase))
                {
                    if (symbol.Equals("BTCUSDT", StringComparison.OrdinalIgnoreCase)) continue;
                    btcCandles = await _market.GetCandlesAsync("BTCUSDT", ltfBybit, QuantScalpStrategy.LtfWindow + 5, ltfTtl, ct);
                    if (btcCandles.Length < 3) continue;
                    // Если кэш BTC отстал на свечу — принудительно обновляем, иначе Z-Score молча вернёт null.
                    if (btcCandles[^1].Timestamp < ltf[^1].Timestamp)
                    {
                        btcCandles = await _market.GetCandlesAsync("BTCUSDT", ltfBybit, QuantScalpStrategy.LtfWindow + 5, TimeSpan.Zero, ct);
                        if (btcCandles.Length < 3 || btcCandles[^1].Timestamp < ltf[^1].Timestamp) continue; // повторим на следующем тике
                    }
                    if (QuantScalpStrategy.TryGetCurrentZScore(ltf.AsSpan(0, ltf.Length - 1), btcCandles.AsSpan(0, btcCandles.Length - 1), out var zDiag, Filters.ZWindow, Filters.BetaAdjust))
                    {
                        zSym = zDiag;
                        var entryZ = (double)Filters.ZEntry;
                        var progress = entryZ > 0 ? Math.Min(100.0, Math.Round(Math.Abs(zDiag) / entryZ * 100.0, 0)) : 0.0;
                        cands.Add(new ZCandidate(symbol, Math.Round(zDiag, 2), Math.Round(Math.Abs(zDiag), 2), progress));
                        if (Math.Abs(zDiag) > Math.Abs(bestZ)) { bestZ = zDiag; bestZSym = symbol; }
                    }
                }
                _lastScannedBarClose[symbol] = barCloseUtc;
                scannedNow++;

                decimal? fundingRate = null;
                try { fundingRate = await _market.GetFundingRateAsync(symbol, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { ScanLogAdd($"⚠️ {symbol}: фандинг недоступен — {ex.Message}", ScannerLogCategory.Error, symbol); }

                var signal = _strategy.Analyze(
                    symbol,
                    ltf.AsSpan(0, ltf.Length - 1),
                    book,
                    effectiveCfg,
                    ignoreDailyCap: true,
                    lastBarIsForming: false,
                    nowUtc: DateTime.UtcNow,
                    useMakerEntry: UseMakerEntry,
                    btcLtf: btcCandles is null ? default : btcCandles.AsSpan(0, btcCandles.Length - 1),
                    fundingRate: fundingRate);

                if (signal is null)
                {
                    // Z дошёл до порога входа, но сетап не прошёл: разворот свечи, режим BTC, стоп/комиссии или ранг.
                    if (!double.IsNaN(zSym) && Math.Abs(zSym) >= (double)Filters.ZEntry)
                        ScanLogAdd($"❌ {symbol}: |Z|={Math.Abs(zSym):F2} достиг порога, но вход отклонён фильтрами (разворот, режим BTC, стоп/комиссии или ранг ниже {MinRank})", ScannerLogCategory.Scanner, symbol);
                    continue;
                }

                var sideName = string.Equals(signal.Side, "Buy", StringComparison.OrdinalIgnoreCase) ? "Long" : "Short";
                ScanLogAdd($"🎯 Сигнал {symbol} {sideName}, ранг {signal.Rank} (score {signal.Confidence})", ScannerLogCategory.Action, symbol);

                if (_options.UseCorrelationGuard)
                {
                    var sameDirCount = _positions.Values.Count(p => string.Equals(p.Side, signal.Side, StringComparison.OrdinalIgnoreCase));
                    if (sameDirCount >= MaxSameDirectionPositions)
                    {
                        ScanLogAdd($"❌ {symbol} {sideName}: отклонён, уже {sameDirCount} поз. в эту сторону (лимит {MaxSameDirectionPositions})", ScannerLogCategory.Scanner, symbol);
                        continue;
                    }
                }

                if (IsAutoMode)
                {
                    ScanLogAdd($"📤 {symbol} {sideName}: выставляю {(UseMakerEntry ? "лимитный ордер (maker)" : "рыночный ордер")}", ScannerLogCategory.Action, symbol);
                    var openedNow = await OpenPositionFromSignalAsync(signal, ct);
                    if (openedNow)
                        ScanLogAdd($"✅ {symbol} {sideName}: позиция открыта", ScannerLogCategory.Action, symbol);
                    else
                        ScanLogAdd($"⚠️ {symbol} {sideName}: ордер не исполнен или отклонён", ScannerLogCategory.Error, symbol);
                }
                else
                {
                    ScanLogAdd($"📨 {symbol} {sideName}: сигнал ждёт подтверждения", ScannerLogCategory.Action, symbol);
                    var item = new PendingSignalItem(Guid.NewGuid().ToString("N")[..12], signal, DateTime.UtcNow);
                    _pendingSignals[item.Id] = item;
                    OnSignalQueued?.Invoke(UserId, item);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("User {UserId}: ошибка анализа {Symbol}: {Message}", UserId, symbol, ex.Message);
                ScanLogAdd($"❌ {symbol}: ошибка анализа — {ex.Message}", ScannerLogCategory.Error, symbol);
            }
            finally
            {
                symLock.Release();
            }
        }

        if (scannedNow > 0)
        {
            ScanLogAdd($"🔍 Свеча {DateTime.UtcNow:HH:mm}: проверено пар {scannedNow}"
                + (bestZSym is not null ? $", ближе всех {bestZSym} |Z|={Math.Abs(bestZ):F2} (порог {Filters.ZEntry})" : "")
                + (cands.Count > 1 ? " · топ-3: " + string.Join(", ", cands.OrderByDescending(c => c.AbsZ).Take(3).Select(c => $"{c.Symbol} {c.ZScore:+0.00;-0.00} ({c.ProgressPct:F0}%)")) : ""));
        }
        else if (IsScannerActive)
        {
            var nowU = DateTime.UtcNow;
            var nextBar = new DateTime((nowU.Ticks / ltfDur.Ticks + 1) * ltfDur.Ticks, DateTimeKind.Utc);
            ScanLogAdd($"⏱ Ждёт закрытия свечи {lowerTf}, следующая в {nextBar:HH:mm} UTC");
        }

        if (scannedNow > 0)
        {
            _lastBarScanUtc = DateTime.UtcNow;
            _stallNotified = false;
            LastScanSymbols = scannedNow;
            BestAbsZ = Math.Abs(bestZ);
            BestZSymbol = bestZSym;
            TopCandidates = cands.OrderByDescending(c => c.AbsZ).Take(3).ToList();
        }
    }

    // ---------------- Восстановление состояния и сопровождение позиций ----------------

    private sealed record RestoreMeta(DateTime OpenedAt, bool PartialTaken, decimal? InitialRisk, string? Rank, string? Reason, int? Confidence);

    public async Task EnsureStateRestoredAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _riskRestored) == 1) return;
        await _restoreLock.WaitAsync(ct);
        try
        {
            if (_riskRestored == 1) return;

            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var dayStart = DateTime.UtcNow.Date;
            var currentMode = Mode;

            if (currentMode == TradingMode.Paper)
            {
                var stale = await db.Trades
                    .Where(t => t.UserId == UserId && t.TradingMode == TradingMode.Paper && t.ClosedAt == null)
                    .ToListAsync(ct);
                var changed = false;
                foreach (var t in stale)
                {
                    if (_positions.ContainsKey(t.Symbol)) continue;

                    // Если параметры позиции сохранены — продолжаем её сопровождение, а не закрываем.
                    if (t.StopLoss is > 0 && t.TakeProfit is > 0 && t.Entry > 0 && t.Qty > 0)
                    {
                        var opened = t.OpenedAt;
                        var partialTaken = await db.Trades.AsNoTracking().AnyAsync(x =>
                            x.UserId == UserId && x.Symbol == t.Symbol && x.TradingMode == TradingMode.Paper
                            && x.OpenedAt == opened && x.ClosedAt != null && x.Reason.Contains("[Partial"), ct);
                        AddPosition(new Position
                        {
                            OrderId = $"paper-restored-{t.Id}",
                            Symbol = t.Symbol,
                            Side = t.Side,
                            Quantity = t.Qty,
                            EntryPrice = t.Entry,
                            StopLoss = t.StopLoss.Value,
                            TakeProfit = t.TakeProfit.Value,
                            Rank = t.Rank ?? "A",
                            Reason = t.Reason,
                            Confidence = t.Confidence ?? 60,
                            OpenedAt = t.OpenedAt,
                            IsPaper = true,
                            InitialRiskDistance = t.InitialRisk is > 0 ? t.InitialRisk.Value : Math.Abs(t.Entry - t.StopLoss.Value),
                            PartialTaken = partialTaken
                        });
                        _logger.LogInformation("User {UserId}: восстановлена paper-позиция {Symbol} после перезапуска", UserId, t.Symbol);
                        continue;
                    }

                    t.Exit = t.Entry;
                    t.Pnl = 0m;
                    t.ClosedAt = DateTime.UtcNow;
                    t.Reason = TruncateReason(t.Reason + " · прервана перезапуском");
                    changed = true;
                }
                if (changed) await db.SaveChangesAsync(ct);
            }

            var openedToday = await db.Trades.AsNoTracking().CountAsync(t =>
                t.UserId == UserId && t.TradingMode == currentMode && t.OpenedAt >= dayStart && !t.Reason.Contains("[Partial"), ct);

            var closedToday = await db.Trades.AsNoTracking()
                .Where(t => t.UserId == UserId && t.TradingMode == currentMode && t.ClosedAt != null && t.ClosedAt >= dayStart)
                .ToListAsync(ct);
            var pnlToday = closedToday.Sum(t => t.Pnl ?? 0m);

            var finals = await db.Trades.AsNoTracking()
                .Where(t => t.UserId == UserId && t.TradingMode == currentMode && t.ClosedAt != null && !t.Reason.Contains("[Partial"))
                .OrderByDescending(t => t.ClosedAt)
                .Take(20)
                .ToListAsync(ct);
            var streak = 0;
            foreach (var t in finals)
            {
                var p = t.Pnl ?? 0m;
                if (p < 0) streak++;
                else if (p > 0) break;
            }

            var risk = BaseRiskForR;
            lock (_riskLock)
            {
                _currentDay = DateOnly.FromDateTime(DateTime.UtcNow);
                _tradesToday = openedToday;
                _dailyPnlR = (double)(pnlToday / risk);
                _consecutiveLosses = streak;
            }

            Volatile.Write(ref _riskRestored, 1);
            _logger.LogInformation("User {UserId} [{Mode}]: риск-состояние восстановлено (сделок сегодня {Trades}, {Pnl:F1}R, серия убытков {Streak})",
                UserId, currentMode, openedToday, _dailyPnlR, streak);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "User {UserId}: не удалось восстановить риск-состояние из БД", UserId);
        }
        finally
        {
            _restoreLock.Release();
        }
    }

    private async Task<RestoreMeta?> LoadRestoreMetaAsync(string symbol, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var open = await db.Trades.AsNoTracking()
                .Where(t => t.UserId == UserId && t.Symbol == symbol && t.TradingMode == Mode && t.ClosedAt == null)
                .OrderByDescending(t => t.OpenedAt)
                .FirstOrDefaultAsync(ct);
            if (open is null) return null;

            var partial = await db.Trades.AsNoTracking().AnyAsync(t =>
                t.UserId == UserId && t.Symbol == symbol && t.TradingMode == Mode
                && t.OpenedAt == open.OpenedAt && t.ClosedAt != null && t.Reason.Contains("[Partial"), ct);
            return new RestoreMeta(open.OpenedAt, partial, open.InitialRisk, open.Rank, open.Reason, open.Confidence);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "User {UserId}: ошибка чтения записи сделки {Symbol} для восстановления", UserId, symbol);
            return null;
        }
    }

    private async Task ManageOpenPositionsAsync(CancellationToken ct)
    {
        if (_positions.IsEmpty) return;

        var (_, lowerTf) = Timeframes.Split(TimeframePair);
        var ltfBybit = Timeframes.ToBybit(lowerTf);
        var ltfDur = Timeframes.Duration(lowerTf);
        var ltfTtl = TimeSpan.FromSeconds(Math.Clamp(ltfDur.TotalSeconds / 6, 5, 45));

        Candle[]? btcLtf = null;
        if (_positions.Values.Any(p => p.Reason.Contains("Z-Score", StringComparison.OrdinalIgnoreCase)))
        {
            btcLtf = await _market.GetCandlesAsync("BTCUSDT", ltfBybit, QuantScalpStrategy.LtfWindow + 5, ltfTtl, ct);
        }

        foreach (var symbol in _positions.Keys.ToList())
        {
            if (ct.IsCancellationRequested) break;
            var symLock = _symbolLocks.GetOrAdd(symbol, _ => new SemaphoreSlim(1, 1));
            await symLock.WaitAsync(ct);
            try
            {
                if (!_positions.TryGetValue(symbol, out var pos)) continue;
                var ltf = await _market.GetCandlesAsync(symbol, ltfBybit, QuantScalpStrategy.LtfWindow + 5, ltfTtl, ct);
                if (ltf.Length < 2) continue;

                if (pos.Reason.Contains("Z-Score", StringComparison.OrdinalIgnoreCase) && btcLtf is { Length: > 2 })
                {
                    var closedLtf = ltf.AsSpan(0, ltf.Length - 1);
                    var closedBtc = btcLtf.AsSpan(0, btcLtf.Length - 1);
                    if (QuantScalpStrategy.TryGetCurrentZScore(closedLtf, closedBtc, out var zNow, Filters.ZWindow, Filters.BetaAdjust, pos.Beta))
                    {
                        var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
                        if (buy ? zNow >= -QuantScalpStrategy.ZSoftExit : zNow <= QuantScalpStrategy.ZSoftExit)
                        {
                            await CloseLockedAsync(pos, $"ZScore MeanRevert (Z={zNow:F2})", ct);
                            continue;
                        }
                        if (buy ? zNow <= -QuantScalpStrategy.ZBreakLevel(Filters.ZMax) : zNow >= QuantScalpStrategy.ZBreakLevel(Filters.ZMax))
                        {
                            await CloseLockedAsync(pos, $"ZScore Break (Z={zNow:F2})", ct);
                            continue;
                        }
                    }
                }

                await CheckTimeStopAsync(pos, ltf, ltfDur, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("User {UserId}: ошибка сопровождения {Symbol}: {Message}", UserId, symbol, ex.Message);
            }
            finally
            {
                symLock.Release();
            }
        }
    }

    private async Task CloseLockedAsync(Position pos, string reason, CancellationToken ct)
    {
        var exitPrice = GetLastPrice(pos.Symbol);
        if (exitPrice <= 0)
        {
            try { exitPrice = await _market.Rest.GetLastPriceAsync(pos.Symbol, ct); }
            catch { exitPrice = pos.EntryPrice; }
        }
        await FinalizeCloseAsync(pos, exitPrice, reason, sendExchangeOrder: !pos.IsPaper, ct);
    }
    private async Task<bool> OpenPositionFromSignalAsync(TradingSignal signal, CancellationToken ct)
    {
        if (!TryReserveTradeSlot())
        {
            ScanLogAdd($"❌ {signal.Symbol}: вход пропущен — дневной лимит сделок или дневной лимит убытка", ScannerLogCategory.Error, signal.Symbol);
            return false;
        }
        var reserved = true;
        try
        {
            var spec = await _market.Rest.GetInstrumentSpecAsync(signal.Symbol, ct);
            var buy = string.Equals(signal.Side, "Buy", StringComparison.OrdinalIgnoreCase);
            var entryTarget = spec.RoundPrice(signal.EntryPrice);
            var sl = spec.RoundPrice(signal.StopLoss);
            var tp = spec.RoundPrice(signal.TakeProfit);
            if (buy ? entryTarget <= sl || tp <= entryTarget : entryTarget >= sl || tp >= entryTarget)
            {
                ScanLogAdd($"❌ {signal.Symbol}: уровни SL/TP не согласованы с входом после округления тиксэйза — вход пропущен", ScannerLogCategory.Error, signal.Symbol);
                return false;
            }

            var effectiveRiskUsdt = await GetEffectiveRiskUsdtAsync(signal.Side, signal.Rank, ct);
            if (effectiveRiskUsdt <= 0m)
                return false;
            var rawQty = TradingCosts.CalcQty(effectiveRiskUsdt, entryTarget, sl, UseMakerEntry);
            var qty = spec.FloorQty(rawQty);
            if (qty <= 0)
            {
                ScanLogAdd($"❌ {signal.Symbol}: расчётный объём меньше минимального лота (шаг {spec.QtyStep}, минимум {spec.MinOrderQty}) — вход пропущен", ScannerLogCategory.Error, signal.Symbol);
                return false;
            }

            var tradeMode = Mode;
            var isPaper = tradeMode == TradingMode.Paper || _tradeClient is null;
            if (!isPaper)
            {
                try
                {
                    var leverage = await _tradeClient!.GetSymbolLeverageAsync(signal.Symbol, ct);
                    var available = await _tradeClient.GetAvailableBalanceAsync(ct);
                    var maxQty = spec.FloorQty(available * 0.90m * leverage / entryTarget);
                    if (maxQty <= 0)
                    {
                        _logger.LogWarning("User {UserId} [{Mode}]: нет свободной маржи для {Symbol} (доступно {Avail:F2} USDT, плечо x{Lev})",
                            UserId, tradeMode, signal.Symbol, available, leverage);
                        ScanLogAdd($"❌ {signal.Symbol}: недостаточно свободной маржи (доступно {available:F2} USDT) — вход пропущен", ScannerLogCategory.Error, signal.Symbol);
                        return false;
                    }
                    if (qty > maxQty)
                    {
                        _logger.LogWarning("User {UserId} [{Mode}]: объём {Symbol} урезан по марже {Qty} → {Max}", UserId, tradeMode, signal.Symbol, qty, maxQty);
                        qty = maxQty;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning("User {UserId} [{Mode}]: не удалось проверить маржу {Symbol}: {Msg}", UserId, tradeMode, signal.Symbol, ex.Message);
                    ScanLogAdd($"❌ {signal.Symbol}: ошибка проверки маржи — {ex.Message}", ScannerLogCategory.Error, signal.Symbol);
                    return false;
                }
            }

            var actualEntry = entryTarget;
            var actualQty = qty;
            var orderId = $"paper-{Guid.NewGuid():N}";
            if (!isPaper)
            {
                if (UseMakerEntry)
                {
                    orderId = await _tradeClient!.PlaceLimitOrderAsync(
                        signal.Symbol, signal.Side, qty, entryTarget, sl, tp, postOnly: true, ct);
                    var filled = await WaitForMakerFillAsync(signal.Symbol, orderId, ct);
                    if (filled.CumQty <= 0)
                    {
                        ScanLogAdd($"❌ {signal.Symbol}: лимитный ордер не исполнен за {MakerTimeoutSeconds}с и отменён — входа нет", ScannerLogCategory.Error, signal.Symbol);
                        return false;
                    }
                    actualQty = spec.FloorQty(filled.CumQty);
                    if (actualQty <= 0) return false;
                    if (filled.AvgPrice > 0) actualEntry = filled.AvgPrice;
                }
                else
                {
                    orderId = await _tradeClient!.PlaceMarketOrderAsync(
                        signal.Symbol, signal.Side, qty, sl, tp, ct);
                    var status = await FetchOrderFillWithRetryAsync(signal.Symbol, orderId, ct);
                    if (status.CumQty > 0) actualQty = status.CumQty;
                    if (status.AvgPrice > 0) actualEntry = status.AvgPrice;
                }
            }

            var riskDist = Math.Abs(actualEntry - sl);
            if (riskDist <= 0) return false;
            var rr = Math.Abs(signal.TakeProfit - signal.EntryPrice) / Math.Max(Math.Abs(signal.EntryPrice - signal.StopLoss), spec.TickSize);
            var adjustedTp = spec.RoundPrice(buy ? actualEntry + riskDist * rr : actualEntry - riskDist * rr);
            // TP в позиции должен совпадать с реальным TP на бирже: пересчитанный берём только после успешного SetTradingStop.
            var finalTp = tp;
            if (isPaper)
            {
                finalTp = adjustedTp;
            }
            else if (adjustedTp != tp)
            {
                try
                {
                    await _tradeClient!.SetTradingStopAsync(signal.Symbol, signal.Side, sl, adjustedTp, ct);
                    finalTp = adjustedTp;
                }
                catch (Exception ex) { _logger.LogWarning("User {UserId}: не удалось обновить TP после входа {Symbol}: {Msg}", UserId, signal.Symbol, ex.Message); }
            }

            var pos = new Position
            {
                OrderId = orderId,
                Symbol = signal.Symbol,
                Side = signal.Side,
                Quantity = actualQty,
                EntryPrice = actualEntry,
                StopLoss = sl,
                TakeProfit = finalTp,
                Rank = signal.Rank,
                Beta = signal.Beta,
                Reason = signal.Reason,
                Confidence = signal.Confidence,
                OpenedAt = DateTime.UtcNow,
                IsPaper = isPaper,
                InitialRiskDistance = riskDist,
                PartialTaken = false,
                MakerEntry = UseMakerEntry
            };
            AddPosition(pos);
            reserved = false;
            await SaveOpenTradeRecordAsync(pos, tradeMode, ct);
            OnPositionOpened?.Invoke(UserId, pos);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("User {UserId}: не удалось открыть {Symbol}: {Message}", UserId, signal.Symbol, ex.Message);
            ScanLogAdd($"❌ {signal.Symbol}: ошибка выставления ордера — {ex.Message}", ScannerLogCategory.Error, signal.Symbol);
            return false;
        }
        finally
        {
            if (reserved) ReleaseTradeSlot();
        }
    }
    private async Task<(decimal CumQty, decimal AvgPrice)> WaitForMakerFillAsync(string symbol, string orderId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(MakerTimeoutSeconds);
        decimal cumQty = 0m, avgPrice = 0m;
        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
            var (status, cum, avg) = await _tradeClient!.GetOrderStatusAsync(symbol, orderId, ct);
            cumQty = cum;
            avgPrice = avg;
            if (status is "Filled" or "Cancelled" or "Rejected" or "Deactivated")
                return (cumQty, avgPrice);
        }
        try { await _tradeClient!.CancelOrderAsync(symbol, orderId, ct); } catch { }
        var finalState = await _tradeClient!.GetOrderStatusAsync(symbol, orderId, ct);
        return (finalState.CumQty, finalState.AvgPrice);
    }

    private async Task<(decimal CumQty, decimal AvgPrice)> FetchOrderFillWithRetryAsync(string symbol, string orderId, CancellationToken ct)
    {
        for (var i = 0; i < 3; i++)
        {
            if (i > 0) await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            var (_, cum, avg) = await _tradeClient!.GetOrderStatusAsync(symbol, orderId, ct);
            if (cum > 0 && avg > 0) return (cum, avg);
        }
        return (0m, 0m);
    }

    private async Task ExecutePartialTakeProfitAsync(Position pos, decimal currentPrice, CancellationToken ct)
    {
        var frac = Math.Clamp(Filters.PartialCloseFraction, 0.1m, 0.9m);
        var spec = await _market.Rest.GetInstrumentSpecAsync(pos.Symbol, ct);
        var closeQty = spec.FloorQty(pos.Quantity * frac);
        var remQty = spec.FloorQty(pos.Quantity - closeQty);
        if (closeQty <= 0 || remQty <= 0)
        {
            pos.PartialTaken = true;
            return;
        }
        var oppositeSide = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase) ? "Sell" : "Buy";
        if (!pos.IsPaper && _tradeClient is not null)
        {
            await _tradeClient.CloseMarketPositionAsync(pos.Symbol, oppositeSide, closeQty, ct);
        }
        if (!pos.IsPaper && _tradeClient is not null)
        {
            // Фактический остаток с биржи (учитывает частичное исполнение/шаг лота); при сбое — расчётный.
            try
            {
                var res = await _tradeClient.GetOpenPositionsAsync(pos.Symbol, ct);
                if (res["list"] is JsonArray arr)
                {
                    foreach (var it in arr)
                    {
                        if (it is null) continue;
                        if (!string.Equals(it["side"]?.GetValue<string>(), pos.Side, StringComparison.OrdinalIgnoreCase)) continue;
                        if (decimal.TryParse(it["size"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var realQty) && realQty > 0)
                        {
                            remQty = spec.FloorQty(realQty);
                            if (remQty <= 0) remQty = realQty;
                        }
                        break;
                    }
                }
                // tpslMode=Full: SL/TP действуют на весь остаток, но переустановим их явно, чтобы биржа и бот не расходились.
                await _tradeClient.SetTradingStopAsync(pos.Symbol, pos.Side, pos.StopLoss, pos.TakeProfit, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("User {UserId}: не удалось сверить остаток/SL после частичной фиксации {Symbol}: {Msg}", UserId, pos.Symbol, ex.Message);
            }
        }
        pos.Quantity = remQty;
        pos.PartialTaken = true;
        var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
        var partialGross = (buy ? currentPrice - pos.EntryPrice : pos.EntryPrice - currentPrice) * closeQty;
        // Честные издержки закрытой части: входная нога по ставке входа (maker/taker + слипиц для taker),
        // выходная — всегда рыночная (taker + слипиц).
        var entryFeeRate = pos.MakerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee;
        var fee = pos.EntryPrice * closeQty * (entryFeeRate + (pos.MakerEntry ? 0m : TradingCosts.TakerSlippagePct))
            + currentPrice * closeQty * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct);
        var partialPnl = partialGross - fee;
        await SaveTradeRecordAsync(
            pos.Symbol, pos.Side, closeQty, pos.EntryPrice, currentPrice, partialPnl,
            pos.OpenedAt, DateTime.UtcNow, $"{pos.Reason} [Partial +{Filters.PartialTakeProfitR:0.0}R]", pos.IsPaper, pos.IsPaper ? TradingMode.Paper : Mode, ct);
                RecordClosedPnlR(partialPnl);
        await UpdateOpenTradeRecordAsync(pos, ct);
        ScanLogAdd($"✂️ {pos.Symbol}: частичная фиксация {Filters.PartialCloseFraction * 100m:F0}% объёма по {currentPrice}, PnL {partialPnl:F2}$ (остаток {remQty})", ScannerLogCategory.Action, pos.Symbol);
    }

    private async Task UpdateAdaptiveStopLossAsync(Position pos, decimal price, decimal currentR, decimal riskDist, CancellationToken ct)
    {
        var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
        var spec = await _market.Rest.GetInstrumentSpecAsync(pos.Symbol, ct);
        decimal desiredSl = pos.StopLoss;
        if (pos.PartialTaken)
        {
            // Безубыток после частичной фиксации:
            // 1) триггер = уровень фикса + подушка 0.2R (раньше было жёсткое 1.3R: при PartialTakeProfitR=0.5
            //    цена отрабатывала 0.8R обратно к старому стопу — главный источник Max DD после фикса);
            // 2) буфер комиссий считает обе ноги честно: ставка входа (maker/taker) + taker-выход + слипиц,
            //    с делением на (1 − costRate), чтобы стоп гарантированно покрывал издержки остатка.
            var posRr = riskDist > 0 ? Math.Abs(pos.TakeProfit - pos.EntryPrice) / riskDist : 99m;
            var triggerR = Math.Min(Filters.PartialTakeProfitR, posRr * 0.75m) + 0.2m;
            if (currentR >= triggerR)
            {
                var entryFeeRate = pos.MakerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee;
                var costRate = entryFeeRate + TradingCosts.TakerFee + TradingCosts.TakerSlippagePct;
                var feeBuffer = pos.EntryPrice * costRate / (1m - costRate);
                desiredSl = spec.RoundPrice(buy ? pos.EntryPrice + feeBuffer : pos.EntryPrice - feeBuffer);
            }
        }
        var improvesSl = buy ? desiredSl > pos.StopLoss : desiredSl < pos.StopLoss;
        if (!improvesSl) return;
        if (buy ? desiredSl >= price : desiredSl <= price) return;
        if (!pos.IsPaper && _tradeClient is not null)
        {
            try
            {
                await _tradeClient.SetTradingStopAsync(pos.Symbol, pos.Side, desiredSl, pos.TakeProfit, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("User {UserId}: ошибка переноса SL на бирже для {Symbol}: {Msg}", UserId, pos.Symbol, ex.Message);
                return;
            }
        }
                pos.StopLoss = desiredSl;
        await UpdateOpenTradeRecordAsync(pos, ct);
        ScanLogAdd($"🛡 {pos.Symbol}: стоп перенесён на {desiredSl} (безубыток с буфером комиссий, R={currentR:F2})", ScannerLogCategory.Action, pos.Symbol);
    }

    private async Task CheckTimeStopAsync(Position pos, Candle[] ltf, TimeSpan ltfDur, CancellationToken ct)
    {
        if (pos.PartialTaken || Filters.TimeStopBars <= 0) return;
        var barsHeld = (int)((DateTime.UtcNow - pos.OpenedAt) / ltfDur);
        if (barsHeld < Filters.TimeStopBars) return;
        var lastClose = ltf[^2].Close;
        var riskDist = pos.InitialRiskDistance > 0 ? pos.InitialRiskDistance : Math.Abs(pos.EntryPrice - pos.StopLoss);
        if (riskDist <= 0) return;
        var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
        var progressR = buy ? (lastClose - pos.EntryPrice) / riskDist : (pos.EntryPrice - lastClose) / riskDist;
        if (progressR < Filters.TimeStopMinProgressR)
        {
            await CloseLockedAsync(pos, "TimeStop", ct);
        }
    }

    public async Task ClosePositionAsync(string symbol, string reason, CancellationToken ct = default)
    {
        var clean = symbol.Trim().ToUpperInvariant();
        if (!_positions.TryGetValue(clean, out var pos))
            return;
        var symLock = _symbolLocks.GetOrAdd(clean, _ => new SemaphoreSlim(1, 1));
        await symLock.WaitAsync(ct);
        try
        {
            if (!_positions.TryGetValue(clean, out pos))
                return;
            var exitPrice = GetLastPrice(clean);
            if (exitPrice <= 0)
            {
                try { exitPrice = await _market.Rest.GetLastPriceAsync(clean, ct); }
                catch { exitPrice = pos.EntryPrice; }
            }
            await FinalizeCloseAsync(pos, exitPrice, reason, sendExchangeOrder: !pos.IsPaper, ct);
        }
        finally
        {
            symLock.Release();
        }
    }

    private async Task FinalizeCloseAsync(Position pos, decimal exitPrice, string closeReason, bool sendExchangeOrder, CancellationToken ct, decimal? realPnl = null)
    {
        // после закрытия не перезаходим на той же свече (аудит v9)
        _lastScannedBarClose[pos.Symbol] = DateTime.UtcNow;
        if (sendExchangeOrder && !pos.IsPaper && _tradeClient is not null)
        {
            try
            {
                var oppositeSide = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase) ? "Sell" : "Buy";
                var closeOrderId = await _tradeClient.CloseMarketPositionAsync(pos.Symbol, oppositeSide, pos.Quantity, ct);
                var fill = await FetchOrderFillWithRetryAsync(pos.Symbol, closeOrderId, ct);
                if (fill.AvgPrice > 0) exitPrice = fill.AvgPrice;
            }
            catch (BybitApiException ex) when (ex.Code is 110017 or 30034)
            {
                var closedInfo = await _tradeClient.GetRealizedCloseAsync(pos.Symbol, pos.OpenedAt, pos.Quantity, ct);
                if (closedInfo is { AvgExitPrice: > 0 })
                {
                    exitPrice = closedInfo.Value.AvgExitPrice;
                    realPnl = closedInfo.Value.ClosedPnl;
                }
            }
        }
        if (!_positions.TryRemove(pos.Symbol, out _))
            return;
        OnPositionIndexChanged?.Invoke(UserId, pos.Symbol, false);

        var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
        var gross = (buy ? exitPrice - pos.EntryPrice : pos.EntryPrice - exitPrice) * pos.Quantity;
        // Издержки по обеим ногам: вход — maker/taker по факту входа (+ слипиц только для taker),
        // выход всегда рыночный (taker + слипиц). Раньше обе ноги считались тейкерскими даже при maker-входе.
        var entryFeeRate = pos.MakerEntry ? TradingCosts.MakerFee : TradingCosts.TakerFee;
        var fees = pos.EntryPrice * pos.Quantity * (entryFeeRate + (pos.MakerEntry ? 0m : TradingCosts.TakerSlippagePct))
            + exitPrice * pos.Quantity * (TradingCosts.TakerFee + TradingCosts.TakerSlippagePct);
        var netPnl = gross - fees;
        if (!pos.IsPaper && realPnl is null && _tradeClient is not null)
        {
            try
            {
                for (var attempt = 0; attempt < 2 && realPnl is null; attempt++)
                {
                    if (attempt > 0) await Task.Delay(700, ct);
                    var real = await _tradeClient.GetRealizedCloseAsync(pos.Symbol, pos.OpenedAt, pos.Quantity, ct);
                    if (real is { AvgExitPrice: > 0 }) { realPnl = real.Value.ClosedPnl; exitPrice = real.Value.AvgExitPrice; }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("User {UserId}: не удалось получить реальный PnL {Symbol}: {Msg}", UserId, pos.Symbol, ex.Message);
            }
        }
        if (realPnl is { } rp) netPnl = rp;
        var fullReason = string.IsNullOrWhiteSpace(pos.Reason) ? closeReason : $"{pos.Reason} · {closeReason}";
        await CloseOrInsertTradeRecordAsync(pos, exitPrice, netPnl, fullReason, pos.IsPaper ? TradingMode.Paper : Mode, ct);
        RecordClosedPnlR(netPnl);
        TrackSymbolStreak(pos.Symbol, netPnl);
        ScanLogAdd($"{(netPnl >= 0 ? "🟢" : "🔴")} {pos.Symbol}: закрытие «{closeReason}» по {exitPrice}, PnL {netPnl:F2}$ ({(pos.IsPaper ? "PAPER" : Mode)})", ScannerLogCategory.Action, pos.Symbol);
        OnPositionClosed?.Invoke(UserId, pos);
    }
    private async Task ReconcileLivePositionsAsync(bool restoreMissing, CancellationToken ct)
    {
        if (_tradeClient is null) return;
        if (Interlocked.CompareExchange(ref _reconciling, 1, 0) != 0) return;
        try
        {
            _lastReconcileUtc = DateTime.UtcNow;
            var res = await _tradeClient.GetOpenPositionsAsync(null, ct);
            if (res["list"] is not JsonArray list) return;
            var exchangeOpen = new Dictionary<string, (string Side, decimal Qty, decimal Entry, decimal Sl, decimal Tp)>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in list)
            {
                if (item is null) continue;
                var sym = item["symbol"]?.GetValue<string>();
                var side = item["side"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(sym) || string.IsNullOrWhiteSpace(side)) continue;
                decimal.TryParse(item["size"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var size);
                if (size <= 0) continue;
                decimal.TryParse(item["avgPrice"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var avgPrice);
                decimal.TryParse(item["stopLoss"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var sl);
                decimal.TryParse(item["takeProfit"]?.GetValue<string>(), NumberStyles.Any, CultureInfo.InvariantCulture, out var tp);
                exchangeOpen[sym] = (side, size, avgPrice, sl, tp);
            }
            if (restoreMissing)
            {
                foreach (var (sym, info) in exchangeOpen)
                {
                    if (_positions.ContainsKey(sym)) continue;
                    var meta = await LoadRestoreMetaAsync(sym, ct);
                    if (meta is null)
                    {
                        _logger.LogWarning("User {UserId} [{Mode}]: позиция {Symbol} на бирже открыта не ботом (нет записи в БД) — не подхвачена", UserId, Mode, sym);
                        continue;
                    }
                    var sl = info.Sl > 0 ? info.Sl : (info.Side == "Buy" ? info.Entry * 0.99m : info.Entry * 1.01m);
                    var tp = info.Tp > 0 ? info.Tp : (info.Side == "Buy" ? info.Entry * 1.025m : info.Entry * 0.975m);
                    // InitialRisk берём из БД: после переноса SL в безубыток от текущего SL он был бы 0 и ломал расчёт R.
                    var initRisk = meta.InitialRisk is > 0
                        ? meta.InitialRisk.Value
                        : (info.Tp > 0 && TargetRr > 0 ? Math.Abs(info.Tp - info.Entry) / TargetRr : Math.Abs(info.Entry - sl));
                    var restored = new Position
                    {
                        OrderId = $"restored-{sym}",
                        Symbol = sym,
                        Side = info.Side,
                        Quantity = info.Qty,
                        EntryPrice = info.Entry,
                        StopLoss = sl,
                        TakeProfit = tp,
                        Rank = string.IsNullOrWhiteSpace(meta.Rank) ? "A" : meta.Rank!,
                        Reason = string.IsNullOrWhiteSpace(meta.Reason) ? $"Restored ({Mode})" : meta.Reason!,
                        Confidence = meta.Confidence ?? 70,
                        OpenedAt = meta.OpenedAt,
                        IsPaper = false,
                        InitialRiskDistance = initRisk > 0 ? initRisk : Math.Abs(info.Entry - sl),
                        PartialTaken = meta.PartialTaken
                    };
                    var restoreLock = _symbolLocks.GetOrAdd(sym, _ => new SemaphoreSlim(1, 1));
                    await restoreLock.WaitAsync(ct);
                    try
                    {
                        if (_positions.ContainsKey(sym)) continue;
                        AddPosition(restored);
                    }
                    finally { restoreLock.Release(); }
                    _logger.LogInformation("User {UserId} [{Mode}]: восстановлена позиция {Symbol} ({Side} {Qty} @ {Entry})",
                        UserId, Mode, sym, info.Side, info.Qty, info.Entry);
                }
            }
            foreach (var pos in _positions.Values.Where(p => !p.IsPaper).ToList())
            {
                if (exchangeOpen.ContainsKey(pos.Symbol)) continue;
                var closedInfo = await _tradeClient.GetRealizedCloseAsync(pos.Symbol, pos.OpenedAt, pos.Quantity, ct);
                var exitPrice = closedInfo is { AvgExitPrice: > 0 }
                    ? closedInfo.Value.AvgExitPrice
                    : (GetLastPrice(pos.Symbol) > 0 ? GetLastPrice(pos.Symbol) : pos.EntryPrice);
                decimal? exchangePnl = closedInfo is { AvgExitPrice: > 0 } ? closedInfo.Value.ClosedPnl : null;
                var buy = string.Equals(pos.Side, "Buy", StringComparison.OrdinalIgnoreCase);
                var reason = (buy ? exitPrice >= pos.EntryPrice : exitPrice <= pos.EntryPrice) ? "Exchange TP/BE" : "Exchange SL";
                var finLock = _symbolLocks.GetOrAdd(pos.Symbol, _ => new SemaphoreSlim(1, 1));
                await finLock.WaitAsync(ct);
                try
                {
                    // позицию могли уже закрыть тики/сопровождение, пока шли запросы к бирже
                    if (!_positions.ContainsKey(pos.Symbol)) continue;
                    await FinalizeCloseAsync(pos, exitPrice, reason, sendExchangeOrder: false, ct, exchangePnl);
                }
                finally { finLock.Release(); }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("User {UserId} [{Mode}]: ошибка сверки позиций: {Message}", UserId, Mode, ex.Message);
            ScanLogAdd($"❌ Сверка: ошибка сверки позиций с биржей — {ex.Message}", ScannerLogCategory.Error, "");
        }
        finally
        {
            Interlocked.Exchange(ref _reconciling, 0);
        }
    }

    private static decimal RankMultiplier(string? rank) => (rank ?? "").Trim().ToUpperInvariant() switch
    {
        "ZN" => 1.75m,
        "SS" => 1.5m,
        "S+" => 1.25m,
        "S" => 1.0m,
        "A" => 0.75m,
        "B" => 0.75m,
        _ => 0m
    };

    private decimal RiskFloor => Mode == TradingMode.Paper ? 0.1m : 1m;

    /// <summary>Ставка без проверки бюджета (для превью в Telegram/UI).</summary>
    public decimal PreviewRiskUsdt(string side, string rank)
    {
        decimal mult;
        decimal baseRisk;
        if (AutoRiskMode)
        {
            baseRisk = RiskBudgetUsdt * (BaseRiskPct / 100m);
            mult = RankMultiplier(rank);
        }
        else
        {
            baseRisk = RiskUsdt > 0 ? RiskUsdt : _options.RiskUsdt;
            mult = 1.0m;
        }
        if (_options.UseCorrelationGuard && _positions.Values.Any(p => string.Equals(p.Side, side, StringComparison.OrdinalIgnoreCase)))
            mult *= 0.5m;
        lock (_riskLock)
        {
            if (_consecutiveLosses >= 3)
                mult *= 0.5m;
        }
        return Math.Max(AutoRiskMode ? RiskFloor : 1m, baseRisk * mult);
    }

    /// <summary>Возвращает ставку 1R в USDT; 0 — вход запрещён (исчерпан бюджет риска, сканер остановлен).</summary>
    private async Task<decimal> GetEffectiveRiskUsdtAsync(string side, string rank, CancellationToken ct)
    {
        var risk = PreviewRiskUsdt(side, rank);
        if (!AutoRiskMode) return risk;

        var pnl = await GetBudgetPnlAsync(ct);
        if (pnl <= -RiskBudgetUsdt || RiskBudgetUsdt + pnl < risk)
        {
            ScanLogAdd($"🛑 Вход отклонён: бюджет риска исчерпан (PnL {pnl:F2}$ при бюджете {RiskBudgetUsdt:F2}$, ставка {risk:F2}$)", ScannerLogCategory.Error);
            if (IsScannerActive)
            {
                IsScannerActive = false;
                await PersistScannerStateAsync(false, CancellationToken.None);
                Notice($"🛑 Достигнут лимит бюджета риска (-{RiskBudgetUsdt:F2}$). Сканер остановлен.");
            }
            return 0m;
        }
        return risk;
    }

    private bool CanOpenNewTrade(out string? stopReason)
    {
        lock (_riskLock)
        {
            RollDayIfNeeded();
            if (DailyLossLimitOn && _dailyPnlR <= DailyMaxLossR)
            {
                stopReason = $"Достигнут дневной лимит убытка ({_dailyPnlR:F1}R <= {DailyMaxLossR:F1}R)";
                return false;
            }
            if (_tradesToday >= DayCap)
            {
                stopReason = null;
                return false;
            }
            stopReason = null;
            return true;
        }
    }

    private bool TryReserveTradeSlot()
    {
        lock (_riskLock)
        {
            RollDayIfNeeded();
            if ((DailyLossLimitOn && _dailyPnlR <= DailyMaxLossR) || _tradesToday >= DayCap)
                return false;
            _tradesToday++;
            return true;
        }
    }
    private void ReleaseTradeSlot()
    {
        lock (_riskLock)
        {
            RollDayIfNeeded();
            if (_tradesToday > 0) _tradesToday--;
        }
    }

    private void TrackSymbolStreak(string symbol, decimal netPnl)
    {
        if (netPnl > 0) { _symLossStreak[symbol] = 0; return; }
        var n = _symLossStreak.AddOrUpdate(symbol, 1, (_, v) => v + 1);
        if (n >= SymbolLossStreakLimit)
        {
            _symBlockedUntil[symbol] = DateTime.UtcNow.AddHours(24);
            _symLossStreak[symbol] = 0;
            Notice($"🚫 {symbol}: {SymbolLossStreakLimit} убытка подряд — пара отключена на 24 часа.");
        }
    }

    private void RecordClosedPnlR(decimal pnlUsdt)
    {
        var risk = BaseRiskForR;
        var r = (double)(pnlUsdt / risk);
        lock (_riskLock)
        {
            RollDayIfNeeded();
            _dailyPnlR += r;
            if (pnlUsdt < 0) _consecutiveLosses++;
            else if (pnlUsdt > 0) _consecutiveLosses = 0;
        }
    }

    private void RollDayIfNeeded()
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != _currentDay)
        {
            _currentDay = today;
            _tradesToday = 0;
            _dailyPnlR = 0.0;
        }
    }

    public static bool IsNearFundingClearing(DateTime utc) =>
        utc.Hour is 7 or 15 or 23 && utc.Minute >= 45;

    private void CleanupExpiredSignals()
    {
        var cutoff = DateTime.UtcNow - PendingSignalTtl;
        foreach (var (id, item) in _pendingSignals)
        {
            if (item.QueuedAt < cutoff)
                _pendingSignals.TryRemove(id, out _);
        }
    }

    private async Task SaveOpenTradeRecordAsync(Position pos, TradingMode mode, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApexFutures.Data.AppDbContext>();
            db.Trades.Add(new TradeRecord
            {
                UserId = UserId,
                Symbol = pos.Symbol,
                Side = pos.Side,
                Qty = pos.Quantity,
                Entry = pos.EntryPrice,
                OpenedAt = pos.OpenedAt,
                Reason = TruncateReason(pos.Reason),
                IsPaper = pos.IsPaper,
                TradingMode = mode,
                StopLoss = pos.StopLoss,
                TakeProfit = pos.TakeProfit,
                InitialRisk = pos.InitialRiskDistance,
                Rank = pos.Rank,
                Confidence = pos.Confidence
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "User {UserId}: ошибка записи открытия сделки {Symbol} в БД", UserId, pos.Symbol);
        }
    }

    /// <summary>Обновляет в БД стоп и остаток объёма открытой позиции (после переноса стопа или частичной фиксации).</summary>
    private async Task UpdateOpenTradeRecordAsync(Position pos, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApexFutures.Data.AppDbContext>();
            var rec = await db.Trades
                .Where(t => t.UserId == UserId && t.Symbol == pos.Symbol && t.ClosedAt == null)
                .OrderByDescending(t => t.OpenedAt)
                .FirstOrDefaultAsync(ct);
            if (rec is null) return;
            rec.StopLoss = pos.StopLoss;
            rec.TakeProfit = pos.TakeProfit;
            rec.Qty = pos.Quantity;
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("User {UserId}: не удалось обновить открытую сделку {Symbol}: {Msg}", UserId, pos.Symbol, ex.Message);
        }
    }

    private async Task CloseOrInsertTradeRecordAsync(Position pos, decimal exitPrice, decimal pnl, string reason, TradingMode mode, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApexFutures.Data.AppDbContext>();
            var existing = await db.Trades
                .Where(t => t.UserId == UserId && t.Symbol == pos.Symbol && t.ClosedAt == null)
                .OrderByDescending(t => t.OpenedAt)
                .FirstOrDefaultAsync(ct);
            if (existing is not null)
            {
                existing.Qty = pos.Quantity;
                existing.Exit = exitPrice;
                existing.Pnl = Math.Round(pnl, 4);
                existing.ClosedAt = DateTime.UtcNow;
                existing.Reason = TruncateReason(reason);
                existing.TradingMode = mode;
            }
            else
            {
                db.Trades.Add(new TradeRecord
                {
                    UserId = UserId,
                    Symbol = pos.Symbol,
                    Side = pos.Side,
                    Qty = pos.Quantity,
                    Entry = pos.EntryPrice,
                    Exit = exitPrice,
                    Pnl = Math.Round(pnl, 4),
                    OpenedAt = pos.OpenedAt,
                    ClosedAt = DateTime.UtcNow,
                    Reason = TruncateReason(reason),
                    IsPaper = pos.IsPaper,
                    TradingMode = mode
                });
            }
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "User {UserId}: ошибка записи закрытия сделки {Symbol} в БД", UserId, pos.Symbol);
        }
    }

    private async Task SaveTradeRecordAsync(
        string symbol, string side, decimal qty, decimal entry, decimal exit, decimal pnl,
        DateTime openedAt, DateTime closedAt, string reason, bool isPaper, TradingMode mode, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApexFutures.Data.AppDbContext>();
            db.Trades.Add(new TradeRecord
            {
                UserId = UserId,
                Symbol = symbol,
                Side = side,
                Qty = qty,
                Entry = entry,
                Exit = exit,
                Pnl = Math.Round(pnl, 4),
                OpenedAt = openedAt,
                ClosedAt = closedAt,
                Reason = TruncateReason(reason),
                IsPaper = isPaper,
                TradingMode = mode
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "User {UserId}: ошибка сохранения частичного фикса {Symbol} в БД", UserId, symbol);
        }
    }

    private static string TruncateReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason)) return string.Empty;
        return reason.Length <= 256 ? reason : reason[..256];
    }
}
