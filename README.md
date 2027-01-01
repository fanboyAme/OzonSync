# OzonSync / OzonAnalytics

Бэкенд-сервис на ASP.NET Core, который синхронизирует заказы продавца из Ozon Seller API в PostgreSQL и отдаёт аналитику продаж через REST API. Многопользовательский: каждый пользователь видит только свои магазины.

> Проект учебный и портфолио-ориентированный; он также служит основой магистерской работы по теме автоматизированного сбора и анализа данных о продажах на маркетплейсе Ozon.

## Текущий этап

**MVP реализован и находится на этапе стабилизации.** Основной сценарий работает end-to-end: REST API, фоновая синхронизация в Worker, аналитика с кэшированием, защита от параллельных запусков и восстановление после сбоев. 78 unit-тестов зелёные, сборка и тесты автоматизированы в GitHub Actions, развёртывание — через Docker Compose.

| Блок | Статус |
|---|---|
| Аутентификация и авторизация (Identity + JWT) | ✅ Готово |
| Магазины: подключение, проверка и шифрование API-ключа | ✅ Готово |
| Синхронизация заказов: курсорная, идемпотентная, с журналом | ✅ Готово |
| Блокировка синхронизации в Redis и рипер зависших запусков | ✅ Готово |
| Worker: фоновая синхронизация по расписанию | ✅ Готово |
| Аналитика (сводка, сравнение, топ товаров, динамика) и кэш | ✅ Готово |
| Устойчивость к сбоям Ozon API: ретраи, таймауты, Retry-After | ✅ Готово |
| Docker Compose, `.env.example`, CI (GitHub Actions) | ✅ Готово |
| Продление TTL лока и мягкий fencing долгих синхронизаций | ✅ Готово |
| Асинхронный запуск синхронизации (`202` + очередь) | ⏳ В планах |
| Интеграционные тесты (Testcontainers) | ⏳ В планах |

