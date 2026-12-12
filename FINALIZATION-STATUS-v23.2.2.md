# ApexFutures v23.2.2 — аудит перед финализацией

Дата проверки: 2026-12-12  
Базовый проект: `ApexFutures-v23.2.2-theme-token-fix.zip`  
Статус: **НЕ ФИНАЛЬНЫЙ РЕЛИЗ. Это проверенный статический checkpoint.**

## Что проверено непосредственно

- Архив v23.2.2 читается; ZIP целостен.
- `ApexFutures.csproj`: `TargetFramework=net10.0`, `Version=23.2.2`, `AssemblyVersion=23.2.2.0`, `FileVersion=23.2.2.0`.
- `tools/validate_release.py`: 35/35 статических проверок PASS.
- `node --check`: 8/8 JavaScript-файлов PASS.
- Структурная проверка вложенности HTML и баланс CSS-блоков PASS (это не браузерный тест).
- `appsettings.json`: `TRADING_ENABLED=false`, `BYBIT_TESTNET=true`; три дополнительных генератора выключены по умолчанию.
- Встроенный validator подтверждает: Bybit order history, пагинацию свечей, терминальные статусы no-fill/partial-cancel, reconciliation active+historical orders, mode-scoped execution ledger, WebSocket telemetry, account/mode/symbol keying в RiskLockManager, signal freshness/dedup/conflict gate и fail-closed coordinator.

## Критические функциональные пробелы по MEGA ROADMAP

### P0 — блокирует подключение автоматического исполнения стратегий

1. `StrategyCoordinator` получает только глобальные market events. `Publish()` намеренно не вызывает `OnSignal`, если нет подтверждённого user/account/trading-mode контекста. Сейчас безопасный отказ предотвращает случайное исполнение, но это также означает, что генераторы не доведены до пользовательского execution pipeline.
2. Нет сквозного контракта signal intent с user, account, mode, strategy, symbol, direction, expiry, idempotency key и trace ID.
3. Нет доказательства, что каждая стратегия проходит один и тот же account-aware risk gate, reservation, order lifecycle и reconciliation.
4. `RiskLockManager` — in-memory singleton. Он не переживает рестарт и сам по себе не является durable reservation/position lock. Нужна согласованная БД-модель и атомарные операции.
5. Восстановление локальных позиций после рестарта не равнозначно полной сверке всех открытых Bybit orders/positions, pending intents и защитных ордеров.

### P1 — обязательные продуктовые требования

6. Per-user/per-account/per-mode переключатели четырёх стратегий отсутствуют. `Program.cs` регистрирует дополнительные `Options` singleton; `GetStateAsync` читает глобальные `Enabled` flags. Изменять эти singleton из UI нельзя.
7. Нет полного набора четырёх версионируемых пресетов Conservative/Balanced/Aggressive/Custom с диапазонами, миграцией, фактическим применением и аудитом изменений.
8. Нет подтверждённых replay/out-of-sample/regression тестов четырёх алгоритмов и измеримых критериев качества сигналов.
9. Централизованный риск-контур для всех четырёх стратегий не подтверждён; нужны account-level exposure, max positions, leverage/margin/liquidation checks, daily loss, loss streak, emergency stop и отдельная политика управления уже открытыми позициями.
10. Полная аналитика signal→intent→order→execution→position→PnL с разрезами strategy/account/mode и диагностический экспорт не подтверждены.
11. One-way `positionIdx=0` зафиксирован; hedge-mode явно не реализован и должен быть либо реализован с тестами, либо чётко запрещён/описан.

### P2 — выпуск и эксплуатация

12. В ZIP отсутствует полноценный C# test project. Нет unit/integration/concurrency/recovery/migration/security тестов.
13. Не выполнены browser/e2e проверки тем, повторного входа, адаптивности, вкладки обновлений и ошибок API.
14. Не выполнены Bybit Demo проверки ордеров, partial fills, cancel/reject, timeout ambiguity, protective orders, reconnect и restart recovery.
15. Не выполнены soak/performance/load проверки CPU, памяти, latency, SQLite growth и graceful shutdown.
16. Нет подтверждённого clean `dotnet restore/build/test`; в текущей среде команда `dotnet` отсутствует.
17. Установка/обновление/backup/restore инструкции требуют завершения и практической проверки.

## Реализация в текущем пакете (без включения исполнения)

- Добавлен `Trading/StrategyExecutionContext.cs`: единый неизменяемый контекст намерения стратегии с UserId, AccountId, TradingMode, Strategy, Symbol, Side, UTC-временами, expiry, idempotency key и trace ID.
- Контекст имеет fail-closed валидацию: обязательные tenant/account/mode поля, допустимые enum, формат символа/стороны, UTC, максимальный срок жизни 2 минуты, проверка истечения, ограничение размеров ключей.
- `RiskLockManager` дополнительно отклоняет некорректные account/symbol/strategy/mode при резервировании и освобождении.
- Это безопасный строительный блок, а не завершённый execution pipeline: контекст ещё не создаётся из аутентифицированного запроса и не сохраняется в БД; order placement намеренно не подключён.

## Результаты текущей среды

| Проверка | Результат |
|---|---|
| ZIP integrity | PASS |
| Release validator | 35/35 PASS |
| JavaScript syntax | 8/8 PASS |
| HTML structural smoke check | PASS; не браузерная проверка |
| CSS brace checks | 3/3 PASS |
| .NET 10 restore/build/test | BLOCKED: `dotnet` отсутствует |
| Browser/e2e | NOT RUN |
| Bybit Demo integration/soak | NOT RUN; credentials/runtime не предоставлены |
| LIVE | NOT ENABLED; не тестировался |

## Безопасность

- `TRADING_ENABLED=false` сохранено.
- `BYBIT_TESTNET=true` сохранено.
- Дополнительные стратегии выключены по умолчанию.
- Не отправлялись и не отменялись реальные ордера.
- LIVE не включался.

## Решение о статусе

**v23.2.2 нельзя маркировать как финальный торговый релиз.** Статические проверки проходят, но P0/P1 блокеры остаются, а ключевые критерии P2 не проверены. Удалять fail-closed защиту или подключать стратегии к исполнению до завершения контекстного маршрута, durable risk reservation, lifecycle и тестов небезопасно.

Следующий безопасный пакет реализации должен закрывать P0 целиком: единый контекст сигнала → пользовательская маршрутизация → настройки разрешения стратегии → атомарный account/mode/symbol reservation → общий риск-контур → идемпотентный order intent → подтверждение/сверка биржи → освобождение reservation. После этого — P1 пользовательские пресеты/аналитика и P2 автоматические, Demo и нагрузочные проверки.

## Воспроизводимость

Из корня `af/`:

```bash
python3 tools/validate_release.py
for f in wwwroot/*.js; do node --check "$f" || exit 1; done

dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release
```

Последние три команды здесь не выполнялись: SDK отсутствует. Их результаты нельзя считать PASS.
