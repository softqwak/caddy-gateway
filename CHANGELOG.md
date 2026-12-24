# История изменений

Формат основан на [Keep a Changelog](https://keepachangelog.com/ru/1.1.0/).

## [0.1.0] — 2026-12-24

### Добавлено

- Публичный HTTPS-шлюз на Caddy 2.10: маршрутизация по доменам, ACME
  `TLS-ALPN-01`, on-demand TLS для поддоменов с проверкой через хаб, редиректы.
- Защитные заголовки, лимиты размера тела и таймауты для приложения, очистка
  входящих `Forwarded`/`X-Forwarded-*`.
- Опциональный веб-интерфейс на Blazor Server (.NET 10, профиль `ui`):
  обзор, проверка сертификатов, редактирование и применение `Caddyfile`,
  просмотр JSON-конфигурации. Вход по логину/паролю, публикация на loopback.
- Вся конфигурация окружения вынесена в `.env`; в репозитории только
  `.env.example` и обобщённая документация.
- Скрипты запуска `start.sh` и `start.ps1`, Dockerfile для UI, workflow релиза
  (GHCR-образ UI и GitHub Release по тегам `v*`).
- Документация: `README.md`, `docs/ARCHITECTURE.md`, `docs/ROUTING.md`,
  `docs/OPERATIONS.md`, `docs/SECURITY.md`.