Ближайшие планы и техдолг — в разделе [«Статус и планы»](#статус-и-планы).

## Возможности

- **Аутентификация:** ASP.NET Core Identity, JWT access-токены и refresh-токены.
- **Магазины:** подключение по Client-Id и API-ключу Ozon; ключ проверяется при подключении и хранится в базе в зашифрованном виде (ASP.NET Core Data Protection, общее кольцо ключей у API и Worker).
- **Синхронизация заказов:** постраничная (курсорная), идемпотентная (повторный запуск не создаёт дублей и обновляет изменившиеся статусы), с журналом запусков (`SyncLogs`) и статусами магазина. Число страниц ограничено (`Sync:MaxPages`), чтобы обрыв пагинации не превратился в бесконечный цикл.
- **Защита от параллельных запусков:** блокировка синхронизации магазина в Redis (`SET NX` с TTL, освобождение и продление Lua-скриптами по токену владельца). Во время долгой синхронизации `SyncLockLease` продлевает TTL каждые `ttl / 3`; если лок потерян, синхронизация завершается `ConflictException` без записи `Ready`/`Error` и обновления `SyncLog`, а контекст EF очищается.
- **Восстановление после сбоев:** перед каждым проходом Worker запускает `StaleSyncReaper` — он находит зависшие синхронизации старше `2 × Sync:LockTtlMinutes` без живого лока, возвращает магазин в `Ready`/`Pending` и закрывает лог как `Failed`. Рипер остаётся страховкой для упавших процессов и брошенных локов.
- **Worker:** фоновая синхронизация активных магазинов по расписанию (`Worker:SyncIntervalMinutes`); ошибка одного магазина не останавливает остальные, `Ctrl+C` завершает проход штатно.
- **Нормализация статусов:** статусы и подстатусы отправлений Ozon приводятся к ограниченному набору состояний (`Assembling`, `HandedOver`, `InTransit`, `Delivered`, `Problem`, `Cancelled`, `Unknown`).
- **Аналитика:** сводка, сравнение с предыдущим периодом, топ товаров, динамика по дням.
- **Кэш аналитики в Redis:** cache-aside с версией кэша магазина; после синхронизации версия растёт, и устаревшие ответы перестают использоваться. При недоступном Redis ответы считаются из базы.
- **Устойчивость к сбоям Ozon API:** ретраи с экспоненциальной задержкой и jitter на `429`/`5xx`, учёт заголовка `Retry-After`, таймауты на попытку и на весь запрос; `4xx` (кроме `429`) не повторяются.
- **Режим без Ozon:** `FakeOzonClient` для разработки и тестов без реального ключа.
- **Конфигурация:** строгая валидация опций при старте (`ValidateOnStart`), шаблон окружения `.env.example`.

## Архитектура

Слоистый монолит. Слой `Application` не знает про `Infrastructure`: интерфейсы и DTO лежат в `Application`, реализации — в `Infrastructure`.

```
OzonAnalytics.Api            контроллеры, middleware обработки ошибок, настройка приложения
OzonAnalytics.Application    сервисы, интерфейсы, DTO, маппинг статусов, исключения, опции
OzonAnalytics.Domain         сущности и перечисления
OzonAnalytics.Infrastructure EF Core, репозитории, клиент Ozon, Redis, шифрование
OzonAnalytics.Worker         фоновая синхронизация по расписанию (см. OzonAnalytics/OzonAnalytics.Worker/README.md)
OzonAnalytics.Tests          unit-тесты
```

## Стек

ASP.NET Core · Entity Framework Core · PostgreSQL · Redis (StackExchange.Redis) · ASP.NET Core Identity + JWT · Microsoft.Extensions.Http.Resilience · xUnit + Moq · Docker Compose · GitHub Actions

## API (основное)

Все методы, кроме регистрации и входа, требуют JWT (`Authorization: Bearer ...`).

| Метод | Путь | Описание |
|---|---|---|
| POST | `/api/v1/auth/Registration` | регистрация пользователя |
| POST | `/api/v1/auth/Login` | вход, выдача access- и refresh-токенов |
| POST | `/api/v1/shops/connect` | подключить магазин (проверка ключа Ozon) |
| GET | `/api/v1/shops` | список магазинов пользователя |
| GET | `/api/v1/shops/{shopId}` | магазин по идентификатору |
| POST | `/api/v1/shops/{shopId}/sync` | запустить синхронизацию (409, если уже идёт) |
| GET | `/api/v1/shops/{shopId}/logs` | журнал синхронизаций |
| GET | `/api/v1/shops/{shopId}/analytics/summary` | сводка за период |
| GET | `/api/v1/shops/{shopId}/analytics/compare` | сравнение с предыдущим периодом |
| GET | `/api/v1/shops/{shopId}/analytics/top-product` | топ товаров (`limit`, `sortBy`) |
| GET | `/api/v1/shops/{shopId}/analytics/time-series` | динамика по дням |

Полный список методов виден в Swagger (`/swagger`).

### Правила расчёта аналитики

- Продажа это заказ в состоянии `Delivered`.
- Дата заказа: время перехода в обработку (`InProcessAt`); интервал `[from, to)`; даты в UTC; максимальный период 366 дней.
- Выручка = цена × количество; комиссия и выплата суммируются в том виде, в каком приходят от Ozon (допущение, требует проверки на реальных данных).
- В `time-series` день определяется по московскому времени, дни без заказов возвращаются с нулями.

## Быстрый старт

### Вариант 1: Docker Compose (API + Worker + PostgreSQL + Redis)

1. Создать `.env` из шаблона и заполнить секреты (`POSTGRES_PASSWORD`, `REDIS_PASSWORD`, `JWT_SECRET_KEY`, `JWT_ISSUER`, `JWT_AUDIENCE`). Числовые параметры в шаблоне уже валидны:
   ```
   cp OzonAnalytics/.env.example OzonAnalytics/.env
   ```
2. Применить миграции к базе из контейнера (PostgreSQL опубликован на порту `55432`):
   ```
   cd OzonAnalytics
   $env:ConnectionStrings__DefaultConnection = "Host=localhost;Port=55432;Database=ozonanalytics;Username=ozon;Password=<POSTGRES_PASSWORD>"
   dotnet ef database update --project OzonAnalytics.Infrastructure --startup-project OzonAnalytics.Api
   ```
3. Из каталога `OzonAnalytics` поднять сервисы (файл `.env` и `docker-compose.yaml` лежат там же):
   ```
   docker compose up --build -d
   ```
   - API: `http://localhost:8080`, Swagger: `http://localhost:8080/swagger`
   - Worker синхронизирует магазины каждые `WORKER_SYNCINTERVALMINUTES` минут (по умолчанию 180)
   - TTL лока синхронизации: `SYNC_LOCKTTLMINUTES` минут (по умолчанию 10)
   - TTL кэша аналитики: `CACHE_ANALYTICSTTLMINUTES` минут (по умолчанию 5)

### Вариант 2: локальный запуск API

Команды выполняются из каталога `OzonAnalytics`. **Требования:** .NET SDK 10, PostgreSQL, Docker (для Redis).

1. Redis:
   ```
   docker run -d --name redis -p 6379:6379 redis:7
   ```
2. Секреты (в репозитории только заглушки `CHANGE_ME`; реальные значения задаются через user-secrets или переменные среды):
   ```
   dotnet user-secrets set "ConnectionStrings:DefaultConnection" "<строка подключения к PostgreSQL>" --project OzonAnalytics.Api
   dotnet user-secrets set "JwtOptions:SecretKey" "<длинный случайный ключ>" --project OzonAnalytics.Api
   dotnet user-secrets set "Redis:ConnectionStrings" "localhost:6379" --project OzonAnalytics.Api
   dotnet user-secrets set "Sync:LockTtlMinutes" "10" --project OzonAnalytics.Api
   dotnet user-secrets set "Cache:AnalyticsTtlMinutes" "5" --project OzonAnalytics.Api
   dotnet user-secrets set "Ozon:UseFake" "true" --project OzonAnalytics.Api
   ```
   `JwtOptions:Issuer`, `JwtOptions:Audience` и `JwtOptions:TimeAlive` уже заданы в `appsettings.json`. `Ozon:UseFake=true` включает режим без реального Ozon.
3. Миграции:
   ```
   dotnet ef database update --project OzonAnalytics.Infrastructure --startup-project OzonAnalytics.Api
   ```
   Для `dotnet ef` строка подключения берётся из переменной среды `ConnectionStrings__DefaultConnection` или из user-secrets (см. `DBFactory`).
4. Запуск API:
   ```
   dotnet run --project OzonAnalytics.Api
   ```
   Swagger: `https://localhost:<порт>/swagger` (порты — в `launchSettings.json`).
5. Фоновая синхронизация (опционально):
   ```
   dotnet run --project OzonAnalytics.Worker
   ```
   У Worker'а собственные user-secrets (те же ключи, но `--project OzonAnalytics.Worker`). Он использует общее с API кольцо ключей DataProtection из таблицы `DataProtectionKeys`, поэтому миграции должны быть применены. Подробности — в [OzonAnalytics/OzonAnalytics.Worker/README.md](OzonAnalytics/OzonAnalytics.Worker/README.md).

### Режим без реального Ozon

Установите `Ozon:UseFake=true` (user-secrets, переменная среды `Ozon__UseFake=true` или `appsettings.Development.json`; у Worker'а в `appsettings.Development.json` уже включено). Тогда вместо Ozon API используется `FakeOzonClient`; при подключении магазина укажите Client-Id `admintest` и API-ключ `admintest`.

## Конфигурация

Ключи можно задавать через `appsettings*.json`, user-secrets или переменные среды (для вложенных ключей `:` заменяется на `__`, например `Sync__LockTtlMinutes`). Значения проверяются при старте приложения.

| Ключ | По умолчанию | Назначение |
|---|---|---|
| `ConnectionStrings:DefaultConnection` | — (обязателен) | строка подключения к PostgreSQL |
| `Redis:ConnectionStrings` | — (обязателен) | строка подключения к Redis |
| `JwtOptions:SecretKey` | — (обязателен) | ключ подписи JWT |
| `JwtOptions:Issuer` / `JwtOptions:Audience` / `JwtOptions:TimeAlive` | `OzonAnalytics.Api` / `OzonAnalytics` / `15` | параметры JWT |
| `Sync:LockTtlMinutes` | `10` (1–59) | TTL лока синхронизации, минут |
| `Sync:MaxPages` | `200` (1–10000) | максимум страниц за один запуск синхронизации |
| `Cache:AnalyticsTtlMinutes` | `5` (1–59) | TTL кэша аналитики, минут |
| `Worker:SyncIntervalMinutes` | `180` (1–1440) | интервал фоновой синхронизации, минут |
| `Ozon:UseFake` | `false` | использовать `FakeOzonClient` вместо Ozon API |
| `Ozon:Resilience:*` | см. `appsettings.json` | ретраи и таймауты запросов к Ozon |

## Тесты

```
dotnet test
```

Сейчас в проекте **78 unit-тестов**. Покрыты:

- маппинг статусов и подстатусов Ozon;
- сервис аналитики: проверка прав, валидация периода, сводка, сравнение с предыдущим периодом, топ товаров, заполнение пропущенных дней;
- оркестрация синхронизации: идемпотентность, обновление заказов, транзакции по страницам, лимит страниц, отмена, освобождение лока, обработка ошибок, продление лока и потеря лока (на успешном пути, после закоммиченной страницы, при ошибке клиента, при отмене, проброс исходного `ConflictException`);
- жизненный цикл lease лока (`SyncLockLease`): валидация аргументов, периодическое продление, потеря на `false` и на исключении, ожидание in-flight продления, идемпотентный `DisposeAsync`;
- рипер зависших синхронизаций: старые логи без лока, живой лок, отсутствующий магазин, магазин в другом статусе;
- устойчивость клиента Ozon: ретраи на `429`/`5xx`, отсутствие ретраев на `4xx`, обработка `Retry-After`.

Тесты не требуют сети, PostgreSQL, Redis и ключей Ozon. CI (GitHub Actions) запускает restore, сборку и тесты на каждый push в `dev`/`main` и на pull request.

В планах — интеграционные тесты на Testcontainers (PostgreSQL и Redis): EF-фильтр `GetShopsForBackgroundSync`, `RedisSyncLock` (Lua-освобождение и продление лока), репозитории.

## Статус и планы

### Готово

- [x] Аутентификация, магазины, синхронизация заказов, маппинг статусов, аналитика, кэш
- [x] Worker: фоновая синхронизация по расписанию
- [x] Повторы и таймауты запросов к Ozon API (Polly / `Microsoft.Extensions.Http.Resilience`)
- [x] Docker Compose (API, Worker, PostgreSQL, Redis) и `.env.example`
- [x] CI: GitHub Actions (сборка и тесты)
- [x] Восстановление зависших синхронизаций (`StaleSyncReaper`) и ограничение пагинации (`Sync:MaxPages`)
- [x] Валидация опций при старте и обновление пакетов по security advisory
- [x] Продление TTL лока и мягкий fencing долгих синхронизаций (`SyncLockLease`, `ExtendAsync`)

### Ближайшие планы

- [ ] Жёсткий fencing синхронизации на уровне БД (защита от записи после потери лока)
- [ ] Асинхронный запуск синхронизации: `POST /sync` → `202` и очередь
- [ ] Интеграционные тесты на Testcontainers (PostgreSQL, Redis)
- [ ] Дедупликация постингов внутри страницы
- [ ] Продуктовая валидация окна `since`
- [ ] Техдолг: переименование `SyncStatus.InProcces` → `InProcess`, вынос `FakeOzonClient` из продовой сборки и другое

### Дальше

- [ ] Реальные финансовые данные Ozon (комиссии и логистика) вместо допущений
- [ ] Замеры производительности (EF Core и SQL, влияние индексов и кэша) на 1 тыс., 10 тыс., 100 тыс. заказов
- [ ] Health-check'и и метрики (Prometheus)

Актуальный список задач и багов — в GitHub Issues.
