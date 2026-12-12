# LightRouter

Лёгкий локальный маршрутизатор AI API для Windows 10/11. Работает в фоне, запускается вместе с Windows и даёт один OpenAI-совместимый endpoint для OpenCode и других AI-клиентов.

Главная задача — **сократить расходы**: сначала выбираются бесплатные модели, платные допускаются только там, где это явно разрешено профилем и бюджетом. Модель, не входящая в разрешённый пул, не используется никогда.

* .NET 8, ASP.NET Core Minimal API, один процесс.
* Публикуется как **один self-contained `.exe`** (Windows x64), без Docker, Node.js и локальных LLM.
* Панель — обычные HTML/CSS/JS, без React/Angular.
* Секреты — Windows DPAPI, в конфигурации только SHA-256 хэши локальных токенов.

---

## Возможности

| Область | Что реализовано |
|---|---|
| API | `POST /v1/chat/completions`, `GET /v1/models`, `GET /health`, `GET/POST /admin/config`, `GET /admin/stats` + служебные admin-endpoints |
| Совместимость | SSE streaming, tool calling, system messages, JSON mode, произвольные параметры модели, отмена, таймауты, OpenAI-формат ошибок |
| Провайдеры | Любой OpenAI-compatible endpoint: OpenRouter, OpenAI, DeepSeek, Google AI (через OpenAI-compatible endpoint), локальные mock/ollama/vLLM. Провайдеры не зашиты в код маршрутизатора — только конфигурация |
| Реестр моделей | Цены, бесплатность, контекст, vision/tools/streaming/JSON, приоритет, источник метаданных, обновление каталогов через `/models` провайдера |
| Маршрутизация | Правила без LLM: Coding / General / Reasoning / Vision / Research / Simple; жёсткие фильтры, затем редактируемые веса |
| Режимы | `zero_cost`, `free_first`, `balanced`, `manual` |
| Пул | Профили с явными разрешениями `connection → model`; чёрный список подключений; ручные закрепления |
| Безопасность бюджета | Cost Firewall перед каждым запросом, месячный бюджет, лимит стоимости запроса; в ZERO COST неизвестная цена = запрет |
| Отказоустойчивость | Fallback на 429/5xx/таймаут/сеть, `Retry-After`, cooldown, ограничение попыток, запрет повторной генерации после первого SSE-фрагмента |
| Конфигурация | JSON, горячая перезагрузка, атомарное применение, автосохранение, импорт/экспорт без секретов, откат |
| Windows | Трей-иконка, панель, пауза API, автозагрузка HKCU, запуск без консоли, один экземпляр |

---

## Быстрый старт

### Вариант A — один EXE (portable)

1. Возьмите `dist/LightRouter-win-x64/LightRouter.exe`.
2. Запустите двойным кликом. Появится значок в трее, консоль не открывается.
3. При первом запуске LightRouter покажет окно с:
   * адресом панели `http://127.0.0.1:18787/`;
   * **ключом клиента** (для OpenCode);
   * **паролем администратора** (для панели).
   Оба значения копируются в буфер обмена и хранятся в DPAPI. Позже их можно посмотреть в трее: **«Показать ключи»**.
4. Откройте панель, войдите с паролем администратора.
5. Добавьте подключение, сохраните API key, обновите каталог моделей.
6. Разрешите нужные модели в пуле профиля (Routing / Профили) и выберите режим.

### Вариант B — установка в профиль пользователя

```powershell
cd RouterAPI
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1   # если ещё не собран
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

Скрипт копирует EXE в `%LOCALAPPDATA%\LightRouter\app\`, создаёт ярлык в меню «Пуск», включает автозагрузку HKCU и запускает приложение. Права администратора не нужны.

Удаление:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
# с удалением конфигурации и секретов:
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1 -RemoveData
```

### Где лежат данные

