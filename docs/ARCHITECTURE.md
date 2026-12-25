# Архитектура

## Назначение

`caddy-gateway` — публичный HTTPS-вход для сервисов, запущенных в Docker:

- контейнер `caddy-gateway` (образ собирается из `Dockerfile`: Caddy 2.10.2 с
  модулем `caddy-ratelimit`) слушает `BIND_IP:80/443`, терминирует TLS,
  ограничивает частоту запросов и проксирует запросы по `Host` и пути во
  внешнюю сеть `EDGE_NETWORK`;
- опциональный контейнер `caddy-gateway-ui` (Blazor Server, .NET 10) управляет
  шлюзом через admin API Caddy; локально доступен через `UI_BIND_IP`, а снаружи
  публикуется по HTTPS на `UI_HOST` с входом по паролю.

Прикладной логики в шлюзе нет: TLS, маршрутизация, заголовки, лимиты и таймауты.

## Компоненты

| Компонент | Роль | Адрес / доступ |
|---|---|---|
| `caddy-gateway` | Caddy: TLS, маршрутизация | `BIND_IP:80`, `BIND_IP:443`; admin API `:2019` только во внутренних сетях Docker |
| `caddy-gateway-ui` | веб-панель (профиль `ui`) | `UI_BIND_IP:UI_PORT` (по умолчанию `127.0.0.1:8088`) → `:8080`; снаружи `https://UI_HOST/` через шлюз |
| API-upstream | сайт и API приложения | `API_UPSTREAM` в `EDGE_NETWORK` |
| Frontend-upstream | статика приложения | `FRONTEND_UPSTREAM` в `EDGE_NETWORK` |
| Docs-upstream | статический сайт документации (`/docs/*`) | `DOCS_UPSTREAM` в `EDGE_NETWORK` |
| Хаб | домен и поддомены, on-demand проверка | `HUB_UPSTREAM` в `EDGE_NETWORK` |

## Сети и тома

| Ресурс | Имя | Назначение |
|---|---|---|
| Внешняя сеть | `EDGE_NETWORK` (по умолчанию `gateway-edge-net`) | шлюз ↔ upstream-сервисы |
| Внутренняя сеть | `caddy-gateway-admin` | шлюз ↔ UI (admin API и проверка TLS) |
| Том | `caddy-gateway-data` | ACME-аккаунт и сертификаты (`/data`) |
| Том | `caddy-gateway-config` | конфигурация Caddy (`/config`) |
| Том | `caddy-gateway-logs` | JSON access-логи Caddy (`/var/log/caddy/access.log`) |

`Caddyfile` и `.env` монтируются в `ui` для чтения и записи (`/config/Caddyfile`,
`/config/.env`), чтобы панель могла сохранять изменения. Том с access-логами
монтируется в `ui` только для чтения (`/logs`).

## Переменные окружения

| Переменная | Где используется |
|---|---|
| `BIND_IP` | порты `gateway` в `compose.yaml` |
| `ACME_EMAIL` | ACME-регистрация во всех TLS-блоках |
| `SITE_HOST` | основной сайт, `Host` к API-upstream |
| `APP_HOST` | приложение, `Host` к API-upstream |
| `HUB_HOST` | хаб и `*.HUB_HOST` |
| `REDIRECT_HOST` | домен-редирект и `*.REDIRECT_HOST` |
| `UI_HOST` | HTTPS-домен веб-панели, reverse proxy на `ui:8080` |
| `API_UPSTREAM` | reverse proxy сайта и API приложения |
| `FRONTEND_UPSTREAM` | reverse proxy статики приложения |
| `DOCS_UPSTREAM` | reverse proxy статики документации (`/docs/*`) |
| `HUB_UPSTREAM` | reverse proxy хаба и поддоменов |
| `HUB_ASK_URL` | проверка домена для `on_demand_tls` |
| `CADDY_IMAGE` | имя образа шлюза (по умолчанию `caddy-gateway:ratelimit`) |
| `RATE_LIMIT_BURST_EVENTS`, `RATE_LIMIT_BURST_WINDOW` | лимит всплеска с одного IP |
| `RATE_LIMIT_EVENTS`, `RATE_LIMIT_WINDOW` | минутный лимит с одного IP |
| `RATE_LIMIT_LOGIN_EVENTS`, `RATE_LIMIT_LOGIN_WINDOW` | лимит запросов входа |
| `EDGE_NETWORK` | имя внешней сети |
| `UI_BIND_IP`, `UI_PORT` | публикация UI |
| `UI_USERNAME`, `UI_PASSWORD` | вход в UI |
| `UI_IMAGE` | образ UI |
| `GATEWAY_ADMIN_URL` | адрес admin API для UI (по умолчанию `http://gateway:2019`) |
| `GATEWAY_TLS_HOST`, `GATEWAY_TLS_PORT` | адрес шлюза для проверки сертификатов из UI |
| `CADDYFILE_PATH`, `ENV_FILE_PATH` | пути к `Caddyfile` и `.env` внутри UI |
| `ACCESS_LOG_PATH` | путь к JSON access-логу внутри UI |

