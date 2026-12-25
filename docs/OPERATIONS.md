# Эксплуатация

## Запуск

Требования:

- Docker с Compose v2;
- заполненный `.env` рядом с `compose.yaml` (см. `.env.example`);
- запущенные upstream-сервисы в сети `EDGE_NETWORK`;
- DNS-записи доменов указывают на сервер;
- порт 443 (внешний → `BIND_IP:443`) проброшен на роутере.

```sh
cp .env.example .env
./start.sh              # Windows: ./start.ps1
```

`start.sh` / `start.ps1` проверяют наличие `.env`, создают внешнюю сеть
`EDGE_NETWORK` (если её нет) и выполняют:

```sh
docker compose --env-file .env up -d --wait --wait-timeout 180 gateway
```

С профилем UI: `./start.sh --ui` / `./start.ps1 -Ui`.

## Веб-интерфейс

```sh
docker compose --env-file .env --profile ui up -d --wait --wait-timeout 180 gateway ui
```

- Перед запуском задайте в `.env` длинный случайный `UI_PASSWORD`
  (обязателен для входа) и `UI_HOST` — отдельный HTTPS-домен панели с A-записью
  на сервер.
- Локально UI доступен на `http://127.0.0.1:8088` (`UI_BIND_IP`/`UI_PORT`),
  а из интернета — на `https://UI_HOST/` через шлюз Caddy. Снаружи действуют
  TLS-ALPN-01, `edge`, `shield` и лимиты частоты (включая `POST /login`).
  Не указывайте в `UI_BIND_IP` публичный адрес напрямую.
- Изменения `Caddyfile` через UI сразу применяются в Caddy и сохраняются на диск.
- Страница **Настройки** редактирует `.env`; изменения сохраняются на диск и
  применяются пересозданием контейнеров:

  ```sh
  docker compose --env-file .env --profile ui up -d --wait gateway ui
  ```

- **Статистика** читает JSON access-лог и обновляется автоматически каждые 5 с.
- **Upstreams** показывает состояние upstream и метрики admin API Caddy.

## Обновление конфигурации

### Только `Caddyfile`

```sh
docker exec caddy-gateway caddy reload --config /etc/caddy/Caddyfile --adapter caddyfile
```

`Caddyfile` примонтирован в контейнер как файл (`:ro`), поэтому правки на хосте
видны сразу.

### Изменение `.env` или `compose.yaml`

```sh
docker compose --env-file .env --profile ui up -d --wait gateway ui
```

Compose пересоздаст изменённые контейнеры; тома с сертификатами сохранятся.
Без профиля UI команда без `--profile ui` не запускает UI.

### Обновление образов

Шлюз с модулем `rate-limit` собирается локально из `Dockerfile`, UI можно
обновлять из GHCR:

```sh
docker compose --env-file .env --profile ui build gateway
docker compose --env-file .env --profile ui pull ui
docker compose --env-file .env --profile ui up -d --wait gateway ui
```

## Проверка состояния

```sh
docker ps --filter name=caddy-gateway
docker inspect --format '{{.State.Health.Status}}' caddy-gateway
docker logs --tail 100 caddy-gateway
docker logs --tail 100 caddy-gateway-ui
```

Healthcheck шлюза обращается к admin API Caddy внутри контейнера:
`http://127.0.0.1:2019/config/apps/http/servers/`.

Проверка маршрутов:

```sh
curl -I https://SITE_HOST/
curl -I https://APP_HOST/
curl -I https://HUB_HOST/
curl -I https://REDIRECT_HOST/
```

Ожидаемое поведение:

- `SITE_HOST/` — ответ API-upstream; остальные пути — `404`.
- `APP_HOST/` — страница приложения; `/health` — ответ API-upstream.
- `UI_HOST` — страница входа панели (`/signin`) и после входа панель; без
  сессии остальные страницы перенаправляют на вход.
- `HUB_HOST` и поддомены — ответ хаба.
- `REDIRECT_HOST` и поддомены — `301` на `HUB_HOST`.
- запрос с чужим `Host` — `404`.

## Сертификаты

- Основные домены: ACME Let's Encrypt, challenge `TLS-ALPN-01` на порту 443.
- Поддомены `*.<HUB_HOST>`, `*.<REDIRECT_HOST>`: on-demand, с проверкой
  через `HUB_ASK_URL?domain=<имя>`.
- Сертификаты и ACME-аккаунт лежат в томе `caddy-gateway-data` (`/data`).
  Продление Caddy выполняет автоматически.
- Страница **Сертификаты** в UI показывает издателя, срок и оставшиеся дни по
  каждому домену.

## Access-логи и статистика

- JSON access-логи пишутся в том `caddy-gateway-logs` (`/var/log/caddy/access.log`)
  с ротацией по 10 МБ, сжатием ротаций в `access-*.log.gz` и хранением до 200
  файлов / 30 дней (`roll_keep 200`, `roll_keep_for 720h`).
- Посмотреть текущий или архивный лог:

  ```sh
  docker run --rm -v caddy-gateway-logs:/logs caddy:2.10-alpine tail -n 50 /logs/access.log
  docker run --rm -v caddy-gateway-logs:/logs caddy:2.10-alpine sh -c 'zcat /logs/access-*.log.gz | tail -n 50'
  ```

