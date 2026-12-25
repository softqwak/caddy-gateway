# caddy-gateway

Переиспользуемый публичный HTTPS-шлюз на базе [Caddy](https://caddyserver.com/)
с опциональным веб-интерфейсом на Blazor Server. Принимает запросы на портах
80/443, автоматически выпускает и продлевает сертификаты Let's Encrypt и
проксирует трафик к внутренним сервисам Docker по именам контейнеров.

Вся конфигурация окружения (адреса, домены, e-mail, upstream-сервисы, пароль UI)
задаётся через `.env`, который **не хранится в Git**. В репозитории лежит только
шаблон `.env.example` и обобщённая документация.

## Возможности

- несколько виртуальных хостов с маршрутизацией по `Host`/SNI;
- ACME `TLS-ALPN-01` для основных доменов и on-demand TLS для поддоменов с
  проверкой имени через HTTP-хук;
- редиректы с домена-алиаса на основной домен;
- защитные заголовки, лимиты размера тела запроса и таймауты для приложения;
- защита от сканеров и ботов (`shield`) и ограничение частоты запросов через
  `caddy-ratelimit` (образ собирается из `Dockerfile`);
- очистка входящих `Forwarded`/`X-Forwarded-*` перед upstream;
- статистика запросов по JSON access-логу в реальном времени: периоды, KPI с
  трендами, SVG-графики, коды ответов, перцентили и гистограмма задержек,
  разрезы по путям/доменам/IP/User-Agent с необычными сортировками, поток
  последних запросов;
- статус upstream-серверов и метрики admin API Caddy (reload, память, горутины)
  с live-обновлением и спарклайнами;
- опциональный веб-интерфейс: обзор, статистика, upstreams, проверка
  сертификатов, редактирование `Caddyfile` с валидацией и применением,
  редактирование `.env`, просмотр JSON-конфигурации;
- запуск через Docker Compose, готовые образы UI в GHCR и релизы GitHub.

## Маршруты

| Адрес | Назначение |
|---|---|
| `https://SITE_HOST/` | основной сайт: только `GET`/`HEAD` на `/` → `API_UPSTREAM` |
| `https://SITE_HOST/docs/` | документация: `GET`/`HEAD` на `/docs/*` → `DOCS_UPSTREAM`, `/docs` → `/docs/` |
| `https://APP_HOST/` | приложение: API-пути → `API_UPSTREAM`, остальное → `FRONTEND_UPSTREAM` |
| `https://HUB_HOST/` | хаб |
| `https://<sub>.HUB_HOST/` | поддомены хаба (маршрутизация по `Host` внутри хаба) |
| `https://REDIRECT_HOST/` | редирект на `HUB_HOST` |
| `https://<sub>.REDIRECT_HOST/` | редирект на `https://<sub>.HUB_HOST/` |

TLS — ACME `TLS-ALPN-01` на порту 443 (HTTP-01 отключён). Для поддоменов
используется on-demand выпуск с проверкой через `HUB_ASK_URL`.

## Архитектура

```mermaid
flowchart LR
    user([Клиент]) -->|HTTPS 80/443| gw[caddy-gateway<br/>Caddy 2.10]
    gw -->|SITE_HOST /, SITE_HOST /docs/*| api[API_UPSTREAM / DOCS_UPSTREAM]
    gw -->|APP_HOST /api/*| api
    gw -->|APP_HOST /*| front[FRONTEND_UPSTREAM]
    gw -->|HUB_HOST, *.HUB_HOST| hub[HUB_UPSTREAM]
    gw -.->|проверка домена| hub
    ui[caddy-gateway-ui<br/>Blazor Server] -->|admin API :2019| gw
```

- Шлюз подключён к внешней сети `EDGE_NETWORK` (с upstream-сервисами) и к
  внутренней сети `caddy-gateway-admin`.
- UI подключён только к `caddy-gateway-admin`, по умолчанию слушает
  `127.0.0.1:8088` и требует логин/пароль.
- Неизвестный `Host` на `:443` получает `404`.
- Сертификаты и ACME-аккаунт хранятся в томах `caddy-gateway-data` и
  `caddy-gateway-config`.

Подробнее: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Структура репозитория

```text
caddy-gateway/
├── Caddyfile              # маршрутизация, TLS, заголовки, лимиты
├── Dockerfile             # Caddy 2.10.2 + модуль rate-limit
├── compose.yaml           # gateway + опциональный ui (профиль ui)
├── start.ps1 / start.sh   # создают сеть и поднимают шлюз
├── .env.example           # шаблон настроек
├── ui/                    # Blazor Server UI (net10.0) + Dockerfile
├── docs/                  # архитектура, маршруты, эксплуатация, безопасность
├── .github/workflows/     # CI/релиз: GHCR-образ UI и GitHub Release
├── CHANGELOG.md
└── LICENSE
```

## Быстрый старт

Требования: Docker (Compose v2), DNS-записи доменов на сервер и проброшенный
порт 443.

```sh
cp .env.example .env    # заполнить BIND_IP, ACME_EMAIL, домены и upstream
./start.sh              # Windows: ./start.ps1
```

Скрипт создаёт внешнюю сеть `EDGE_NETWORK`, если её нет, и запускает контейнер
`caddy-gateway` с ожиданием healthcheck. Вручную:

```sh
docker network create gateway-edge-net
docker compose --env-file .env up -d --wait gateway
```

## Веб-интерфейс (опционально)

UI написан на Blazor Server (.NET 10), работает в отдельном контейнере
`caddy-gateway-ui` и включается профилем `ui`.

1. Задайте в `.env` надёжный пароль и домен панели:
   ```env
   UI_USERNAME=admin
   UI_PASSWORD=длинный-случайный-пароль
   UI_HOST=panel.example.com
   UI_BIND_IP=127.0.0.1
   UI_PORT=8088
   ```
2. Соберите/запустите UI (или используйте готовый образ из GHCR):
   ```sh
   docker compose --env-file .env --profile ui up -d --build gateway ui
   # Windows: ./start.ps1 -Ui
   ```
3. Локально откройте `http://127.0.0.1:8088`, снаружи — `https://UI_HOST/`
   (например, `https://panel.example.com/`), и войдите под
   `UI_USERNAME`/`UI_PASSWORD`. Для `UI_HOST` нужна A-запись на сервер; Caddy
   выпускает отдельный сертификат Let's Encrypt по TLS-ALPN-01.

Что умеет UI:

- **Обзор** — сводка состояния шлюза: сверху критичное (admin API, upstream,
  доля ошибок, p95, reload), затем свежее (живые показатели и последние
  запросы), важное (upstream, домены и направления, график и коды ответов) и
  полная сводка статистики с топом доменов и путей; автообновление в реальном
  времени (1/2/5/10 с).
- **Статистика** — периоды от 5 минут до всех сохранённых логов (текущий файл и
  ротированные `.log.gz` за 30 дней), KPI с трендами (изменение к предыдущему
  периоду той же длины; при малой базе процент может быть большим) и
  спарклайнами, интерактивный SVG-график (запросы/ошибки/задержка/трафик),
  donut кодов ответов, перцентили и гистограмма задержек, методы и протоколы,
  разрезы по путям, доменам, IP и User-Agent с сортировками «Тяжеловесы»,
  «Тормоза», «Хвост задержек», «Аварийные», «Пожиратели времени», «Шумные»,
  «Нестабильные», «Редкие» и др., фильтры и сортировка потока запросов;
  live-обновление 1/2/5/10 с.
- **Upstreams** — состояние upstream по данным admin API и `/metrics` Caddy в
  реальном времени: здоровье, активные запросы со спарклайнами, fails, память
  Go, горутины и последний reload.
- **Сертификаты** — проверка TLS-сертификатов по каждому домену (издатель,
  срок действия, дней осталось).
- **Caddyfile** — редактирование, валидация и применение через admin API Caddy
  (при успехе файл сохраняется на диск).
- **Настройки** — редактирование `.env` с валидацией и маскированием пароля.
- **Конфигурация** — JSON-конфигурация, загруженная в Caddy.

> Панель даёт полный доступ к `Caddyfile`, `.env` и admin API шлюза, поэтому
> задайте длинный случайный `UI_PASSWORD` и не отключайте HTTPS. Снаружи панель
> публикуется только на `UI_HOST` с защитными заголовками, `shield` и
> ограничением частоты запросов, включая `POST /login`; локальная публикация
> остаётся на loopback `UI_BIND_IP`. Если профиль `ui` не запущен, `UI_HOST`
> отвечает `502`. Изменения `.env` из UI сохраняются на диск и применяются
> пересозданием контейнеров (команда показывается на странице настроек).

## Настройки (`.env`, не в Git)

| Переменная | Назначение |
|---|---|
| `BIND_IP` | адрес хоста, на котором шлюз слушает порты 80/443 |
| `ACME_EMAIL` | контактный e-mail для Let's Encrypt |
| `SITE_HOST` | домен основного сайта |
| `APP_HOST` | домен приложения |
| `HUB_HOST` | домен хаба и его поддоменов |
| `REDIRECT_HOST` | домен-редирект на `HUB_HOST` |
| `UI_HOST` | HTTPS-домен веб-панели (проксируется в контейнер `ui:8080`, вход по паролю) |
| `API_UPSTREAM` | адрес API-upstream (например, `api:8080`) |
| `FRONTEND_UPSTREAM` | адрес frontend-upstream (например, `frontend:8080`) |
| `DOCS_UPSTREAM` | адрес статического сайта документации для `/docs/*` (по умолчанию `geocontext-prod-docs:8080`) |
| `HUB_UPSTREAM` | адрес хаба (например, `hub:8086`) |
| `HUB_ASK_URL` | URL проверки домена для on-demand TLS |
| `EDGE_NETWORK` | имя внешней Docker-сети с upstream-сервисами |
| `UI_BIND_IP`, `UI_PORT` | адрес и порт публикации UI (по умолчанию `127.0.0.1:8088`) |
| `UI_USERNAME`, `UI_PASSWORD` | логин и пароль UI |
| `UI_IMAGE` | образ UI (по умолчанию версия из GHCR) |

Access-логи Caddy пишутся в том `caddy-gateway-logs` (JSON, ротация 10 МБ,
сжатые архивы `.log.gz`, до 200 файлов / 30 дней) и доступны UI только для
чтения. Ротации не удаляются сразу, а читаются панелью при выборе длительных
периодов.

Основные переменные обязательны — `compose.yaml` проверяет их наличие при
запуске. `.env` и `.local/` исключены из Git.

## Релизы и образы

- GitHub Releases: исходники конфигурации и changelog по тегам `vX.Y.Z`.
- Образ UI: `ghcr.io/softqwak/caddy-gateway-ui:<version>` (linux/amd64), текущая версия — `0.2.0`.
- Шлюз собирается из `Dockerfile`: официальный `caddy:2.10-alpine` с модулем
  `caddy-ratelimit`.

## Документация

- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) — компоненты, сети, тома, TLS, UI.
- [docs/ROUTING.md](docs/ROUTING.md) — маршруты, заголовки, лимиты и таймауты.
- [docs/OPERATIONS.md](docs/OPERATIONS.md) — запуск, обновление, диагностика.
- [docs/SECURITY.md](docs/SECURITY.md) — заголовки, лимиты, границы доверия, UI.
- [CHANGELOG.md](CHANGELOG.md) — история изменений.

## Лицензия

[MIT](LICENSE)
