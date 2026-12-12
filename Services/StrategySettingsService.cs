using System.Collections.Concurrent;
using System.Text.Json;
using ApexFutures.Data;
using ApexFutures.Data.Models;
using ApexFutures.Strategies;
using Microsoft.EntityFrameworkCore;

namespace ApexFutures.Services;

public sealed record StrategyChange(bool? Enabled, string? Preset, Dictionary<string, decimal>? Params, int? Priority, long? Revision);
public sealed record RiskChange(bool? StopNewEntries, int? MaxOpenPositions, long? Revision, bool? PaperTrade = null);
public sealed record StrategyUpdateResult(int Status, string? Error, UserStrategySet Set);

/// <summary>Персональные настройки стратегий: БД — источник истины, кэш — для горячего пути.</summary>
public sealed class StrategySettingsService(IServiceScopeFactory scopeFactory, ILogger<StrategySettingsService> logger)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<long, UserStrategySet> _cache = new();
    private readonly SemaphoreSlim _write = new(1, 1);

    public event Action? Changed;
    public event Action<long, bool>? BtcToggled;

    public IReadOnlyCollection<KeyValuePair<long, UserStrategySet>> Snapshot() => _cache.ToArray();

    public UserStrategySet Get(long userId) =>
        _cache.GetOrAdd(userId, _ => StrategyProfiles.Normalize(null));

    // Market-data detectors are shared workers; accepted signals are fanned out to each
    // enabled user's own account session by StrategyCoordinator.
    public bool IsEnabledForAnyUser(string key) =>
        _cache.Values.Any(set => set.Strategies.TryGetValue(key, out var item) && item.Enabled);

    public void LoadAll(AppDbContext db)
    {
        var rows = db.UserSettings.AsNoTracking()
            .Select(x => new { x.UserId, x.StrategyJson }).ToDictionary(x => x.UserId, x => x.StrategyJson);
        foreach (var userId in db.Users.AsNoTracking().Select(x => x.Id).ToList())
        {
            rows.TryGetValue(userId, out var json);
            _cache[userId] = StrategyProfiles.Normalize(Parse(userId, json));
        }
        Changed?.Invoke();
    }

    public async Task<StrategyUpdateResult> UpdateAsync(long userId, string key, StrategyChange change, CancellationToken ct)
    {
        if (!StrategyProfiles.Specs.ContainsKey(key))
            return new(404, "Неизвестная стратегия", Get(userId));

        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == userId, ct);
            if (row is null)
            {
                row = new UserSettings { UserId = userId };
                db.UserSettings.Add(row);
            }

            var set = StrategyProfiles.Normalize(Parse(userId, row.StrategyJson));
            if (change.Revision is { } revision && revision != set.Revision)
                return new(409, "Настройки уже изменены в другой вкладке — данные обновлены", set);

            var item = set.Strategies[key];
            if (change.Params is { Count: > 0 })
            {
                var error = StrategyProfiles.Validate(key, change.Params);
                if (error is not null) return new(400, error, set);
                foreach (var (name, value) in change.Params) item.Params[name] = value;
                item.Preset = StrategyProfiles.Custom;
            }
            else if (change.Preset is not null)
            {
                if (change.Preset is not (StrategyProfiles.Conservative or StrategyProfiles.Balanced
                    or StrategyProfiles.Aggressive or StrategyProfiles.Custom))
                    return new(400, "Неизвестный пресет", set);
                item.Preset = change.Preset;
                if (change.Preset != StrategyProfiles.Custom)
                    item.Params = StrategyProfiles.PresetParams(key, change.Preset);
            }
            if (change.Enabled is { } enabled) item.Enabled = enabled;
            if (change.Priority is { } priority)
            {
                if (priority is < 1 or > 3) return new(400, "Приоритет: от 1 до 3", set);
                item.Priority = priority;
            }

            set.Revision++;
            row.StrategyJson = JsonSerializer.Serialize(set, Json);
            var details = $"{key}: enabled={item.Enabled}, preset={item.Preset}, priority={item.Priority}, " +
                          string.Join(";", item.Params.Select(p => $"{p.Key}={p.Value}"));
            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = userId,
                TargetUserId = userId,
                Action = "strategy.update",
                Details = details.Length > 512 ? details[..512] : details
            });
            await db.SaveChangesAsync(ct);

            _cache[userId] = set;
            Changed?.Invoke();
            if (key == StrategyProfiles.Btc) BtcToggled?.Invoke(userId, item.Enabled);
            return new(200, null, set);
        }
        finally
        {
            _write.Release();
        }
    }

    public async Task<StrategyUpdateResult> UpdateRiskAsync(long userId, RiskChange change, CancellationToken ct)
    {
        await _write.WaitAsync(ct);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == userId, ct);
            if (row is null)
            {
                row = new UserSettings { UserId = userId };
                db.UserSettings.Add(row);
            }

            var set = StrategyProfiles.Normalize(Parse(userId, row.StrategyJson));
            // Аварийный стоп принимается даже из устаревшей вкладки.
            if (change.StopNewEntries != true && change.Revision is { } revision && revision != set.Revision)
                return new(409, "Настройки уже изменены в другой вкладке — данные обновлены", set);
            if (change.MaxOpenPositions is < 0 or > 20)
                return new(400, "Лимит позиций: от 0 до 20", set);

            set.StopNewEntries = change.StopNewEntries ?? set.StopNewEntries;
            set.PaperTrade = change.PaperTrade ?? set.PaperTrade;
            set.MaxOpenPositions = change.MaxOpenPositions ?? set.MaxOpenPositions;
            set.Revision++;
            row.StrategyJson = JsonSerializer.Serialize(set, Json);
            db.AuditLogs.Add(new AuditLog
            {
                ActorUserId = userId, TargetUserId = userId, Action = "risk.update",
                Details = $"paperTrade={set.PaperTrade}, stopNewEntries={set.StopNewEntries}, maxOpenPositions={set.MaxOpenPositions}"
            });
            await db.SaveChangesAsync(ct);
            _cache[userId] = set;
            Changed?.Invoke();
            return new(200, null, set);
        }
        finally
        {
            _write.Release();
        }
    }

    private UserStrategySet? Parse(long userId, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<UserStrategySet>(json, Json); }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Повреждены настройки стратегий пользователя {UserId}; все стратегии выключены", userId);
            return new UserStrategySet
            {
                Strategies = StrategyProfiles.Specs.Keys.ToDictionary(k => k, _ => new UserStrategy { Enabled = false })
            };
        }
    }
}
