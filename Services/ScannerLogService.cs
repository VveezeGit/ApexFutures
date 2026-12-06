using System.Collections.Concurrent;

namespace ApexFutures.Services;

public enum ScannerLogCategory
{
    /// <summary>Ошибки: сбои запросов, отклонения ордера, проблемы сопровождения.</summary>
    Error = 0,
    /// <summary>Действия: сигнал, выставление/исполнение ордера, открытие/закрытие позиции, перенос стопа.</summary>
    Action = 1,
    /// <summary>Сканер: итоги проверок, ожидания, отклонения фильтрами.</summary>
    Scanner = 2
}

/// <summary>Одна запись журнала сканера. Id монотонен в рамках процесса — по нему фронтенд определяет «новые» строки.</summary>
public sealed record ScannerLogEntry(long Id, DateTime Timestamp, ScannerLogCategory Category, string Symbol, string Message);

/// <summary>
/// Потокобезопасный кольцевой буфер журнала сканера (500 записей, старейшие вытесняются).
/// Общий для всех пользователей сессий: одна точка сбора событий сканера, трейдера и API.
/// </summary>
public sealed class ScannerLogService
{
    public const int Capacity = 500;

    private readonly ScannerLogEntry[] _ring = new ScannerLogEntry[Capacity];
    private readonly object _lock = new();
    private int _head;   // индекс следующей записи
    private int _count;  // сколько записей реально занято
    private long _nextId = 1;

    public void Add(ScannerLogCategory category, string symbol, string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        lock (_lock)
        {
            _ring[_head] = new ScannerLogEntry(_nextId++, DateTime.UtcNow, category, symbol?.Trim() ?? string.Empty, message.Trim());
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
        }
    }

    public void AddError(string symbol, string message) => Add(ScannerLogCategory.Error, symbol, message);
    public void AddAction(string symbol, string message) => Add(ScannerLogCategory.Action, symbol, message);
    public void AddScanner(string symbol, string message) => Add(ScannerLogCategory.Scanner, symbol, message);

    /// <summary>Последние <paramref name="limit"/> записей (от новых к старым) с фильтром по категории и подстроке символа.</summary>
    public IReadOnlyList<ScannerLogEntry> Query(ScannerLogCategory? category, string? symbol, int limit)
    {
        var cap = Math.Clamp(limit, 1, Capacity);
        var sym = string.IsNullOrWhiteSpace(symbol) ? null : symbol.Trim();
        List<ScannerLogEntry> result;
        lock (_lock)
        {
            result = new List<ScannerLogEntry>(cap);
            // Обходим кольцо от свежей записи к старейшей.
            for (var n = 0; n < _count && result.Count < cap; n++)
            {
                var idx = (_head - 1 - n + Capacity * 2) % Capacity;
                var e = _ring[idx];
                if (e is null) continue;
                if (category is { } cat && e.Category != cat) continue;
                if (sym is not null && !e.Symbol.Contains(sym, StringComparison.OrdinalIgnoreCase)) continue;
                result.Add(e);
            }
        }
        return result;
    }

    public int Count
    {
        get { lock (_lock) return _count; }
    }

    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_ring, 0, Capacity);
            _head = 0;
            _count = 0;
        }
    }
}