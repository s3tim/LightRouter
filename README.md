<div align="center">

# LightRouter

### CONTROL THE FLOW. NOT THE BILL.

**Локальный AI API-router для OpenCode и других OpenAI-совместимых клиентов.**

Один endpoint. Несколько провайдеров. Контроль стоимости до отправки запроса.

[Возможности](#возможности) · [Быстрый старт](#быстрый-старт) · [Режимы](#режимы-маршрутизации) · [Архитектура](#как-это-работает) · [OpenCode](#opencode) · [Безопасность](#безопасность)

[English](README_EN.md)

</div>

---

> [!CAUTION]
> ### СКАЧИВАЙТЕ ТОЛЬКО ИЗ ЭТОГО РЕПОЗИТОРИЯ
> Используйте исходный код и сборки, опубликованные в [s3tim/LightRouter](https://github.com/s3tim/LightRouter). Не запускайте EXE и скрипты, присланные неизвестными аккаунтами или размещённые на сторонних сайтах от имени LightRouter. Не передавайте никому API-ключи провайдеров, клиентский ключ или пароль администратора.

> [!IMPORTANT]
> ### ZERO COST — НЕ ЗАМЕНА ПРОВЕРКЕ БИЛЛИНГА
> Режим ZERO COST блокирует модели, которые LightRouter не распознаёт как бесплатные, и не допускает платный fallback. Но цены и статусы моделей поступают из метаданных провайдеров и могут изменяться или быть неполными. Перед использованием проверяйте актуальные условия и расходы в личном кабинете самого провайдера. Локальная статистика LightRouter не является официальным счётом.

> [!WARNING]
> ### СЕТЕВАЯ БЕЗОПАСНОСТЬ
> По умолчанию LightRouter доступен только на `127.0.0.1` — не открывайте его порт в интернет. Включение доступа из локальной сети без VPN или правильно настроенного reverse proxy может раскрыть API другим устройствам. Встроенный TLS отсутствует. Windows SmartScreen также может предупреждать о неподписанном EXE.

## Что такое LightRouter?

LightRouter — локальный маршрутизатор AI API для Windows 10/11. Он находится между AI-клиентом и провайдерами моделей, выбирает подходящую модель по правилам и метаданным, контролирует расходы и автоматически переключается на резервного кандидата при сбоях.

Вместо того чтобы вручную менять модели и endpoint'ы в каждом приложении, клиент обращается к одному локальному адресу:

`http://127.0.0.1:18787/v1`

**Главный принцип:** бесплатная модель не должна внезапно превратиться в платную. LightRouter проверяет разрешения и стоимость до каждого сетевого вызова. Если подходящей разрешённой модели нет — запрос завершается ошибкой, а не отправляется куда попало.

## Возможности

| | |
|---|---|
| **Smart Routing** | Rule-based классификация: Coding, General, Reasoning, Vision, Research и Simple. Без дополнительного LLM-вызова для выбора модели. |
| **Cost Firewall** | Проверка цены, режима, бюджета и лимита запроса перед отправкой. В ZERO COST неизвестная цена означает запрет. |
| **Failover** | Переход к следующему кандидату при 429, 5xx, таймауте или сетевой ошибке; учитываются Retry-After и cooldown. |
| **Model Registry** | Единый каталог моделей, цен, контекста и возможностей: vision, tools, streaming и JSON. |
| **Profiles & Pools** | Явный allowlist моделей для каждого профиля. Запрос к модели вне пула блокируется. |
| **One Local API** | OpenAI-compatible Chat Completions endpoint для OpenCode и других совместимых клиентов. |
| **Windows Tray** | Трей-иконка, локальная панель, автозагрузка и управление API без консольного окна. |
| **Privacy by default** | Loopback по умолчанию, секреты через Windows DPAPI, без записи промптов и ключей в логи. |

## Быстрый старт

### Вариант A — portable EXE

1. Возьмите `dist/LightRouter-win-x64/LightRouter.exe`.
2. Запустите файл. LightRouter работает в фоне и появляется в системном трее.
3. При первом запуске приложение покажет адрес панели, клиентский ключ и пароль администратора.
4. Откройте панель: [http://127.0.0.1:18787/](http://127.0.0.1:18787/).
5. Добавьте подключение к провайдеру и сохраните его API key.
6. Обновите каталог моделей, разрешите нужные модели в активном профиле и выберите режим маршрутизации.

### Вариант B — установка из исходников

Требуется .NET 8 SDK.

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\publish.ps1
powershell -ExecutionPolicy Bypass -File .\scripts\install.ps1
```

Установщик копирует приложение в `%LOCALAPPDATA%\LightRouter\app\`, создаёт ярлык, включает автозагрузку текущего пользователя и запускает приложение. Права администратора не нужны.

Удаление:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1
```

Полное удаление вместе с конфигурацией и секретами:

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\uninstall.ps1 -RemoveData
```

## Режимы маршрутизации

| Режим | Правило |
|---|---|
| **ZERO COST** | Только модели с достоверно известным статусом free. Paid и unknown блокируются. Платного fallback нет. |
| **FREE FIRST** | Бесплатные модели идут первыми. Платные разрешены только при явном разрешении профиля и отсутствии доступных free-кандидатов. |
| **BALANCED** | Бесплатные модели в приоритете; платные — в рамках месячного бюджета и лимита на запрос. |
| **MANUAL** | Используются только модели, закреплённые вручную в активном профиле. |

### Cost Firewall

Стоимость и разрешения проверяются дважды: при построении плана маршрутизации и непосредственно перед каждым сетевым вызовом.

- В ZERO COST только известный статус `free` считается бесплатным.
- Для платных моделей требуется `allowPaid`.
- Неизвестная стоимость запрещена, если явно не включён `allowUnknownCost`.
- Проверяются `maxCostPerRequestUsd` и месячный бюджет.
- Фактический расход берётся из `usage`, если провайдер его возвращает; иначе используется оценка.

**Важно:** оценка LightRouter не является биллингом провайдера. Локальные счётчики квот также не заменяют официальные лимиты аккаунта.

### Пулы моделей

Модель может быть выбрана только если она разрешена в активном профиле.

- `profiles[].allowed` задаёт разрешённые пары `connection → model`.
- `deniedConnections` исключает подключение целиком.
- В MANUAL дополнительно проверяется `manualModels`.
- Явный запрос модели вне пула получает `403 model_not_in_pool`.
- Ротация аккаунтов для обхода квот не реализуется.

## Как это работает

```mermaid
flowchart TD
    A["AI client<br/>OpenCode / compatible app"] --> B["Local OpenAI-compatible API"]
    B --> C["Request classifier"]
    C --> D["Profile & model pool"]
    D --> E["Capability and availability filters"]
    E --> F["Cost Firewall"]
    F --> G["Candidate ranking"]
    G --> H["Provider request"]
    H --> I{"Success?"}
    I -->|Yes| J["Return response / SSE"]
    I -->|Retryable failure| K["Cooldown + next candidate"]
    K --> G
    I -->|No candidates| L["OpenAI-compatible error"]
```

Маршрутизация построена на правилах и метаданных. LightRouter не вызывает отдельную языковую модель, чтобы решить, какую модель вызвать.

### Технологии

- **Runtime:** .NET 8, ASP.NET Core Minimal API.
- **UI:** HTML, CSS и vanilla JavaScript.
- **Storage:** JSON configuration, Windows DPAPI для секретов.
- **API:** OpenAI-compatible Chat Completions, SSE streaming.
- **Packaging:** self-contained single-file EXE для Windows x64.

## Подключения и модели

LightRouter использует универсальный OpenAI-compatible адаптер. Новый провайдер обычно добавляется настройкой Base URL, путей и типа авторизации — без изменения кода маршрутизатора.

Поддерживаются способы авторизации:

- `bearer` — Bearer token;
- `header` — произвольный заголовок;
- `query` — ключ в query string;
- `none` — локальный endpoint без ключа.

Проверенные варианты подключения включают OpenRouter, OpenAI-compatible endpoints, DeepSeek, Google AI через OpenAI-compatible endpoint, а также локальные mock/Ollama/vLLM endpoints.

Каталог моделей может содержать цену, статус free/paid/unknown, context window, vision, tools, streaming, JSON и приоритет. Если провайдер не публикует цену, LightRouter не угадывает её: статус остаётся `unknown`.

## OpenCode

Подробная инструкция: [docs/OPENCODE.md](docs/OPENCODE.md).

Минимальная конфигурация OpenCode V2:

```jsonc
{
  "$schema": "https://opencode.ai/config.json",
  "model": "lightrouter/auto",
  "providers": {
    "lightrouter": {
      "name": "LightRouter",
      "env": ["LIGHTROUTER_API_KEY"],
      "package": "@opencode/ai/providers/openai-compatible",
      "settings": {
        "baseURL": "http://127.0.0.1:18787/v1"
      },
      "models": {
        "auto": {
          "name": "Auto (free-first)",
          "modelID": "auto"
        }
      }
    }
  }
}
```

Ключ клиента можно получить в панели или через трей LightRouter. Для OpenCode нужен именно клиентский ключ `lr-…`, а не пароль администратора.

## API

Базовый адрес: `http://127.0.0.1:18787/v1`

| Метод | Endpoint | Назначение |
|---|---|---|
| POST | `/v1/chat/completions` | Chat, streaming и tool calling |
| GET | `/v1/models` | Модели, доступные в текущем профиле и режиме |
| GET | `/health` | Состояние, версия и uptime |
| GET | `/admin/config` | Конфигурация без секретов |
| POST | `/admin/config` | Валидация и атомарное применение конфигурации |
| GET | `/admin/stats` | Статистика и расход |
| GET | `/admin/models` | Реестр моделей и runtime-статусы |
| POST | `/admin/models/refresh` | Обновление каталога провайдера |
| POST | `/admin/mode` | Переключение режима |
| POST | `/admin/rollback` | Откат конфигурации |

Клиентские запросы требуют локальный ключ:

```http
Authorization: Bearer lr-...
```

Административные endpoints требуют пароль администратора через `X-Admin-Password` (или Bearer с admin-паролем). `/health` открыт.

## Безопасность

- По умолчанию сервер слушает только `127.0.0.1`.
- API-ключи провайдеров хранятся через Windows DPAPI (CurrentUser), а не в `config.json`.
- Локальные client/admin tokens хранятся в виде SHA-256 хэшей.
- Промпты, тела запросов и заголовки авторизации не записываются в лог.
- Административная панель защищена паролем.
- Есть ограничения размера запроса и параллельных запросов.
- TLS не включён. Не открывайте LAN-доступ в недоверенной сети без VPN или обратного прокси.

## Производительность

Замеры на Windows 10 22H2, Intel Core i3-6100T, self-contained EXE:

| Сценарий | Working set | Private memory |
|---|---:|---:|
| Простой режим | 136.5 МБ | 64.9 МБ |
| После 10 чатов и одного stream | 145.3 МБ | 71.7 МБ |
| Режим трея, простой | 155.5 МБ | 70.9 МБ |

Время до ответа `/health`: 0.88 с при тёплом запуске, 2.54 с при первом холодном запуске.

Методика: [docs/MEASUREMENTS.md](docs/MEASUREMENTS.md).

## Тестирование

Запуск тестов:

```powershell
dotnet test LightRouter.sln -c Release
```

Покрываются маршрутизация и пулы, Cost Firewall, fallback, cooldown, streaming, tool calling, JSON mode, hot reload, импорт/откат конфигурации, авторизация и защита секретов.

Последний отчёт проекта описывает 68 проходящих тестов и ручную проверку OpenCode v2.3.0. См. [docs/REPORT.md](docs/REPORT.md).

## Структура проекта

```text

src/LightRouter/
  Api/              HTTP endpoints and OpenAI-compatible responses
  Background/       Watchers, statistics and catalog refresh
  Configuration/   Config store, validation and DPAPI
  Hosting/          Windows tray and startup
  Logging/          Application logging
  Models/           Model descriptors and registry
  Providers/        Provider transport and authentication
  Routing/          Classifier, ranking and Cost Firewall
  Security/         Authentication and security headers
  wwwroot/          Local control panel
tests/LightRouter.Tests/
samples/
scripts/
dist/LightRouter-win-x64/
docs/
```

## Ограничения

- Поддерживается OpenAI Chat Completions. Нативные Anthropic Messages, OpenAI Responses API и Google `generateContent` не транслируются.
- Нет встроенных TLS и reverse-proxy.
- Цены и квоты провайдера могут быть неизвестны или приблизительны.
- Для streaming расход может оцениваться по объёму SSE, если провайдер не прислал точный `usage`.
- Изменение адреса или порта требует перезапуска.
- EXE не подписан сертификатом издателя, поэтому Windows SmartScreen может показать предупреждение.

## Документация

| Документ | Содержание |
|---|---|
| [OpenCode](docs/OPENCODE.md) | Подключение и настройка OpenCode |
| [Measurements](docs/MEASUREMENTS.md) | Методика и замеры производительности |
| [Report](docs/REPORT.md) | Реализованные функции, тесты и ограничения |
| [Sample config](samples/config.sample.json) | Пример конфигурации |

---

<div align="center">

**LightRouter — one endpoint. Explicit rules. Predictable costs.**

</div>
