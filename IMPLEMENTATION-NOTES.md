# ApexFutures refactor status

## Included in this patch
- Removed the Binance lead/lag test service, its admin endpoints, DI registration and UI panel.
- Corrected/retained the Bybit V5 public Linear WebSocket URL from `BybitOptions`.
- Extended the existing single WebSocket feed to subscribe to both `publicTrade.{symbol}` and `tickers.{symbol}`.
- Added market trade side/timestamp parsing and ticker fields needed by the two strategy detectors.
- Added `RiskLockManager`, impulse-reversal and post-funding signal detectors, a shared strategy coordinator and Bybit server clock synchronization using `/v5/market/time`.
- Wired strategy market-data handlers into the existing `TradingEngine` feed lifecycle.

## Important incomplete items — do not enable LIVE
This is an integration foundation, not a production-ready automated execution release:
- Signals are detected but are not yet routed to per-user PAPER/DEMO/LIVE order execution. Existing Bybit order methods are available in `BybitRestClient`, but strategy-specific sizing, order placement/cancel/replace, fill reconciliation and exit supervision have not been connected.
- `RiskLockManager` currently arbitrates the two new strategy signal paths only. The existing per-user BTC-deviation strategy and persisted/open Bybit positions are not yet registered with it, so the requested cross-strategy/global lock guarantee is not complete.
- Strategy options are registered with safe defaults (`Enabled = false`) but no authenticated configuration endpoints/UI controls, statistics/PnL views or commission-aware strategy backtests have been added.
- The impulse-reversal detector now calculates its volume reference from completed, non-overlapping 2-second buckets. This still requires validation against recorded trade streams and does not by itself establish the full decay/velocity filter specified for production.
- The funding detector is a signal prototype. Validate funding sign/settlement behavior and price reaction on Bybit demo data before any live deployment.

The application should be built and tested with the .NET 10 SDK. This environment did not contain `dotnet`, so compilation could not be verified here.


## Naming and interface language
- User-facing strategy names are **Отклонение относительно BTC**, **Импульсный разворот** and **Постфандинговая реакция**.
- Internal strategy types were renamed to `ImpulseReversal*` and `PostFundingReaction*` to remove informal trading slang from the codebase.
- Interface copy uses neutral technical terminology and avoids promotional or anthropomorphic wording.


## Additional development pass
- Added `RangeExpansionStrategy` as a fourth, optional signal module. It requires a sufficiently long observed compression window, a narrow price range and a volume-confirmed breakout. Disabled by default.
- Fixed post-funding event tracking by preserving the pre-settlement funding timestamp/rate/price snapshot even when Bybit advances `nextFundingTime` immediately after settlement.
- Removed the preset/profile selector and its JavaScript logic while retaining individual risk, timeframe and filter settings.
- Added a strategy-module register to the settings page. It explicitly states that these signal modules are not yet wired to automated order execution.
- Hardened symbol normalization in `RiskLockManager`. This remains a process-level signal mutex, not yet an account-scoped lock shared with the existing BTC-deviation position lifecycle.


## Текущая итерация (раунд 19)

1. Bybit ticker stream обрабатывается как snapshot + delta. В `BybitWebSocketFeed` хранится последнее состояние тикера по каждому символу; отсутствующие поля в сообщении обновления не заменяют текущие значения нулями.
2. `ImpulseReversalStrategy` использует 30 предыдущих завершённых 2-секундных корзин как baseline, подтверждает всплеск агрессивного объёма, отслеживает peak/current notional на 500-мс окнах и требует затухания потока и отката от экстремума.
3. `PostFundingReactionStrategy` ранжирует кандидатов по `abs(fundingRate)` и допускает сигнал только для верхних одного-двух контрактов с тем же settlement timestamp.
4. Настройки модулей находятся в `appsettings.json` → `Strategies`. Все модули выключены по умолчанию. Включение детектора означает только генерацию/логирование сигнала, не размещение ордера.
5. До реального исполнения необходимо реализовать account-scoped lock registry, восстановление состояния с Bybit, idempotent order lifecycle, exit manager, replay-тесты и отдельные UI-контролы.

6. `/api/state` отдаёт `strategyModules` с конфигурационным статусом и счётчиками детекторов. Страница «Стратегия» отображает динамические статусы «Сбор сигналов» / «Выключен» и накопленное число сигналов. Переключение из UI намеренно не предоставлено: включение пока требует серверной конфигурации и перезапуска, поскольку это глобальные singleton-модули, а не индивидуальные пользовательские настройки.
