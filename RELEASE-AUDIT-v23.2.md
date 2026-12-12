# ApexFutures v23.2.0 — фактический аудит и результаты проверок

Дата: 2026-12-12  
Исходный архив: `ApexFutures-v23.1-batch.zip`  
Профиль результата: **engineering checkpoint; не финальный торговый релиз**  
Целевой framework: .NET 10

## 1. Входной архив и состав

- ZIP открыт; `ZipFile.testzip()` вернул `None`.
- В архиве 78 записей, извлечено 66 файлов проекта.
- Найдены ASP.NET Core backend, SQLite/PostgreSQL слой, Bybit REST/WebSocket,
  Trading Engine, четыре алгоритмических направления, веб-интерфейс и инструменты проверки.
- Полноценный C# test project в архиве не обнаружен.
- В проекте не обнаружены `TODO`, `NotImplementedException` или `NotSupportedException`
  по простому поиску. Это не доказывает полноту функций.

## 2. Сверка MEGA ROADMAP

| Этап | Статус | Фактический вывод |
|---|---|---|
| Этап 0 — аудит | Проверен в этой сессии | Архив и структура проверены; аудит ниже фиксирует реальные пробелы. |
| v15 — темы/UI/адаптивность | Частично реализовано | История v15 описывает CSS-переменные и разделение истории ЗБТ; браузерные проверки тем, повторного входа и адаптивности не выполнялись. |
| v16 — переключатели стратегий | Не реализовано | `/api/state` показывает три дополнительных флага из глобальных singleton options. Per-user переключателей и контекстного применения нет. |
| v17 — пресеты | Не подтверждено / не завершено | Есть пользовательские параметры основного сканера в `PrefsJson`; полноценные профили четырёх алгоритмов с валидацией, версионированием и применением не обнаружены. |
| Этап 4 — четыре алгоритма | Частично реализовано | Три дополнительных signal-generator класса и основной BTC/Z-Score контур существуют. Регрессионных, replay и out-of-sample тестов нет в составе проекта. |
| v18 — Signal Coordinator | Частично реализовано | Есть общий market-level gate, возраст сигнала, дедупликация и краткосрочный конфликт сторон. Нет единого пользовательского сигнального маршрута и измеримого настраиваемого арбитража. |
| v19 — Order Lifecycle | Частично реализовано | Есть PendingOrders, ExchangeExecutions, order history, execution import и reconciliation. Полнота обработки/восстановления не подтверждена тестами и Demo. |
| v20 — Risk Management | Частично реализовано | В `TraderService` существуют риск-бюджет, ограничения и SL/TP. Общий risk gate для всех четырёх стратегий не подключён. |
| Bybit REST/WebSocket | Частично реализовано | Есть reconnect/backoff, freshness telemetry, пагинация и обработка истории; внешние проверки API, rate limits и сетевых отказов не выполнялись. |
| v21 — аналитика | Частично реализовано | Есть backtest и часть статистики/журналов. Полная статистика сигнал→исполнение и PnL по каждой стратегии/режиму не подтверждена. |
| v21 — диагностика | Частично реализовано | Есть scanner logs, audit/logging и WebSocket telemetry. Полный поиск/экспорт/ротация и мониторинг не подтверждены. |
| v20–v22 — безопасность | Частично реализовано | Есть JWT, rate limiting, шифрование ключей, пользовательские сессии. Полные security и cross-tenant тесты отсутствуют. |
| v22 — автотесты | Не реализовано/не проверено | Полный unit/integration/concurrency test suite отсутствует. |
| v22 — Bybit Demo | Не проверено | Нет подтверждения доступа к Demo credentials и фактического прогона ордеров. |
| v22–v23 — производительность | Не проверено | Нет benchmark, soak test, memory/CPU и SQLite growth результатов. |
| v23 — релиз | Частично реализовано | Есть release validator, changelog и testnet checklist. Не подтверждены чистая .NET сборка и инструкции полного install/upgrade/restore. |
| Вкладка «Обновления» | Структурно реализовано, проверка частичная | В `index.html` есть два раздела «Бета / 1 ЗБТ» и «Подготовка ко 2 ЗБТ»; сохранность контента подтверждалась историческим changelog, но отдельное сравнение с предыдущим пакетом v23.1 здесь не выполнялось. |

