# Telegram Agent Gateway

Локальный шлюз Telegram с отдельными правами агентов, долговечной очередью событий и серверным контролем исходящих действий. Основной транспорт — Bot API для закрытых групп. Отдельный legacy account/Telethon адаптер сохранён, но не подключается к групповому runtime.

Публикуемые примеры отключены либо используют искусственные данные. Реализованы сетевой Bot API transport, HTTP runtime и `network.PinnedWebhookSender`. В локальном развёртывании подтверждены HTTP-вызовы и одна согласованная отправка реальным ботом в Telegram. Это не подтверждает автоматическое пробуждение ChatGPT/Grok: профили автоматической интеграции остаются выключены, туннель не используется.

Ручной маршрут Grok → локальная команда проверен по сообщению пользователя и записанному в шлюзе черновику. Он запускается отдельно; каталог `prompt` не передаёт инструкции модели автоматически.

Общий каталог имён, назначений, prompts, привязок principal → бот и прав: [AGENTS_CONFIG.md](AGENTS_CONFIG.md). Локальная настройка — `gateway.config.json`; проверка двух ботов — `gateway.multi.fake.json`.

## Запуск

Из каталога checkout в PowerShell, после создания project venv и установки зависимостей:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\gateway.config.example.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\gateway.multi.fake.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime serve --config .\gateway.multi.fake.json
```

В `gateway.multi.fake.json` задайте новый абсолютный `state_dir` вне checkout. Fake HTTP слушает loopback; остановка — Ctrl+C. Реальный режим требует отдельной настройки изоляции, подтверждённых идентичностей и явного разрешения сети.

Подробности: [runtime, аутентификация, перенос и ограничения](RUNTIME.md), [архитектура исходного fake MVP](GATEWAY.md), [проверки](TESTING.md).

## Возможности и границы

- Сервер проверяет authenticated principal → bot → chat/topic → `history`, `events`, `draft`, `send`, `forward`. По умолчанию всё запрещено; `agent_id` из тела запроса не удостоверяет личность.
- Очереди, история, поиск и подписки разделены по bot и principal. `topic_id: null` означает только отсутствие thread ID; все темы одной группы требуют явного `all_topics: true`.
- SQLite хранит cursor/dedup и связь task/reply; у каждого бота есть единственный consumer, retry/backoff, expiry и ограничения цепочек.
- Исходящий текст связан с неизменяемым черновиком. По умолчанию нужен одноразовый прямой ответ проверенного владельца на точный предпросмотр. Явно согласованный `standing_send` допускает общение без подтверждения каждого текста только для закреплённых principal/бота/группы и разрешённых тем. В нём запрещены пересылки и вложения, текст ограничен 4000 символами, действуют лимиты попыток и защита от повторов. После неопределённого результата новые отправки этого режима останавливаются до ручной сверки. Подробности — в [RUNTIME.md](RUNTIME.md).
- MCP2 HTTP/Events включает discovery, owner-scoped subscriptions и signed HTTPS callbacks с проверками адреса, TLS peer, expiry/revocation. Содержимое Telegram всегда недоверенные данные.

Bot token имеет полномочия самого бота. Application allowlist не ограничивает токен вне приложения. Legacy MTProto session имеет полные полномочия аккаунта и не является read-only credential. State хранится вне code. Выбранный пользователем plaintext `secrets.local.json` находится локально в checkout и исключён из Git/пакетов; он доступен процессам с файловыми правами пользователя. Это не изоляция от shell агента.

Сон или выключение компьютера останавливает доставку. Bot API не предоставляет историю до начала capture; после длительного offline возможна потеря updates. Подтверждённый ручной HTTP-вызов и отправка в Telegram не заменяют проверку агентского MCP-инструмента или автоматического пробуждения cloud dot. Эта интеграция проверяется отдельно.

## Разработка

```powershell
python -m venv .venv
& .\.venv\Scripts\python.exe -m pip install -r requirements.lock.txt
& .\.venv\Scripts\python.exe -m pip install --no-deps --no-build-isolation -e .
& .\.venv\Scripts\python.exe -m pytest -q
```

Файл lock подготовлен для Windows. Все тесты используют fake/mock или временный loopback; реальный Bot API, OAuth issuer и callbacks в них не вызываются. Тестовые credential-подобные значения не предназначены для эксплуатации; RSA fixture взят из общедоступного RFC 7515.

## Переносимые профили агентов

[Шаблоны, локальная генерация и восстановление контекста](prompts/README.md) отделены от gateway permissions и секретов. Персональные оригиналы и готовые тексты хранятся в исключённом из Git каталоге `profiles.local/`.