По умолчанию `%LOCALAPPDATA%\LightRouter\`:

| Файл | Назначение |
|---|---|
| `config.json` | основная конфигурация (без API-ключей) |
| `config.backup.json` | предыдущая версия для отката |
| `secrets.bin` | DPAPI-хранилище API-ключей и локальных токенов |
| `stats.json` | статистика и расход (атомарная запись раз в 30 с) |
| `models.cache.json` | кэш каталогов моделей |
| `lightrouter.log` | лог (без тел запросов и ключей), ротация 2 МБ |

Переопределить каталог: `LightRouter.exe --data-dir "D:\LightRouterData"` или переменная `LIGHTROUTER_DATA`.

---

## Подключения

Каждое подключение содержит ID, имя, provider, Base URL, путь чата/каталога, способ авторизации, разрешённые модели, статус, приоритет и лимиты.

Поддерживаемые способы авторизации:

* `bearer` — `Authorization: Bearer <key>` (OpenRouter, OpenAI, DeepSeek).
* `header` — произвольный заголовок, например `x-goog-api-key` для Google.
* `query` — параметр строки запроса (`?key=...`).
* `none` — локальные mock/ollama без ключа.

Чтобы добавить нового провайдера, **не нужно менять код**: достаточно добавить подключение с его Base URL и auth-типом. Пути могут быть абсолютными URL (например, нативный каталог Google).

### Модели

`allowedModels` — явный allowlist. `"*"` разрешает все модели, обнаруженные в каталоге провайдера. `allowDiscoveredModels` добавляет модели из `/models` к разрешённым.

Публичный ID модели — `connection/model`, например `openrouter/qwen/qwen-2.5-coder-32b-instruct:free`. Клиент также может передать `auto` — тогда модель выбирает маршрутизатор.

Discovery использует данные провайдера:

* OpenRouter: `pricing`, `context_length`, `architecture.input_modalities`, `supported_parameters` → цена, бесплатность, контекст, vision/tools/JSON.
* OpenAI-совместимые каталоги: `data[].id`; если цен нет, статус остаётся `unknown`.
* Google native `/v1beta/models`: `name`, `inputTokenLimit`.

**LightRouter не выдумывает бесплатность и лимиты.** Если провайдер не публикует цену, модель получает `unknown`; в ZERO COST она запрещена. Для OpenAI/Google/DeepSeek задайте цену или бесплатный статус вручную на странице «Модели» (override), если вы уверены в условиях своего тарифа.

---

## Режимы

| Режим | Поведение |
|---|---|
| `ZERO COST` | Только модели, **достоверно** помеченные как free. Платные и модели с неизвестной ценой блокируются технически. Нет подходящей free-модели → ошибка, платный fallback невозможен |
| `FREE FIRST` | Бесплатные модели всегда в приоритете. Платные допускаются только если профиль явно разрешает (`allowPaid`) и free-кандидаты недоступны |
| `BALANCED` | Бесплатные в приоритете; платные — в пределах месячного бюджета и лимита на запрос |
| `MANUAL` | Только модели, закреплённые вручную в активном профиле |

Профиль может переопределять глобальный режим. Переключение — одной кнопкой на Dashboard, в шапке панели или через трей.

### Пулы — критическое правило

* Модель попадает в кандидаты только если она есть в `profiles[].allowed` активного профиля.
* `deniedConnections` исключает подключение целиком.
* В `MANUAL` дополнительно требуется `manualModels`.
* Явный запрос модели вне пула возвращает `403 model_not_in_pool`, а не «попробуем втихую другую».
* Несколько подключений одного провайдера поддерживаются, но каждое учитывает собственные лимиты. Ротация аккаунтов для обхода квот не реализуется и не поощряется.

### Cost Firewall

Проверяется дважды: при построении плана и непосредственно перед каждым сетевым вызовом.

* ZERO COST: free только при известном `free`; `unknown` блокируется.
* Платные: нужен `allowPaid`; при неизвестной цене — `allowUnknownCost` (по умолчанию выключено).
* `maxCostPerRequestUsd` и месячный бюджет (`budget.monthlyLimitUsd`) проверяются по оценке prompt + max_tokens.
* Реальный расход считается по `usage` из ответа, если провайдер его вернул; иначе по оценке. Это оценка, а не биллинг провайдера.

---

## API

Все клиентские запросы требуют локальный ключ:

```
Authorization: Bearer lr-...
```

`/health` открыт. Административные `/admin/*` требуют `X-Admin-Password` (или Bearer с паролем администратора). Панель — статические файлы, данные без пароля недоступны.

### Endpoints

| Метод | Путь | Назначение |
|---|---|---|
| POST | `/v1/chat/completions` | чат, streaming и tool calling |
| GET | `/v1/models` | модели, доступные в текущем режиме и пуле (+ `auto`) |
| GET | `/health` | статус, версия, uptime |
| GET | `/admin/config` | конфигурация без секретов + meta |
| POST | `/admin/config` | валидация и атомарное применение |
| GET | `/admin/stats` | статистика, расход, подключения, события |
| GET | `/admin/models` | реестр моделей и runtime-статусы |
| POST | `/admin/models/refresh` | обновить каталоги (`{"connection":"id"}` — один) |
| POST | `/admin/mode` | `{"mode":"zero_cost"}` |
| POST | `/admin/profile/activate` | `{"id":"coding-free"}` |
| POST | `/admin/rollback` | откат конфигурации |
| GET | `/admin/export` | экспорт конфигурации без секретов |
| POST | `/admin/import` | импорт конфигурации |
| POST | `/admin/tokens/rotate` | новый client key и новый admin password (показываются один раз) |
| GET | `/admin/client-key` | текущий ключ клиента (admin-only) |
| POST/DELETE | `/admin/connections/{id}/secret` | сохранить/удалить API key |
| POST | `/admin/connections/{id}/test` | проверить каталог провайдера |
| POST | `/admin/autostart` | `{"enabled":true}` |
| POST | `/admin/pause` | пауза/возобновление клиентского API |
| POST | `/admin/cooldowns/reset` | сбросить cooldown |

Пример:

```powershell
$key = "lr-..."
$body = @{
  model = "auto"
  messages = @(@{ role = "user"; content = "Привет!" })
  stream = $false
  max_tokens = 256
} | ConvertTo-Json -Depth 6

Invoke-RestMethod http://127.0.0.1:18787/v1/chat/completions `
  -Method Post -Headers @{ Authorization = "Bearer $key" } `
  -ContentType "application/json" -Body $body
```

Streaming:

```powershell
curl.exe -N http://127.0.0.1:18787/v1/chat/completions `
  -H "Authorization: Bearer $env:LIGHTROUTER_KEY" `
  -H "Content-Type: application/json" `
  -d '{"model":"auto","stream":true,"messages":[{"role":"user","content":"stream"}]}'
```

Ошибки всегда в формате OpenAI:

```json
{ "error": { "message": "...", "type": "insufficient_quota", "param": null, "code": "cost_firewall" } }
```

Заголовки ответа `x-lightrouter-model`, `x-lightrouter-attempts`, `x-lightrouter-cost-usd`, `x-lightrouter-free` помогают увидеть, что выбрал роутер.

---

## OpenCode

Пошаговая инструкция: [`docs/OPENCODE.md`](docs/OPENCODE.md).

Коротко — `opencode.jsonc`:

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "model": "lightrouter/auto",
  "providers": {
    "lightrouter": {
      "name": "LightRouter",
      "env": ["LIGHTROUTER_API_KEY"],
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": { "baseURL": "http://127.0.0.1:18787/v1" },
      "models": {
        "auto": { "name": "Auto (free-first)", "modelID": "auto" }
      }
    }
  }
}
```

`LIGHTROUTER_API_KEY` — ключ клиента из панели/трея. OpenCode **V2** использует `providers` (множественное число); конфигурация проверена на OpenCode `v2.3.0`.

---

## Конфигурация

* Формат — JSON, пример: [`samples/config.sample.json`](samples/config.sample.json).
* Любое изменение из панели сначала валидируется, затем применяется атомарно; текущие запросы продолжают работать со своим снимком конфигурации.
* Внешнее изменение `config.json` подхватывается за ~3 секунды. Ошибка валидации не ломает работающий роутер: используется прежняя версия, событие видно в Statistics.
* Перед записью создаётся `config.backup.json`. Кнопка «Откатить» возвращает предыдущую версию.
* Экспорт не содержит API-ключей и хэшей локальных токенов. Импорт не может перезаписать локальные токены.
* Адрес/порт прослушивания применяются после перезапуска; маршрутизация, профили, режимы, лимиты и веса — на лету.
* Автозагрузка — `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`.

---

## Безопасность

* Слушает `127.0.0.1` по умолчанию. `AllowLan` — только осознанное включение; admin endpoints всё равно требуют пароль.
* Входящий размер ограничен (по умолчанию 4 МБ), есть глобальный лимит параллельных запросов.
* API-ключи провайдеров — в DPAPI (CurrentUser). В `config.json` их нет. Клиентский ключ и пароль администратора хранятся как SHA-256.
* Тела запросов, промпты, заголовки авторизации и ключи не пишутся в лог. Ошибки провайдеров очищаются от похожих на ключи строк.
* CSP, `X-Frame-Options: DENY`, `no-store` для данных, без CORS.
* Панель — только с паролем администратора; после смены пароля старый перестаёт работать.
* Нет TLS: не включайте LAN-доступ в недоверенной сети без VPN/обратного прокси.

---

## Архитектура

```
RouterAPI/
  src/LightRouter/
    Program.cs                 точка входа (WinExe, STA)
    Api/                       chat/models/admin endpoints, OpenAI errors, embedded assets
    Providers/                 транспорт, auth, URL
    Models/                    ModelDescriptor, каталоги, ModelRegistry
    Routing/                   classifier, RoutingEngine, CostFirewall, dispatcher, runtime
    Configuration/             конфиг, валидатор, ConfigStore, DPAPI, пути
    Security/                  auth middleware, security headers, pause state
    Background/                watcher, stats, catalog refresh
    Hosting/                   хост, трей, автозагрузка, CLI
    wwwroot/                   панель (vanilla JS/CSS)
  tests/LightRouter.Tests/     55 юнит/интеграционных тестов
  samples/config.sample.json
  scripts/                     publish / install / uninstall
  dist/LightRouter-win-x64/    release single-file EXE
```

Ключевые решения:

* Конфигурация — неизменяемый снимок на запрос; hot reload не рвёт in-flight запросы.
* Рейтинг — взвешенная сумма (free, task, quota, reliability, speed, priority, cost) после жёстких фильтров.
* Категория задачи определяется регулярными правилами и метаданными, без вызова LLM.
* Fallback прекращается после первого SSE-фрагмента; после этого ошибка передаётся клиенту как `stream_interrupted`.
* `Retry-After` учитывается; cooldown хранится в памяти и переживает hot reload.

---

## Тесты

```powershell
cd RouterAPI
dotnet test LightRouter.sln -c Release
```

55 тестов, все проходят. Покрытие:

* выбор free-модели и запрет paid в ZERO COST;
* запрет модели вне пула (включая явный запрос);
* фильтрация по tools/vision, приоритету, MANUAL-закреплениям;
* FREE FIRST fallback в платную модель только при разрешении;
* бюджет, Cost Firewall, неизвестная цена;
* 429 + `Retry-After`, cooldown, истечение cooldown, 5xx fallback, лимит попыток;
* streaming passthrough, fallback до первого фрагмента, отсутствие повтора после первого фрагмента;
* tool calling, JSON mode, параметры, usage и расход;
* hot reload с диска, атомарность, откат, отклонение невалидного конфига;
* импорт не может подменить локальные токены, секреты не попадают в экспорт/диск;
* клиентская/админская авторизация, размер запроса, формат ошибок;
* классификатор задач, парсеры каталогов OpenRouter/Google/generic;
* DPAPI-хэши токенов.

Интеграционные тесты поднимают настоящий Kestrel на `127.0.0.1:0` и используют mock HTTP-провайдер (включая SSE и обрыв стрима).

Дополнительно вручную проверено:

* публичный Release EXE, запуск, health, реальные запросы через локальный mock-провайдер;
* **OpenCode v2.3.0** (`opencode run ... --standalone`) с провайдером `lightrouter/auto` — ответ получен, запрос прошёл через маршрутизатор;
* автозагрузка HKCU (включение/выключение), работа без консольного окна.

---

## Сборка

```powershell
cd RouterAPI
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
```

Результат: `dist/LightRouter-win-x64/LightRouter.exe` — один self-contained файл, ~73.7 МиБ (сжатие single-file), Windows x64, .NET 8 runtime внутри.

Framework-dependent вариант (нужен установленный .NET Desktop Runtime 8):

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1 -FrameworkDependent
```

Ручная команда:

```powershell
dotnet publish src/LightRouter/LightRouter.csproj -c Release -r win-x64 `
  --self-contained true -p:PublishSingleFile=true `
  -p:EnableCompressionInSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
  -o dist/LightRouter-win-x64
```

---

## Производительность

Замеры на Windows 10 22H2 (19044), Intel Core i3-6100T, self-contained single-file EXE:

| Сценарий | Working set | Private memory | Потоки |
|---|---|---|---|
| Простой, консольный режим | 136.5 МБ | 64.9 МБ | 19 |
| 10 чатов + 1 stream | 145.3 МБ | 71.7 МБ | 20 |
| Через 8 с после нагрузки | 147.2 МБ | 71.6 МБ | 20 |
| Трей-режим, простой | 155.5 МБ | 70.9 МБ | 20 |

* Запуск до ответа `/health`: **0.88 с** тёплый, **2.54 с** первый холодный запуск (распаковка single-file).
* Бюджет < 300 МБ соблюдён; private memory укладывается в желаемые 30–100 МБ.
* Рабочий set включает разделяемые страницы runtime; private memory ближе к колонке «Память» в Диспетчере задач.

Подробности и методика: [`docs/MEASUREMENTS.md`](docs/MEASUREMENTS.md).

---

## Ограничения

* Поддерживается протокол **OpenAI Chat Completions**. Нативные Anthropic Messages, OpenAI Responses API и Google `generateContent` не транслируются. Google подключается через официальный OpenAI-compatible endpoint; при необходимости добавьте адаптер.
* Нет TLS и reverse-proxy «из коробки»: рассчитано на loopback.
* Провайдеры, не публикующие цены/возможности (OpenAI, DeepSeek, Google native), остаются `unknown`, пока вы не зададите override. Это осознанно: роутер не угадывает.
* Стоимость streaming-запроса оценивается по длине SSE, а не точному `usage`; помечено как оценка.
* Локальные счётчики квот — не официальные квоты провайдера.
* Смена адреса/порта требует перезапуска. Остальное — hot reload.
* EXE не подписан: SmartScreen может показать предупреждение.
* Автозагрузка — только HKCU, без службы Windows.

---

## Диагностика

| Симптом | Что проверить |
|---|---|
| `401 invalid_api_key` | ключ клиента из трея/панели; после ротации старый не работает |
| `402 cost_firewall` | режим ZERO COST; цена/бесплатность модели; бюджет; `allowPaid` |
| `403 model_not_in_pool` | добавьте модель в пул активного профиля |
| `404 no_eligible_model` | пул пуст, capability-фильтры, cooldown, лимиты |
| `429 rate_limit_exceeded` | все кандидаты получили 429; смотрите cooldown в Statistics |
| `502 upstream_unavailable` | ключи/URL/сеть; лог `lightrouter.log` |
| Панель не открывается | процесс запущен? порт 18787 занят? лог |
| Модели не появились | «Обновить каталоги»; ключ; Base URL; каталог может быть недоступен у провайдера |
| `unknown` у модели | провайдер не публикует цену; задайте override вручную |

Лог: `%LOCALAPPDATA%\LightRouter\lightrouter.log` (ротация `.1.log`, 2 МБ).

---

## Отчёт

См. [`docs/REPORT.md`](docs/REPORT.md): что реализовано, что протестировано, ограничения, RAM, путь к готовому EXE.
