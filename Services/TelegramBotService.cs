using System.Globalization;
using ApexFutures.Data;
using ApexFutures.Models;
using ApexFutures.Trading;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;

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
        void HandleNotice(long userId, string text) => _ = SendToUserAsync(userId, text, stoppingToken, executions: true);

        registry.OnPositionOpened += HandleOpened;
        registry.OnPositionClosed += HandleClosed;
        registry.OnSignalQueued += HandleQueued;
        registry.OnNotice += HandleNotice;

        var receiverOptions = new ReceiverOptions
        {
            AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery],
            DropPendingUpdates = true
        };

        try
        {
            // Если когда-то был включён webhook, polling молчит и кнопки не приходят.
            await _bot.DeleteWebhook(dropPendingUpdates: true, cancellationToken: stoppingToken);
            await _bot.SetMyCommands(new[]
            {
                new BotCommand { Command = "start", Description = "Меню и кнопки" },
                new BotCommand { Command = "link", Description = "Привязать аккаунт: /link КОД" },
                new BotCommand { Command = "stop", Description = "Остановить сканер" },
                new BotCommand { Command = "panic", Description = "Закрыть позиции и остановить сканер" }
            }, cancellationToken: stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Не удалось сбросить webhook / задать команды бота");
        }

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

    private static ReplyKeyboardMarkup BuildMenuKeyboard(bool isSuper)
    {
        var rows = new List<KeyboardButton[]>
        {
            new KeyboardButton[] { "📊 Открытые позиции", "📈 Статистика за день" },
            new KeyboardButton[] { "ℹ️ Статус", "🛑 Паника" }
        };
        if (isSuper)
        {
            rows.Add(new KeyboardButton[] { "👑 Статистика", "🎟 Создать промокод" });
        }
        return new ReplyKeyboardMarkup(rows) { ResizeKeyboard = true };
    }

    private async Task HandleCallbackAsync(ITelegramBotClient client, CallbackQuery cq, CancellationToken ct)
    {
        var data = cq.Data ?? string.Empty;
        if (!data.StartsWith("acc:", StringComparison.Ordinal)) return;
        var userId = await subscriptions.FindUserIdByTelegramAsync(cq.From.Id, ct);
        if (userId is null)
        {
            await client.AnswerCallbackQuery(cq.Id, "Аккаунт не привязан", cancellationToken: ct);
            return;
        }
        var session = await registry.GetAsync(userId.Value, ct);
        var (ok, message) = await session.AcceptPendingSignalAsync(data[4..], ct);
        await client.AnswerCallbackQuery(cq.Id, ok ? "Вход выполнен" : message, showAlert: !ok, cancellationToken: ct);
    }

    private async Task HandleUpdateAsync(ITelegramBotClient client, Update update, CancellationToken ct)
    {
        try
        {
            await HandleUpdateCoreAsync(client, update, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            logger.LogError(ex, "Telegram update handler failed for update {UpdateId}", update.Id);
            var chatId = update.Message?.Chat.Id;
            if (chatId is { } id)
            {
                try { await client.SendMessage(id, "Не удалось выполнить команду из-за внутренней ошибки. Попробуйте ещё раз или используйте /help.", cancellationToken: ct); }
                catch (Exception sendEx) { logger.LogWarning(sendEx, "Could not send Telegram error response"); }
            }
            if (update.CallbackQuery is { } callback)
            {
                try { await client.AnswerCallbackQuery(callback.Id, "Ошибка выполнения. Попробуйте ещё раз.", showAlert: true, cancellationToken: ct); }
                catch (Exception answerEx) { logger.LogWarning(answerEx, "Could not answer Telegram callback"); }
            }
        }
    }

    private async Task HandleUpdateCoreAsync(ITelegramBotClient client, Update update, CancellationToken ct)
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

        TelegramChats.Remember(from.Username, msg.Chat.Id);

        var trimmed = text.Trim();
        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return;

        var cmd = parts[0].ToLowerInvariant();
        var linkedUserId = await subscriptions.FindUserIdByTelegramAsync(from.Id, ct);
        var isSuper = subscriptions.IsAdmin(from.Id, from.Username)
                      || (linkedUserId is { } lu && await subscriptions.IsSuperAdminUserAsync(lu, ct));
        var kb = BuildMenuKeyboard(isSuper);

        if (cmd == "/start" && parts.Length >= 2 && parts[1].StartsWith("link_", StringComparison.OrdinalIgnoreCase))
        {
            var (_, linkMessage) = await subscriptions.LinkTelegramByCodeAsync(parts[1][5..], from.Id, from.Username, ct);
            await client.SendMessage(msg.Chat.Id, linkMessage, replyMarkup: kb, cancellationToken: ct);
            return;
        }

        if (cmd == "/start" || cmd == "/help")
        {
            var help = "ApexFutures Bot\n\n" +
                       "/link КОД — привязать Telegram к аккаунту\n" +
                       "Открытые позиции — список активных позиций\n" +
                       "Статистика за день — итоги сделок за сегодня (UTC)\n" +
                       "/stop — остановить сканер\n" +
                       "/panic — закрыть позиции и остановить сканер";
            if (isSuper)
                help += "\n\nСуперпользователь:\n" +
                        "Статистика — общая статистика системы\n" +
                        "Создать промокод [скидка%] [активаций] — создать промокод на ApexFutures+\n" +
                        "/grant логин|tg_id [1|7|30] — выдать ApexFutures+";

            await client.SendMessage(msg.Chat.Id, help, replyMarkup: kb, cancellationToken: ct);
            return;
        }

        if (cmd == "/link")
        {
            if (parts.Length < 2)
            {
                await client.SendMessage(msg.Chat.Id, "Формат: /link КОД", replyMarkup: kb, cancellationToken: ct);
                return;
            }
            var (_, message) = await subscriptions.LinkTelegramByCodeAsync(parts[1], from.Id, from.Username, ct);
            await client.SendMessage(msg.Chat.Id, message, replyMarkup: kb, cancellationToken: ct);
            return;
        }

        // ReplyKeyboard may return the exact caption or a text variant without emoji.
        var isOpenPositions = cmd is "/positions" or "/pos"
                              || trimmed.Contains("Открытые позиции", StringComparison.OrdinalIgnoreCase);
        var isDayStats = cmd is "/day" or "/today"
                         || trimmed.Contains("Статистика за день", StringComparison.OrdinalIgnoreCase);
        var isStatus = cmd == "/status" || trimmed.Contains("Статус", StringComparison.OrdinalIgnoreCase);
        var isPanic = cmd == "/panic" || trimmed.Contains("Паника", StringComparison.OrdinalIgnoreCase);

        if (isOpenPositions || isDayStats || isStatus || isPanic || cmd == "/stop")
        {
            if (linkedUserId is null)
            {
                await client.SendMessage(msg.Chat.Id, "Аккаунт не привязан. Используйте /link КОД.", replyMarkup: kb, cancellationToken: ct);
                return;
            }

            var session = await registry.GetAsync(linkedUserId.Value, ct);
            if (cmd == "/stop")
            {
                session.IsScannerActive = false;
                await session.PersistScannerStateAsync(false, ct);
                await client.SendMessage(msg.Chat.Id, "Сканер остановлен.", replyMarkup: kb, cancellationToken: ct);
            }
            else if (isPanic)
            {
                session.IsScannerActive = false;
                await session.PersistScannerStateAsync(false, ct);
                var symbols = session.GetOpenPositions().Keys.ToList();
                await Task.WhenAll(symbols.Select(symbol => session.ClosePositionAsync(symbol, "Panic", ct)));
                await client.SendMessage(msg.Chat.Id, $"Сканер остановлен, закрыто позиций: {symbols.Count}", replyMarkup: kb, cancellationToken: ct);
            }
            else if (isOpenPositions)
            {
                var positions = session.GetOpenPositions().Values.ToList();
                if (positions.Count == 0)
                {
                    await client.SendMessage(msg.Chat.Id, "Открытых позиций сейчас нет.", replyMarkup: kb, cancellationToken: ct);
                }
                else
                {
                    var lines = positions.Select(p => string.Format(CultureInfo.InvariantCulture,
                        "{0} {1} | Вход: {2} | SL: {3} | TP: {4}",
                        p.Side == "Buy" ? "LONG" : "SHORT", p.Symbol, p.EntryPrice, p.StopLoss, p.TakeProfit));
                    await client.SendMessage(msg.Chat.Id, "Открытые позиции:\n" + string.Join("\n", lines), replyMarkup: kb, cancellationToken: ct);
                }
            }
            else if (isDayStats)
            {
                using var scope = scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var dayStart = DateTime.UtcNow.Date;
                var dayEnd = dayStart.AddDays(1);
                var dayTrades = await db.Trades.AsNoTracking()
                    .Where(t => t.UserId == linkedUserId.Value && t.OpenedAt >= dayStart && t.OpenedAt < dayEnd)
                    .ToListAsync(ct);

                var closed = dayTrades.Where(t => t.ClosedAt != null && t.Pnl != null).ToList();
                var pnl = closed.Sum(t => t.Pnl!.Value);
                var wins = closed.Count(t => t.Pnl!.Value > 0);
                var winrate = closed.Count > 0 ? Math.Round(wins * 100.0 / closed.Count, 1) : 0.0;

                var report = string.Format(CultureInfo.InvariantCulture,
                    "Статистика за день ({0:dd.MM.yyyy} UTC):\nВсего сделок: {1}\nЗакрыто: {2}\nВинрейт: {3}%\nPnL: {4:+0.00;-0.00;0.00} USDT",
                    dayStart, dayTrades.Count, closed.Count, winrate, pnl);
                await client.SendMessage(msg.Chat.Id, report, replyMarkup: kb, cancellationToken: ct);
            }
            else
            {
                var positions = session.GetOpenPositions().Values.ToList();
                var hasPlus = await subscriptions.HasPlusAsync(linkedUserId.Value, ct);
                var (_, usedToday, _) = await subscriptions.CheckDailyTradeLimitAsync(linkedUserId.Value, ct);
                var limitLine = hasPlus
                    ? "Лимит сделок: безлимит (ApexFutures+)"
                    : $"Лимит сделок сегодня: {usedToday}/{SubscriptionService.FreeDailyTradeLimit}";
                var status = $"Режим: {(session.IsLive ? "LIVE" : "PAPER")}\n" +
                             $"Сканер: {(session.IsScannerActive ? "работает" : "остановлен")}\n" +
                             $"Открытых позиций: {positions.Count}\n" +
                             limitLine;
                await client.SendMessage(msg.Chat.Id, status, replyMarkup: kb, cancellationToken: ct);
            }
            return;
        }

        if (!isSuper)
            return;

        var isSuperStats = cmd == "/stats"
                             || trimmed.Equals("👑 Статистика", StringComparison.OrdinalIgnoreCase)
                             || trimmed.Equals("статистика", StringComparison.OrdinalIgnoreCase);
        var isCreatePromo = cmd is "/promo" or "/createpromo"
                              || trimmed.Contains("Создать промокод", StringComparison.OrdinalIgnoreCase);

        if (cmd == "/grant" && parts.Length >= 2)
        {
            var target = parts[1];
            var days = parts.Length >= 3 && int.TryParse(parts[2], out var d) ? d : 30;
            var (_, message) = await subscriptions.GrantPlanAsync(linkedUserId ?? 0, target, days, ct);
            await client.SendMessage(msg.Chat.Id, message, replyMarkup: kb, cancellationToken: ct);
        }
        else if (isCreatePromo)
        {
            var numericTokens = parts
                .Select(p => p.Trim().TrimEnd('%'))
                .Select(p => decimal.TryParse(p, NumberStyles.Number, CultureInfo.InvariantCulture, out var val) ? (decimal?)val : null)
                .Where(v => v.HasValue)
                .Select(v => v!.Value)
                .ToList();

            var discount = numericTokens.Count >= 1 ? numericTokens[0] : 20m;
            var uses = numericTokens.Count >= 2 ? Math.Max(1, (int)Math.Round(numericTokens[1])) : 1;

            var (_, message, _) = await subscriptions.CreateGeneratedPromoAsync(discount, uses, 30, null, ct);
            await client.SendMessage(msg.Chat.Id, message, replyMarkup: kb, cancellationToken: ct);
        }
        else if (isSuperStats)
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var users = await db.Users.AsNoTracking().ToListAsync(ct);
            var activePlus = users.Count(u => u.HasActiveSubscription);
            var dayStart = DateTime.UtcNow.Date;
            var dayTradesCount = await db.Trades.AsNoTracking().CountAsync(t => t.OpenedAt >= dayStart, ct);
            var (wipeUsed, wipeRemaining, wipeLocked) = await ResetDataHelper.GetStatusAsync(db, ct);

            await client.SendMessage(msg.Chat.Id,
                $"Статистика суперпользователя:\n" +
                $"Пользователей: {users.Count}\n" +
                $"Активных ApexFutures+: {activePlus}\n" +
                $"Сделок за сегодня: {dayTradesCount}\n" +
                $"Активных сканеров: {registry.ActiveScanners}\n" +
                $"Открытых позиций: {registry.OpenPositionsTotal}\n" +
                $"Стирание данных: {wipeUsed}/{ResetDataHelper.MaxResetUses} (осталось: {wipeRemaining}, {(wipeLocked ? "заблокировано" : "доступно")})",
                replyMarkup: kb, cancellationToken: ct);
        }
    }

    private Task HandleErrorAsync(ITelegramBotClient client, Exception ex, CancellationToken ct)
    {
        logger.LogWarning("Telegram polling error: {Message}", ex.Message);
        return Task.CompletedTask;
    }

    private Task NotifyOpenedAsync(long userId, Position pos, CancellationToken ct)
    {
        var side = pos.Side == "Buy" ? "LONG" : "SHORT";
        var text = string.Format(CultureInfo.InvariantCulture,
            "[{0}] {1} {2} | Ранг {3}\nВход: {4} | SL: {5} | TP: {6}\n{7}",
            pos.IsPaper ? "PAPER" : "LIVE", side, pos.Symbol, pos.Rank, pos.EntryPrice, pos.StopLoss, pos.TakeProfit, pos.Reason);
        return SendToUserAsync(userId, text, ct, executions: true);
    }

    private Task NotifyClosedAsync(long userId, Position pos, CancellationToken ct)
    {
        var text = string.Format(CultureInfo.InvariantCulture,
            "[{0}] ЗАКРЫТА {1} ({2}) | Ранг {3}",
            pos.IsPaper ? "PAPER" : "LIVE", pos.Symbol, pos.Side, pos.Rank);
        return SendToUserAsync(userId, text, ct, executions: true);
    }

    private async Task NotifyQueuedAsync(long userId, PendingSignalItem item, CancellationToken ct)
    {
        var s = item.Signal;
        var side = s.Side == "Buy" ? "LONG" : "SHORT";
        var text = string.Format(CultureInfo.InvariantCulture,
            "Новый сетап | Ранг {0}\n{1} {2}\nВход: {3} | SL: {4} | TP: {5}\n{6}",
            s.Rank, side, s.Symbol, s.EntryPrice, s.StopLoss, s.TakeProfit, s.Reason);
        decimal risk = 0m;
        try { risk = (await registry.GetAsync(userId, ct)).PreviewRiskUsdt(s.Side, s.Rank); } catch { }
        var label = string.Format(CultureInfo.InvariantCulture, "Войти ({0:F2}$)", risk);
        var markup = new InlineKeyboardMarkup(InlineKeyboardButton.WithCallbackData(label, "acc:" + item.Id));
        await SendToUserAsync(userId, text, ct, executions: false, markup);
    }

    private async Task SendToUserAsync(long userId, string text, CancellationToken ct, bool executions, InlineKeyboardMarkup? markup = null)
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
