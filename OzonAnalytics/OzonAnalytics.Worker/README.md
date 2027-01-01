# OzonAnalytics.Worker

Фоновый сервис, который по расписанию синхронизирует заказы магазинов из Ozon в PostgreSQL. Работает отдельным процессом, но использует те же сервисы слоя `Application`, что и API (`ISyncOrchestrationService`), поэтому логика синхронизации не дублируется.

## Зачем он нужен

Раньше синхронизация запускалась только вручную через `POST /api/v1/shops/{shopId}/sync`. Worker делает то же самое автоматически: раз в N минут обходит все активные магазины и обновляет их заказы. API при этом продолжает работать независимо — падение Worker'а не роняет API.

## Как устроен проход

```
каждые N минут (PeriodicTimer)
  └─ создать DI-scope на проход
      ├─ закрыть зависшие синхронизации: IStaleSyncReaper.ReapAsync
      │    (логи старше 2 × Sync:LockTtlMinutes без живого лока → Failed, магазин → Ready/Pending)
      ├─ получить список магазинов: IsActive = true AND OzonApiKeyIsExpired = false
      └─ для каждого магазина (последовательно):
           ├─ взять Redis-лок sync-lock:<shopId>   (SET NX, TTL = Sync:LockTtlMinutes)
           ├─ Status = Syncing
           ├─ создать SyncLog (InProcces)
           ├─ синхронизировать заказы и товары через ISyncOrchestrationService
           │    (страницы до Sync:MaxPages, транзакция на каждую страницу;
           │     SyncLockLease продлевает лок каждые ttl / 3)
           ├─ Status = Ready, LastSyncedAt, SyncLog = Success + OrdersSynced
           ├─ освободить лок (Lua: удалить, если токен совпадает)
           └─ при ошибке: Status = Error, SyncLog = Failed + ErrorMessage
      └─ записать итог: Синхронизировано / пропущено / упало
  └─ ждать следующий тик
```

Перед обходом магазинов Worker вызывает `IStaleSyncReaper.ReapAsync`: если предыдущий процесс упал, оставив магазин в `Syncing` и лог в `InProcces`, а лок в Redis уже истёк, рипер возвращает магазин в `Ready`/`Pending` и закрывает лог как `Failed`.

Магазины обходятся **по одному**, без параллелизма: так проще и безопаснее для лимитов Ozon API. Если магазинов станет много, следующий шаг — `Parallel.ForEachAsync` с ограничением степени параллелизма.

## Поведение при ошибках

| Ситуация | Что делает Worker | Счётчик |
|---|---|---|
| Всё прошло | `Status = Ready`, `SyncLog = Success` | `Синхронизировано` |
| `ConflictException` (лок занят другим процессом или потерян во время синхронизации) | пишет в лог «пропущен», ничего не ломает; при потере лока магазин остаётся `Syncing`, а лог закрывает `StaleSyncReaper` на следующем проходе | `пропущено` |
| Любое другое исключение (битый ключ, ошибка БД, Ozon вернул ошибку) | `Status = Error`, `SyncLog = Failed`, логирует стектрейс | `упало` |
| `OperationCanceledException` | штатная остановка хоста, проход прерывается | — |
| Ошибка вне цикла по магазинам (например, не удалось получить список) | логирует «Ошибка при выполнении прохода», ждёт следующий интервал | — |

Важно: **магазин со статусом `Error` всё равно попадает в следующий проход** — фильтр смотрит только на `IsActive` и `OzonApiKeyIsExpired`. Это сделано намеренно: после исправления причины (например, продления ключа) магазин должен восстановиться сам.

## Конфигурация

Секция `Worker` в `appsettings.json`:

```json
{
  "Worker": {
    "SyncIntervalMinutes": 180
  }
}
```

| Параметр | По умолчанию | Описание |
|---|---|---|
| `Worker:SyncIntervalMinutes` | `180` (1–1440) | Интервал между проходами. В `appsettings.Development.json` — `1` минута |

Остальные секции — общие с API:

| Секция | Зачем Worker'у |
|---|---|
| `ConnectionStrings:DefaultConnection` | PostgreSQL: магазины, заказы, `SyncLogs`, ключи DataProtection |
| `Redis:ConnectionStrings` | лок синхронизации |
| `Ozon:UseFake` | `true` — `FakeOzonClient` без реального ключа Ozon |
| `Ozon:Resilience:*` | ретраи на `429`/`5xx`, `Retry-After` и таймауты запросов к Ozon (по умолчанию — значения из `OzonResilienceOptions`) |
| `Sync:LockTtlMinutes` | TTL лока (по умолчанию 10 минут) |
| `Sync:MaxPages` | максимум страниц за один запуск синхронизации (по умолчанию 200) |

