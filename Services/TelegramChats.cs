using System.Collections.Concurrent;

namespace ApexFutures.Services;

/// <summary>username → chatId тех, кто писал боту (бот не может первым написать по юзернейму). Живёт до перезапуска.</summary>
public static class TelegramChats
{
    private static readonly ConcurrentDictionary<string, long> Map = new(StringComparer.OrdinalIgnoreCase);

    public static void Remember(string? username, long chatId)
    {
        if (!string.IsNullOrWhiteSpace(username)) Map[username] = chatId;
    }

    public static bool TryGet(string username, out long chatId) => Map.TryGetValue(username, out chatId);
}
