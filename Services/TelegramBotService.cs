using System.Globalization;
using ApexFutures.Data;
using ApexFutures.Models;
using ApexFutures.Trading;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace ApexFutures.Services;

public sealed class TelegramBotService(
    string botToken,
    TraderRegistry registry,
    SubscriptionService subscriptions,
    IServiceScopeFactory scopeFactory,
    ILogger<TelegramBotService> logger) : BackgroundService
{
    private readonly TelegramBotClient _bot = new(botToken);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        void HandleOpened(long userId, Position pos) => _ = NotifyOpenedAsync(userId, pos, stoppingToken);
        void HandleClosed(long userId, Position pos) => _ = NotifyClosedAsync(userId, pos, stoppingToken);
        void HandleQueued(long userId, PendingSignalItem item) => _ = NotifyQueuedAsync(userId, item, stoppingToken);

        registry.OnPositionOpened += HandleOpened;
        registry.OnPositionClosed += HandleClosed;
        registry.OnSignalQueued += HandleQueued;
        void HandleNotice(long userId, string text) => _ = SendToUserAsync(userId, text, stoppingToken, executions: true);
        registry.OnNotice += HandleNotice;

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery],
            DropPendingUpdates = true
        };

        _bot.StartReceiving(HandleUpdateAsync, HandleErrorAsync, receiverOptions, stoppingToken);
        logger.LogInformation("TelegramBotService запущен");

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException) { }
        finally
        {
            registry.OnPositionOpened -= HandleOpened;
            registry.OnPositionClosed -= HandleClosed;
            registry.OnSignalQueued -= HandleQueued;
            registry.OnNotice -= HandleNotice;
        }
    }

    private async Task HandleCallbackAsync(ITelegramBotClient client, CallbackQuery cq, CancellationToken ct)
    {
        var data = cq.Data ?? "";
        if (!data.StartsWith("acc:", StringComparison.Ordinal)) return;
        var userId = await subscriptions.FindUserIdByTelegramAsync(cq.From.Id, ct);
        if (userId is null)
        {
            await client.AnswerCallbackQuery(cq.Id, "Аккаунт не привязан", cancellationToken: ct);
            return;
        }
        var session = await registry.GetAsync(userId.Value, ct);
        var (ok, message) = await session.AcceptPendingSignalAsync(data[4..], ct);
        await client.AnswerCallbackQuery(cq.Id, ok ? "⚡ Вход выполнен" : message, showAlert: !ok, cancellationToken: ct);
    }

    private async Task HandleUpdateAsync(ITelegramBotClient client, Update update, CancellationToken ct)
    {
        if (update.CallbackQuery is { } cq)
        {
            await HandleCallbackAsync(client, cq, ct);
            return;
        }
        if (update.Message is not { Text: { } text, From: { } from } msg)
            return;

        if (msg.Chat.Type != ChatType.Private)
            return;

        var parts = text.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;

        var cmd = parts[0].ToLowerInvariant();
        var linkedUserId = await subscriptions.FindUserIdByTelegramAsync(from.Id, ct);
        var isAdmin = subscriptions.IsAdmin(from.Id, from.Username)
                      || (linkedUserId is { } lu && await subscriptions.IsAdminUserAsync(lu, ct));

        if (cmd == "/start" && parts.Length >= 2 && parts[1].StartsWith("link_", StringComparison.OrdinalIgnoreCase))
        {
            var (_, linkMessage) = await subscriptions.LinkTelegramByCodeAsync(parts[1][5..], from.Id, from.Username, ct);
            await client.SendMessage(msg.Chat.Id, linkMessage, cancellationToken: ct);
            return;
        }

        if (cmd == "/start" || cmd == "/help")
        {
            var help = "🤖 ApexFutures Bot\n\n" +
                       "/link КОД — привязать Telegram (код: терминал → Профиль → Привязать TG)\n" +
                       "/status — моё состояние и позиции\n" +
                       "/stop — остановить мой сканер\n" +
                       "/panic — закрыть мои позиции и остановить сканер";
            if (isAdmin)
                help += "\n\n👑 Админ:\n/grant логин|tg_id тариф — выдать подписку\n/promo тариф скидка% кол-во — промокод\n/stats — статистика";

            await client.SendMessage(msg.Chat.Id, help, cancellationToken: ct);
            return;
        }

        if (cmd == "/link")
        {
            if (parts.Length < 2)
            {
                await client.SendMessage(msg.Chat.Id, "Формат: /link КОД", cancellationToken: ct);
                return;
            }
            var (_, message) = await subscriptions.LinkTelegramByCodeAsync(parts[1], from.Id, from.Username, ct);
            await client.SendMessage(msg.Chat.Id, message, cancellationToken: ct);
            return;
        }

        if (cmd is "/status" or "/stop" or "/panic")
        {
            var userId = await subscriptions.FindUserIdByTelegramAsync(from.Id, ct);
            if (userId is null)
            {
                await client.SendMessage(msg.Chat.Id, "Аккаунт не привязан. Используйте /link КОД.", cancellationToken: ct);
                return;
            }

            var session = await registry.GetAsync(userId.Value, ct);
            if (cmd == "/stop")
            {
                session.IsScannerActive = false;
                await session.PersistScannerStateAsync(false, ct);
                await client.SendMessage(msg.Chat.Id, "⏸ Сканер остановлен.", cancellationToken: ct);
            }
            else if (cmd == "/panic")
            {
                session.IsScannerActive = false;
                await session.PersistScannerStateAsync(false, ct);
                var symbols = session.GetOpenPositions().Keys.ToList();
                await Task.WhenAll(symbols.Select(symbol => session.ClosePositionAsync(symbol, "Panic", ct)));
                await client.SendMessage(msg.Chat.Id, $"🛑 Сканер остановлен, закрыто позиций: {symbols.Count}", cancellationToken: ct);
            }
            else
            {
                var positions = session.GetOpenPositions().Values.ToList();
                var lines = positions.Select(p => string.Format(CultureInfo.InvariantCulture,
                    "{0} {1} вход {2} SL {3} TP {4}", p.Side == "Buy" ? "🟢" : "🔴", p.Symbol, p.EntryPrice, p.StopLoss, p.TakeProfit));
                var status = $"Режим: {(session.IsLive ? "LIVE" : "PAPER")}\n" +
                             $"Сканер: {(session.IsScannerActive ? "работает" : "остановлен")}\n" +
                             $"Позиций: {positions.Count}" +
                             (positions.Count > 0 ? "\n" + string.Join("\n", lines) : "");
                await client.SendMessage(msg.Chat.Id, status, cancellationToken: ct);
            }
            return;
        }

        if (!isAdmin)
            return;

        if (cmd == "/grant" && parts.Length >= 3)
        {
            var target = parts[1];
            var planName = string.Join(' ', parts.Skip(2));
            var (_, message) = await subscriptions.GrantPlanAsync(linkedUserId ?? 0, target, planName, ct);
            await client.SendMessage(msg.Chat.Id, message, cancellationToken: ct);
        }
        else if (cmd == "/promo" && parts.Length >= 2)
        {
            var discount = parts.Length >= 3 && decimal.TryParse(parts[2], NumberStyles.Number, CultureInfo.InvariantCulture, out var d) ? d : 20m;
            var uses = parts.Length >= 4 && int.TryParse(parts[3], out var u) ? u : 1;
            var (_, message) = await subscriptions.CreatePromoAsync(parts[1], discount, uses, 30, ct);
            await client.SendMessage(msg.Chat.Id, message, cancellationToken: ct);
        }
        else if (cmd == "/stats")
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var users = await db.Users.AsNoTracking().ToListAsync(ct);
            var active = users.Count(u => u.HasActiveSubscription);
            await client.SendMessage(msg.Chat.Id,
                $"📊 ApexFutures\nПользователей: {users.Count}\nАктивных подписок: {active}\nРаботающих сканеров: {registry.ActiveScanners}\nОткрытых позиций: {registry.OpenPositionsTotal}",
                cancellationToken: ct);
        }
    }

    private Task HandleErrorAsync(ITelegramBotClient client, Exception ex, CancellationToken ct)
    {
        logger.LogWarning("Telegram polling error: {Message}", ex.Message);
        return Task.CompletedTask;
    }

    private Task NotifyOpenedAsync(long userId, Position pos, CancellationToken ct)
    {
        var side = pos.Side == "Buy" ? "🟢 LONG" : "🔴 SHORT";
        var text = string.Format(CultureInfo.InvariantCulture,
            "[{0}] {1} {2} · РАНГ {3}\nВход: {4} | SL: {5} | TP: {6}\n{7}",
            pos.IsPaper ? "PAPER" : "LIVE", side, pos.Symbol, pos.Rank, pos.EntryPrice, pos.StopLoss, pos.TakeProfit, pos.Reason);
        return SendToUserAsync(userId, text, ct, executions: true);
    }

    private Task NotifyClosedAsync(long userId, Position pos, CancellationToken ct)
    {
        var text = string.Format(CultureInfo.InvariantCulture,
            "[{0}] ⚪ ЗАКРЫТА {1} ({2}) · РАНГ {3}",
            pos.IsPaper ? "PAPER" : "LIVE", pos.Symbol, pos.Side, pos.Rank);
        return SendToUserAsync(userId, text, ct, executions: true);
    }

    private async Task NotifyQueuedAsync(long userId, PendingSignalItem item, CancellationToken ct)
    {
        var s = item.Signal;
        var side = s.Side == "Buy" ? "🟢 LONG" : "🔴 SHORT";
        var text = string.Format(CultureInfo.InvariantCulture,
            "🎯 НОВЫЙ СЕТАП · РАНГ {0}\n{1} {2}\nВход: {3} | SL: {4} | TP: {5}\n{6}\nПодтвердите в терминале или кнопкой ниже.",
            s.Rank, side, s.Symbol, s.EntryPrice, s.StopLoss, s.TakeProfit, s.Reason);
        decimal risk = 0m;
        try { risk = (await registry.GetAsync(userId, ct)).PreviewRiskUsdt(s.Side, s.Rank); } catch { }
        var label = string.Format(CultureInfo.InvariantCulture, "⚡ Войти ({0:F2}$)", risk);
        var markup = new Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup(
            Telegram.Bot.Types.ReplyMarkups.InlineKeyboardButton.WithCallbackData(label, "acc:" + item.Id));
        await SendToUserAsync(userId, text, ct, executions: false, markup);
    }

    private async Task SendToUserAsync(long userId, string text, CancellationToken ct, bool executions, Telegram.Bot.Types.ReplyMarkups.InlineKeyboardMarkup? markup = null)
    {
        try
        {
            string? chat;
            using (var scope = scopeFactory.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                chat = await db.UserSettings.AsNoTracking()
                    .Where(s => s.UserId == userId
                                && s.TelegramChatId != null && s.TelegramChatId != ""
                                && (executions ? s.NotifyExecutions : s.NotifySignals))
                    .Select(s => s.TelegramChatId)
                    .FirstOrDefaultAsync(ct);
            }

            if (string.IsNullOrWhiteSpace(chat) || !long.TryParse(chat.Trim(), out var chatId))
                return;

            await _bot.SendMessage(chatId, text, replyMarkup: markup, cancellationToken: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Ошибка отправки в Telegram: {Message}", ex.Message);
        }
    }
}