## 3. Изменение кода v23.2.0

### Fail-closed граница Signal Coordinator

Аудит выявил опасную архитектурную предпосылку: market-level `StrategyCoordinator` не получает
аутентифицированный user ID, account ID и TradingMode, но при подключении обработчика мог бы
использовать совместимую блокировку default/Paper. Это не обеспечивает account isolation.

Изменено:
- coordinator не вызывает callback исполнения без user/account/trading-mode context;
- отказ журналируется и виден в логах;
- не создаётся default/Paper lock для сигнала, не имеющего торгового контекста.

Это **не завершает v18**. Следующий корректный шаг — контекстный контракт, маршрутизация на пользователя/аккаунт,
проверка пользовательских разрешений, атомарный account+mode+symbol reservation и только затем execution adapter.

### Проверки релизного validator

Встроенный `tools/validate_release.py` дополнен проверкой структуры HTML и баланса CSS-блоков.
Проверка coordinator теперь требует fail-closed поведение вместо default-context callback.

## 4. Результаты фактически выполненных проверок

| Проверка | Результат |
|---|---|
| ZIP integrity исходного архива | PASS |
| `python3 tools/validate_release.py` после изменений | Выполнено; см. число проверок в приложенном `VALIDATION-RESULTS.txt` |
| `node --check` для всех `wwwroot/*.js` | 8 файлов, PASS |
| HTML tag nesting smoke check | PASS |
| CSS `{}` balance для всех CSS | 3 файла, PASS |
| .NET 10 `dotnet restore/build` | НЕ ЗАПУЩЕНО — `dotnet` отсутствует |
| C# Unit Tests | НЕ ЗАПУЩЕНО — SDK и test project отсутствуют |
| Integration/Concurrency/Recovery Tests | НЕ ЗАПУЩЕНО |
| Migration tests SQLite/PostgreSQL | НЕ ЗАПУЩЕНО |
| Browser/UI responsive tests | НЕ ЗАПУЩЕНО |
| Bybit Demo orders / 24h soak | НЕ ЗАПУЩЕНО — нет подтверждённого Demo runtime/credentials |
| Load/performance tests | НЕ ЗАПУЩЕНО |

HTML/CSS проверки — структурные smoke checks, не полноценная валидация браузерного рендеринга.

## 5. Оставшиеся блокирующие работы

1. Per-user/per-account/per-mode настройки включения четырёх стратегий; не менять singleton options по пользовательской команде.
2. Реальные серверные endpoints чтения/изменения переключателей с валидацией, concurrency control и audit history.
3. Реальные Conservative/Balanced/Aggressive/Custom профили для каждого алгоритма, параметрические схемы и тесты фактического влияния.
4. Единый signal contract с user/account/mode/instrument, приоритетами, арбитражем, idempotency и метриками.
5. Интеграция BTC/Z-Score и трёх дополнительных генераторов в единый контекстный coordinator.
6. Полный account-aware risk/position lock и восстановление reservation из Bybit positions/orders.
7. Полный ордерный lifecycle с terminal history, partial fill/cancel, timeout ambiguity, protective orders, manual exchange actions и restart recovery.
8. Согласованная позиционная модель; hedge-mode в текущем виде явно не поддержан (one-way `positionIdx=0`).
9. Централизованный риск-контур для всех стратегий, emergency stop и отдельная политика уже открытых позиций.
10. Полная аналитика и аудит по стратегиям, аккаунтам и режимам.
11. C# unit/integration/concurrency suites и migration tests.
12. Browser, security, performance и Bybit Demo/soak validation.
13. Завершение install/upgrade/backup/restore документации.

## 6. Безопасность

- `TRADING_ENABLED=false` сохранено.
- `BYBIT_TESTNET=true` сохранено.
- Все дополнительные стратегии остаются глобально выключенными в appsettings по умолчанию.
- LIVE не включался и не тестировался.
- Внешние ордера не отправлялись и не отменялись.

**Итог:** v23.2.0 — проверяемый инженерный checkpoint с одной защитной правкой и расширенными статическими проверками. MEGA ROADMAP не завершён; торговое использование и LIVE-релиз не сертифицированы.
