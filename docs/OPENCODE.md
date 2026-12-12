# Подключение OpenCode к LightRouter

Проверено на **OpenCode v2.3.0** (Windows). LightRouter предоставляет OpenAI-совместимый endpoint, поэтому используется пакет `@opencode/ai/providers/openai-compatible`.

## 1. Получите ключ клиента

* Трей → **«Показать ключи»**, либо
* панель → Dashboard → **«Показать ключ клиента»**, либо
* `GET /admin/client-key` с паролем администратора.

Ключ выглядит как `lr-…`. Пароль администратора (`pass-…`) для OpenCode не нужен.

## 2. Добавьте провайдера в конфигурацию OpenCode

Глобальный конфиг: `%USERPROFILE%\.config\opencode\opencode.jsonc`
(или проектный `opencode.jsonc` в каталоге проекта).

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

Задайте ключ в окружении сервера OpenCode:

```powershell
setx LIGHTROUTER_API_KEY "lr-..."
```

После `setx` перезапустите OpenCode (или его background service), чтобы переменная появилась в процессе.

Альтернатива — записать ключ прямо в конфиг (локальный ключ, не секрет провайдера):

```jsonc
"settings": {
  "baseURL": "http://127.0.0.1:18787/v1",
  "apiKey": "lr-..."
}
```

`baseURL` обязателен с `/v1` на конце.

## 3. Модели

`auto` — маршрутизатор сам выбирает модель по активному профилю, режиму и рейтингу. Это рекомендуемый вариант.

Можно добавить псевдонимы для конкретных моделей. Значение `modelID` — публичный ID LightRouter `connection/model`:

```jsonc
"models": {
  "auto": { "name": "Auto (free-first)", "modelID": "auto" },
  "free-coder": {
    "name": "Free coder",
    "modelID": "openrouter/qwen/qwen-2.5-coder-32b-instruct:free"
  },
  "deepseek": {
    "name": "DeepSeek Chat",
    "modelID": "deepseek/deepseek-chat"
  }
}
```

Важно: псевдоним **не обходит пул**. Если модели нет в разрешениях активного профиля, LightRouter вернёт `403 model_not_in_pool`; в ZERO COST платная модель будет заблокирована.

## 4. Проверка

```powershell
opencode run "Reply with exactly the word: pong" --standalone
```

Ожидаемый вывод содержит выбранный провайдер и модель (`lightrouter · auto`) и ответ модели. В панели LightRouter на Dashboard появятся запрос, выбранная модель и категория задачи.

Проверка API без OpenCode:

```powershell
curl.exe http://127.0.0.1:18787/v1/models `
  -H "Authorization: Bearer $env:LIGHTROUTER_API_KEY"
```

`/v1/models` возвращает `auto` и только те модели, которые разрешены текущим профилем и режимом.

## 5. Если не работает

| Ошибка | Причина |
|---|---|
| `401 invalid_api_key` | ключ не задан/устарел после ротации; `env` не виден процессу |
| `404 model_not_found` | неверный `modelID`; такой модели нет в реестре |
| `403 model_not_in_pool` | добавьте модель в пул профиля (Routing → Пул активного профиля) |
| `402 cost_firewall` | ZERO COST и платная/неизвестная модель; бюджет или `allowPaid` |
| `404 no_eligible_model` | пул пуст, capability-фильтры, cooldown или локальные лимиты |
| `502 upstream_unavailable` | нет ключа/сети у провайдера; смотрите Statistics и `lightrouter.log` |
| OpenCode не видит провайдера | проверьте `providers` (V2), `package`, `baseURL` с `/v1` |

Порядок применения конфигурации OpenCode: изменения в `opencode.jsonc` подхватываются без перезапуска; если провайдер не появился, выполните `/reload` в TUI или перезапустите background service.