`compose.yaml` передаёт переменные в контейнеры и требует основные из них при
запуске (`${VAR:?...}`). В `Caddyfile` они подставляются как `{$VAR}`.

## TLS и ACME

- Для основных доменов используется ACME Let's Encrypt с `disable_http_challenge`,
  то есть проверка **TLS-ALPN-01 на порту 443**.
- `on_demand_tls` включён для `*.<HUB_HOST>` и `*.<REDIRECT_HOST>`: перед выпуском
  сертификата Caddy запрашивает `HUB_ASK_URL?domain=<имя>`; ответ `200` разрешает
  выпуск, любой другой — запрещает.
- `www.<HUB_HOST>` и `www.<REDIRECT_HOST>` редиректят на `<HUB_HOST>`.
- Запросы к `REDIRECT_HOST` и его поддоменам редиректятся на `HUB_HOST`.

## Наблюдаемость

- В глобальном блоке `Caddyfile` включён `metrics`: Prometheus-метрики доступны
  на admin API по `GET /metrics` (запросы admin API, статус последнего reload,
  здоровье upstream, память и горутины Go).
- Каждый сайт пишет JSON access-лог в `/var/log/caddy/access.log` (том
  `caddy-gateway-logs`) с ротацией `roll_size 10mb`, `roll_keep 200`,
  `roll_keep_for 720h` (30 дней). Ротированные файлы сжимаются Caddy в
  `access-*.log.gz`.
- UI читает текущий `access.log` инкрементально по мере роста и при выборе
  длительных периодов подключает сжатые архивы. Разобранные архивы кэшируются
  в памяти по размеру/времени файла; для защиты от чрезмерного объёма действуют
  лимиты `500 000` записей и `200` архивов, при превышении выборка помечается
  как ограниченная. По загруженным записям считаются KPI с трендами, временные
  ряды запросов/ошибок/задержки/трафика, коды ответов, перцентили и
  распределение задержек, методы/протоколы, разрезы по путям, доменам, IP и
  User-Agent с сортировками по нагрузке, задержке, ошибкам, уникальным
  клиентам и разбросу. Тренды KPI показывают изменение к предыдущему окну
  той же длины (при малой базе процент может быть большим), доли и доля ошибок
  считаются от запросов в выбранной выборке.
- UI запрашивает `GET /reverse_proxy/upstreams` для состояния upstream и
  `GET /metrics` для метрик Caddy; **Обзор**, **Статистика** и **Upstreams**
  обновляются автоматически в реальном времени (`1/2/5/10 с`) с возможностью
  паузы.

## Admin API и веб-интерфейс

- В `Caddyfile` admin API слушает `0.0.0.0:2019` внутри контейнера. Порт не
  публикуется на хост; доступ к нему есть только у контейнеров в сетях
  `EDGE_NETWORK` и `caddy-gateway-admin`.
