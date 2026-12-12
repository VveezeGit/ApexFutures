# ApexFutures — итоговый аудит перед выпуском

**Дата проверки:** 2026-12-12  
**Версия в исходном `ApexFutures.csproj`:** 23.2.2  
**Статус:** FINAL HANDOFF / RELEASE BLOCKED — не сертифицированный production trading release.

## Что находится в архиве

Это полный исходный проект из переданного checkpoint `ApexFutures-v23.2.3-dev-execution-context.zip` с добавленным настоящим отчётом о готовности. Версия сборки в проекте осталась `23.2.2` — имя предыдущего dev-архива не соответствовало версии в `.csproj`, поэтому версия не повышалась искусственно.

## Проверки, выполненные в этой среде

- ZIP исходного checkpoint: целостен (`ZipFile.testzip()` вернул `None`).
- `python tools/validate_release.py`: **35/35 PASS**.
- `node --check` для `wwwroot/*.js`: **8/8 PASS**.
- CSS brace checks: **3/3 PASS**.
- Проверены безопасные значения конфигурации: `TRADING_ENABLED=false`, `BYBIT_TESTNET=true`.
- В `appsettings.json` секреты не заполнены; требуется предоставить их через уже настроенное окружение пользователя.

## Блокирующие проверки и функциональные пробелы

1. В этой среде нет .NET SDK (`dotnet: command not found`), поэтому `dotnet restore`, `dotnet build` и `dotnet test` не запускались.
2. В архиве отсутствует отдельный C# test project / solution с unit, integration, concurrency и recovery tests.
3. `StrategyExecutionContext` реализован как контракт/валидатор, но `StrategyCoordinator` не передаёт его в реальный пользовательский execution handler. Координатор намеренно fail-closed и не отправляет сигналы на исполнение без подтверждённого user/account/trading-mode контекста.
4. Дополнительные стратегии создаются из глобальных `IOptions`-подобных singleton-настроек в `Program.cs`; полноценные per-user/per-account переключатели и сохранённые пресеты не подтверждены.
5. `RiskLockManager` хранит reservation в `ConcurrentDictionary` процесса. Ключи разделены по account/mode/symbol, но блокировки не переживают рестарт и не являются durable DB reservation.
6. Полный общий риск-контур всех четырёх стратегий, атомарный idempotent intent → order → execution → position lifecycle и восстановление после перезапуска не подтверждены сквозными тестами.
7. Bybit Demo, браузер/e2e, миграции на пользовательской БД, reconnect/soak, нагрузочные тесты и backup/restore не выполнялись в этой среде.

## Безопасность

- LIVE не включался.
- `TRADING_ENABLED=false`.
- `BYBIT_TESTNET=true`.
- Три дополнительных генератора выключены в `appsettings.json` по умолчанию.
- Не отправлялись и не отменялись ордера.
- Fail-closed в `StrategyCoordinator` сохранён. Не обходить его и не включать автоматическое исполнение до подключения tenant/account/mode context, durable reservation, общего risk gate, order lifecycle и успешных Demo-проверок.

## Воспроизводимые команды

Из каталога `af/`:

```bash
python tools/validate_release.py
for f in wwwroot/*.js; do node --check "$f" || exit 1; done
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release
```

Последние три команды необходимо выполнить в окружении с .NET 10 SDK. После этого отдельно выполнить миграционные и интеграционные проверки на копии пользовательской БД и Bybit Demo. Наличие настроенной инфраструктуры на стороне пользователя принято как условие, но её доступность из этой среды не предполагается.

## Решение

Архив содержит проверенный исходный checkpoint и результаты статического аудита. **Он не объявляется финальным production-релизом торгового движка.** Для такого статуса остаются обязательными перечисленные функциональные работы и проверки. Нельзя считать отсутствие ошибок статического валидатора доказательством корректности исполнения ордеров или сохранности аккаунтной изоляции.
