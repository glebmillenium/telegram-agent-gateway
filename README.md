# Telegram Agent Gateway

Локальный шлюз Telegram с отдельными правами агентов, долговечной очередью событий и подтверждением исходящих действий владельцем. Основной транспорт — Bot API для закрытых групп. Отдельный legacy account/Telethon адаптер сохранён, но не подключается к групповому runtime.

По умолчанию реальный доступ отключён. Включены искусственные примеры для проверки без Telegram и credentials.

## Запуск

Из каталога checkout в PowerShell, после создания project venv и установки зависимостей:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\runtime.example.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\runtime.fake.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime serve --config .\runtime.fake.json
```

В `runtime.fake.json` задайте новый абсолютный `state_dir` вне checkout. Fake HTTP слушает loopback; остановка — Ctrl+C. Реальный режим требует отдельной настройки изоляции, подтверждённых идентичностей и явного разрешения сети.

Подробности: [runtime, аутентификация, перенос и ограничения](RUNTIME.md), [архитектура исходного fake MVP](GATEWAY.md), [проверки](TESTING.md).

## Возможности и границы

- Сервер проверяет authenticated principal → chat/topic → `history`, `events`, `draft`, `send`, `forward`. По умолчанию всё запрещено; `agent_id` из тела запроса не удостоверяет личность.
- Очереди, история, поиск и подписки разделены по principal. `topic_id: null` означает только нетематическую часть.
- SQLite хранит cursor/dedup и связь task/reply; есть единственный consumer, retry/backoff, expiry и ограничения цепочек.
- Исходящий текст связан с неизменяемым черновиком. Нужен прямой ответ проверенного владельца на точный предпросмотр; подтверждение одноразовое. После неопределённого результата отправку нельзя повторять автоматически.
- MCP2 HTTP/Events включает discovery, owner-scoped subscriptions и signed HTTPS callbacks с проверками адреса, TLS peer, expiry/revocation. Содержимое Telegram всегда недоверенные данные.

Bot token имеет полномочия самого бота. Application allowlist не ограничивает токен вне приложения. Legacy MTProto session имеет полные полномочия аккаунта и не является read-only credential. Секреты и state должны храниться отдельно от code и быть недоступны shell/filesystem агентов; один отдельный каталог не обеспечивает эту изоляцию.

Сон или выключение компьютера останавливает доставку. Bot API не предоставляет историю до начала capture; после длительного offline возможна потеря updates. Само наличие MCP endpoint не подтверждает вызов инструментом агента или пробуждение cloud dot. Реальная интеграция проверяется отдельно.

## Разработка

```powershell
python -m venv .venv
& .\.venv\Scripts\python.exe -m pip install -r requirements.lock.txt
& .\.venv\Scripts\python.exe -m pip install --no-deps --no-build-isolation -e .
& .\.venv\Scripts\python.exe -m pytest -q
```

Файл lock подготовлен для Windows. Все тесты используют fake/mock или временный loopback; реальный Bot API, OAuth issuer и callbacks в них не вызываются. Тестовые credential-подобные значения не предназначены для эксплуатации; RSA fixture взят из общедоступного RFC 7515.