- UI использует admin API для получения JSON-конфигурации (`GET /config/`),
  применения `Caddyfile` (`POST /load` с `Content-Type: text/caddyfile`),
  состояния upstream (`GET /reverse_proxy/upstreams`) и метрик (`GET /metrics`).
- UI проверяет сертификаты, подключаясь к `GATEWAY_TLS_HOST:GATEWAY_TLS_PORT`
  с SNI проверяемого домена.
- Время в UI отображается по Москве (МСК, UTC+3) независимо от часового пояса
  контейнера.
- **Обзор** построен по приоритетам: критичное состояние шлюза и замечания
  (admin API, upstream, ошибки, p95, reload), свежие live-показатели и запросы,
  важное (upstream, домены, направления, график, коды ответов), затем полная
  сводка статистики с топом доменов и путей.
- Страницы UI: **Обзор**, **Статистика**, **Upstreams**, **Сертификаты**,
  **Caddyfile**, **Настройки**, **Конфигурация**.
- Страница **Настройки** читает и обновляет `.env`, сохраняя комментарии и
  порядок строк; значения применяются после пересоздания контейнеров.
- Аутентификация UI — cookie-сессия после формы входа; логин и пароль берутся из
  `UI_USERNAME`/`UI_PASSWORD`. Если `UI_PASSWORD` пуст, вход невозможен. За
  HTTPS-шлюзом UI доверяет `X-Forwarded-Proto` только внутри сети
  `caddy-gateway-admin` и выставляет cookie с флагом `Secure`.
- UI собран как Blazor Web App с интерактивным режимом Server (`net10.0`),
  внешних NuGet-зависимостей нет.

## Compose-сервисы

```yaml
services:
  gateway:
    container_name: caddy-gateway
    image: ${CADDY_IMAGE:-caddy:2.10-alpine}
    ports:
      - "${BIND_IP:?set BIND_IP in .env}:80:80"
      - "${BIND_IP:?set BIND_IP in .env}:443:443"
    networks: [edge, admin]
  ui:
    profiles: ["ui"]
    container_name: caddy-gateway-ui
    image: ${UI_IMAGE:-ghcr.io/softqwak/caddy-gateway-ui:0.2.0}
    build: { context: ./ui }
    ports:
      - "${UI_BIND_IP:-127.0.0.1}:${UI_PORT:-8088}:8080"
    volumes:
      - ./Caddyfile:/config/Caddyfile:rw
      - ./.env:/config/.env:rw
      - edge-logs:/logs:ro
    networks: [admin]
```

Том `edge-logs` (`caddy-gateway-logs`) подключён к `gateway` в `/var/log/caddy`
для записи и к `ui` в `/logs` только для чтения.

- Логи Docker: `json-file`, ротация `10m × 3`; Caddy пишет в `stderr` на уровне
  `ERROR`.
- healthcheck шлюза обращается к admin API Caddy на `127.0.0.1:2019` внутри
  контейнера.
- Имя проекта Compose — `caddy-gateway`; имена контейнеров и томов фиксированы.

## Устройство Caddyfile

| Блок/сниппет | Назначение |
|---|---|
| глобальный блок | `admin`, логи, таймауты сервера, `on_demand_tls` |
| `public` | основной сайт: `GET/HEAD /` → API-upstream, иначе `404` |
| `edge` | защитные заголовки приложения |
| `edge_ui` | защитные заголовки панели (CSP с `base-uri 'self'` для Blazor) |
| `api_cabinet_upstream` | подмена `Host` на `APP_HOST`, очистка `Forwarded*` |
| `frontend_upstream` | очистка `Forwarded*`, `X-Forwarded-Proto: https` |
| `ui_upstream` | передача `Host` и `X-Forwarded-Proto: https` панели для корректного HTTPS-cookie |
| `cabinet` | маршруты приложения с лимитами тела и таймаутами |
| `UI_HOST` | панель шлюза: `edge`, `shield`, `rate_limits`, proxy на `ui:8080` |

Глобальные таймауты сервера: `read_body 60s`, `read_header 10s`, `idle 2m`.
