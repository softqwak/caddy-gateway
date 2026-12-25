# Маршрутизация

Все правила описаны в [`Caddyfile`](../Caddyfile). Хосты и upstream-адреса
подставляются из переменных окружения (см. [README](../README.md#настройки-env-не-в-git)).

## Сводная таблица

| Хост | Условие | Действие | Upstream | Лимит тела | Таймауты |
|---|---|---|---|---|---|
| `SITE_HOST` | `GET`/`HEAD` и путь `/` | reverse proxy | `API_UPSTREAM` | по умолчанию | по умолчанию |
| `SITE_HOST` | `GET`/`HEAD` и путь `/docs/*` | reverse proxy, `strip_prefix /docs` | `DOCS_UPSTREAM` | по умолчанию | по умолчанию |
| `SITE_HOST` | путь `/docs` | `308` → `/docs/` | — | — | — |
| `SITE_HOST` | любой другой запрос | `404` | — | — | — |
| `APP_HOST` | `/api/documents`, `/api/documents/*` | reverse proxy | `API_UPSTREAM` | 26 MB | 60s |
| `APP_HOST` | `/api/v1/materials`, `/api/v1/materials/*` | reverse proxy | `API_UPSTREAM` | 26 MB | 60s |
| `APP_HOST` | `/api/rag/document-runs` | reverse proxy | `API_UPSTREAM` | 64 KB | 180s |
| `APP_HOST` | `/api/rag/runs` | reverse proxy, потоковая передача (`flush_interval -1`) | `API_UPSTREAM` | 64 KB | 180s |
| `APP_HOST` | `/api/*`, `/health`, `/auth/start` | reverse proxy | `API_UPSTREAM` | 16 KB | 60s |
| `APP_HOST` | всё остальное | reverse proxy | `FRONTEND_UPSTREAM` | 1 MB | 60s |
| `UI_HOST` | любой запрос (кроме отсечённых `shield`) | reverse proxy, `edge`, вход по паролю UI | `ui:8080` | 1 MB | по умолчанию |
| `HUB_HOST` | любой запрос | reverse proxy + `zstd`/`gzip` | `HUB_UPSTREAM` | по умолчанию | по умолчанию |
| `*.<HUB_HOST>` | `Host: www.<HUB_HOST>` | `301` → `https://HUB_HOST{uri}` | — | — | — |
| `*.<HUB_HOST>` | любой другой поддомен | reverse proxy + `zstd`/`gzip`, on-demand TLS | `HUB_UPSTREAM` | по умолчанию | по умолчанию |
| `REDIRECT_HOST` | любой запрос | `301` → `https://HUB_HOST{uri}` | — | — | — |
| `*.<REDIRECT_HOST>` | `Host: www.<REDIRECT_HOST>` | `301` → `https://HUB_HOST{uri}` | — | — | — |
| `*.<REDIRECT_HOST>` | любой другой поддомен | `301` → `https://<sub>.HUB_HOST{uri}` | — | — | — |
| любой другой `Host` на `:443` | — | `404` | — | — | — |

Примечания:

- `permanent` в Caddy — это `301 Moved Permanently`.
- Поддомен для редиректа берётся из `{http.request.host.labels.2}`:
  `<sub>.<REDIRECT_HOST>` → `https://<sub>.<HUB_HOST>{uri}`.
- На неизвестный `Host` с валидным SNI отвечает финальный блок `:443 { respond 404 }`.
- Все основные сайты пишут JSON access-лог в `/var/log/caddy/access.log`
  (сниппет `access_log`); запросы к неизвестному `Host` в лог не пишутся.
- Пути `/api/documents`, `/api/v1/materials`, `/api/rag/*`, `/api/*`, `/health`,
  `/auth/start` — пресет для приложения; при необходимости измените его в
  `Caddyfile` под свой сервис.

## Заголовки к upstream

### Основной сайт (`SITE_HOST`)

- `Host` заменяется на `SITE_HOST`.
- Удаляются входящие `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host`,
  `X-Forwarded-Proto`.

### Приложение: API (`api_cabinet_upstream`)

- `Host` заменяется на `APP_HOST`.
- Удаляются входящие `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host`,
  `X-Forwarded-Proto`.

### Приложение: фронтенд (`frontend_upstream`)

- Удаляются входящие `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host`,
  `X-Forwarded-Proto`.
- Выставляется `X-Forwarded-Proto: https`.
- `Host` остаётся исходным (`APP_HOST`).

### Веб-панель (`UI_HOST`)

- `Host` сохраняется (`UI_HOST`).
- Удаляются входящие `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host`,
  `X-Forwarded-Proto`; выставляется `X-Forwarded-Proto: https`.
- Применяется сниппет `edge_ui` (CSP с `base-uri 'self'` для Blazor, HSTS и
  защитные заголовки), а также `shield` и `rate_limits`; `POST /login` входит
  в отдельный лимит входа.

### Хаб (`HUB_HOST`, `*.<HUB_HOST>`)

- `Host` сохраняется (по нему хаб маршрутизирует поддомены).
- Выставляется `X-Forwarded-Proto: https`.
- Включено сжатие `encode zstd gzip`.

## Защитные заголовки

Сниппет `edge` применяется к `APP_HOST` (API и фронтенд), а `edge_ui` — к
`UI_HOST` (веб-панель; то же самое, но `base-uri 'self'` вместо `'none'`,
потому что Blazor использует `<base href="/">`):

| Заголовок | Значение |
|---|---|
| `Server`, `X-Powered-By` | удаляются |
| `Strict-Transport-Security` | `max-age=31536000; includeSubDomains` |
| `X-Content-Type-Options` | `nosniff` |
| `X-Frame-Options` | `DENY` |
| `Referrer-Policy` | `no-referrer` |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=(), payment=()` |
| `Content-Security-Policy` | `default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'; font-src 'self' data:; media-src 'self'; worker-src 'self' blob:; object-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'self'` |

К `SITE_HOST` и `HUB_HOST`/`*.<HUB_HOST>` сниппет `edge` не применяется.

## Как изменить маршрут

1. Отредактируйте `Caddyfile` (вручную или на странице **Caddyfile** в UI).
2. Примените конфигурацию:

   ```sh
   docker exec caddy-gateway caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
   ```

   или нажмите «Проверить и применить» в UI.

3. Проверьте ответ нужного хоста (`curl -I https://<host>/`). При ошибке
   валидации рабочая конфигурация не меняется.