- Статистика в UI читает текущий `access.log` и при выборе периодов `6 ч`,
  `24 ч`, `72 ч` и `Всё` подключает ротированные архивы. Разобранные архивы
  кэшируются; лимит выборки — 500 000 записей (при превышении показывается
  пометка «выборка ограничена»). Строятся графики, коды ответов, перцентили и
  гистограмма задержек, методы/протоколы, разрезы с сортировками и поток
  последних запросов. Тренды считаются к предыдущему периоду той же длины
  (при малой базе процент может быть большим), доли и ошибки — от запросов в
  выборке. Время в панели показывается по Москве (МСК), контейнер может
  работать в UTC. Обновление — в реальном времени с шагом 1/2/5/10 с; можно
  поставить паузу.
- Upstreams и Обзор также обновляются автоматически; страница Upstreams хранит
  краткую историю активных запросов, памяти и горутин для спарклайнов.
- Метрики Prometheus: `docker exec caddy-gateway wget -qO- http://127.0.0.1:2019/metrics`.

Диагностика:

```sh
# ошибки ACME и on-demand проверок
docker logs --tail 200 caddy-gateway

# проверить ответ проверки домена (адрес — из HUB_ASK_URL)
docker exec caddy-gateway wget -qO- "<HUB_ASK_URL>?domain=<имя>"
```

Если проверка отвечает не `200`, сертификат на поддомен не выпускается.

## Резервное копирование

Достаточно сохранить `.env` и тома:

```sh
docker run --rm -v caddy-gateway-data:/data -v caddy-gateway-config:/config \
  -v "$PWD:/backup" alpine tar czf /backup/caddy-gateway-backup.tgz -C / data config
```

Том `caddy-gateway-logs` содержит access-логи и не обязателен для восстановления.

## Типовые задачи

### Добавить поддомен

Отдельных действий в шлюзе не требуется: `*.<HUB_HOST>` уже проксируется на хаб,
а сертификат выпускается по требованию после подтверждения имени хабом.

### Добавить новый домен или сменить основной хост

1. Прописать DNS и при необходимости проброс порта на роутере.
2. Изменить значения в `.env` и/или блоки в `Caddyfile`.
3. Пересоздать контейнеры: `docker compose --env-file .env up -d --wait gateway`.
4. Проверить выпуск сертификата в логах или в UI.

### Сменить `BIND_IP`

1. Обновить `BIND_IP` в `.env`.
2. `docker compose --env-file .env up -d --wait gateway`.
3. Проверить, что порты слушаются на новом адресе:
   `docker ps --filter name=caddy-gateway`.

### Остановка

```sh
docker compose --profile ui stop gateway ui   # остановить без удаления томов
docker compose --profile ui down              # удалить контейнеры и сеть, тома сохраняются
```

**Не используйте `docker compose down -v`** — это удалит тома
`caddy-gateway-data`, `caddy-gateway-config` и `caddy-gateway-logs` с
сертификатами, ACME-аккаунтом и access-логами.

## Диагностика проблем

| Симптом | Что проверить |
|---|---|
| Контейнер не стартует | `docker logs caddy-gateway`; ошибки обязательных переменных в `.env`; `caddy validate` |
| UI не стартует или не пускает | задан ли `UI_PASSWORD`; логи `caddy-gateway-ui`; адрес `UI_BIND_IP:UI_PORT` |
| `502` на `UI_HOST` | запущен ли профиль `ui` (`--profile ui`), healthy ли `caddy-gateway-ui`, оба ли контейнера в сети `caddy-gateway-admin` |
| UI пишет, что admin API недоступен | оба контейнера должны быть в сети `caddy-gateway-admin`; healthcheck шлюза |
| Статистика пустая | были ли запросы после запуска; есть ли файл в томе `caddy-gateway-logs`; смонтирован ли `/logs` в UI |
| Настройки не сохраняются | смонтирован ли `./.env` в `/config/.env`; права на файл; логи UI |
| `502 Bad Gateway` | запущены ли upstream-сервисы и подключены ли они к `EDGE_NETWORK` |
| Сертификат не выпускается | доступен ли порт 443 снаружи (TLS-ALPN-01), логи Caddy; для поддоменов — ответ `HUB_ASK_URL` |
| Ошибка сертификата на поддомене | имя не подтверждено хабом (ответ проверки ≠ `200`) |
| `404` на `SITE_HOST` | маршрут сайта разрешает только `GET`/`HEAD` на `/` |
| Порт 80/443 занят | не запущен ли другой процесс/стек на `BIND_IP` |
| Нет доступа к upstream по имени | все контейнеры должны быть в сети `EDGE_NETWORK` |

Проверка сети:

```sh
docker network inspect gateway-edge-net --format '{{range .Containers}}{{.Name}} {{end}}'
```

## Логи и ротация

Caddy пишет в `stderr` на уровне `ERROR`; Docker хранит логи с ротацией
`json-file`, `max-size: 10m`, `max-file: 3`. Для более подробных логов можно
временно изменить `level` в глобальном блоке `Caddyfile` и выполнить
`caddy reload` или применить конфигурацию через UI.