Числовые опции валидируются при старте (`ValidateOnStart`): значение вне диапазона приводит к `OptionsValidationException` ещё до первого прохода.

## Общее кольцо ключей DataProtection

API-ключи магазинов шифруются через `IDataProtectionProvider` и хранятся в `Shops.OzonApiKeyEncrypted`. Чтобы Worker мог их расшифровать, он должен использовать **то же кольцо ключей**, что и API:

- имя приложения — `OzonAnalytics` (`AddProtectionData`);
- ключи хранятся в таблице `DataProtectionKeys` (миграция `AddDataProtectionKeys`).

Если имя приложения или хранилище ключей разойдутся, Worker начнёт падать на расшифровке:

```
CryptographicException: The payload was invalid
```

или

```
FormatException: The input is not a valid Base-64 string
```

При смене ключей старые значения в `Shops` придётся перешифровать (переподключить магазин через API).

## Запуск

Требования те же, что у API: PostgreSQL с применёнными миграциями и Redis.

```powershell
dotnet run --project OzonAnalytics.Worker
```

`launchSettings.json` выставляет `DOTNET_ENVIRONMENT=Development`, поэтому подхватывается `appsettings.Development.json` (интервал 1 минута, `Ozon:UseFake = true`).

Секреты у Worker'а **свои** — не общие с API:

```powershell
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<строка подключения>" --project OzonAnalytics.Worker
dotnet user-secrets set "Redis:ConnectionStrings" "localhost:6379" --project OzonAnalytics.Worker
```

Либо через переменные среды:

```powershell
$env:ConnectionStrings__DefaultConnection = "<строка подключения>"
$env:Redis__ConnectionStrings = "localhost:6379"
dotnet run --project OzonAnalytics.Worker
```

Остановка — `Ctrl+C`. Хост дождётся завершения текущего магазина, залогирует `Worker stopping` и выйдет без исключений.

## Логи

```
info: OzonAnalytics.Worker.Worker[0]
      Worker running at: 11/28/2026 19:46:51 +03:00
info: OzonAnalytics.Worker.Worker[0]
      Магазин e31d0175-... пользователя 01a1a11e-... успешно синхронизирован
info: OzonAnalytics.Worker.Worker[0]
      Магазин f3e98903-... пользователя 01a1a11e-... пропущен
info: OzonAnalytics.Worker.Worker[0]
      Синхронизировано: 1, пропущено: 1, упало: 0
```

Счётчики сбрасываются на каждом проходе.

## Проверка работоспособности

**1. Успешный проход.** Запустить Worker → в логах `Синхронизировано: N`, в БД:

```sql
SELECT "Id", "ShopId", "Status", "OrdersSynced", "ErrorMessage", "StartedAt", "FinishedAt"
FROM "SyncLogs" ORDER BY "StartedAt" DESC LIMIT 10;

SELECT "Id", "Name", "Status", "LastSyncedAt" FROM "Shops";
```

**2. Redis-лок.**

```powershell
docker exec -it redis redis-cli monitor
```

При синхронизации:

```
"SET" "sync-lock:<shopId>" "<guid>" "EX" "600" "NX"
"EVAL" "if redis.call('get', KEYS[1]) == ARGV[1] then ..." "1" "sync-lock:<shopId>" "<guid>"
```

**3. Конфликт (второй экземпляр / занятый лок).** Занять лок вручную и запустить Worker:

```powershell
docker exec -it redis redis-cli SET sync-lock:<shopId> fake-token EX 600 NX
dotnet run --project OzonAnalytics.Worker
```

Ожидаем `пропущен` и `пропущено: 1`. После теста ключ нужно удалить — Worker его не снимет, потому что токен не совпадает:

```powershell
docker exec -it redis redis-cli DEL sync-lock:<shopId>
```

**4. Graceful shutdown.** `Ctrl+C` → `Application is shutting down...`, `Worker stopping`, `Воркер закончил работу`, код выхода `0`.

**5. Битый ключ магазина → `упало`, а не `пропущено`.**

```sql
UPDATE "Shops" SET "OzonApiKeyEncrypted" = 'garbage' WHERE "Id" = '<shopId>';
```

Ожидаем `упало: 1`, `SyncLogs.Status = Failed`. После теста вернуть исходное значение.

## Ограничения и что дальше

- Нет очереди задач: интервал задаётся только конфигом, ручной запуск — через API.
- Нет health-check и метрик (план — `HealthChecks` + Prometheus).
- Магазины синхронизируются последовательно.
- Лок продлевается во время долгой синхронизации (каждые `ttl / 3`), потеря лока превращается в `ConflictException` («пропущен»). Fencing пока мягкий: уже начатая запись страницы при потере лока может завершиться; жёсткий fencing на уровне БД — в планах.
