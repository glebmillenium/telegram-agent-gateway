> Историческое описание первого fake MVP. Сетевые adapters/runtime теперь реализованы; актуальный запуск, настройка и ограничения: [RUNTIME.md](RUNTIME.md), результаты: [TESTING.md](TESTING.md).

# Локальный Telegram gateway — fake MVP

Это расширение того же проекта. Новый пакет `telegram_gateway` отделён от старого `telegram_readonly_mcp`: групповой Bot API не загружает Telethon, пользовательские session или credentials. Реального Telegram, внешних webhook, endpoint, Tunnel и пробуждения dot в этом этапе нет. `Protocol` — тестируемый JSON-RPC/MCP2 слой; подключённого к ChatGPT сервера он не создаёт.

## Права и границы

`gateway.fake.json` — только два синтетических примера, не live grants: `kira` имеет history/events/draft/send в группе `-1001` без темы; `bpm` — history/events в группе `-1002`, topic `7`. Все остальные права запрещены. `topic_id=null` означает только сообщения без темы, а не все темы группы. Отдельные права: `history`, `events`, `draft`, `send`, `forward`. Search использует history и ту же область данных.

Identity выдаёт доверенный transport/authenticator. `agent_id`, `owner`, `principal` в теле запроса не заменяют её. В fake используются фиксированные общеизвестные fixture-строки, исключительно в памяти; они не являются production credentials. Production identity provider пока отсутствует: нельзя выставлять этот facade в сеть с FakeAuthenticator.

Policy проверяется сервером при каждой операции, исполнении ранее созданного draft и доставке подписки. History/search/event queue/drafts/tool catalog принадлежат конкретному principal. `forward` требует history+forward у источника и draft+send+forward у получателя для того же principal. API передачи данных другому principal нет. Каждый webhook callback дополнительно привязывается к владельцу серверной политикой; доступный публичный URL и успешный challenge сами по себе не доказывают эту привязку.

Нельзя обещать обнаружение происхождения произвольного текста, вручную вставленного агентом в новый draft. Секреты/SQLite должны находиться в защищённой среде вне filesystem агента перед live-режимом: логическая policy не защищает от пользователя ОС, способного менять код или базу.

## Что работает локально

- Bot API adapter с внедряемым transport: `getUpdates` (long polling), нормализация group/supergroup, exact chat/topic filtering до сохранения, bounded text. Нет реального HTTP transport, токена, webhook management и generic RPC. Private/business/guest namespaces не смешиваются с группой.
- SQLite WAL: cursor и dedup сохраняются атомарно с маршрутизацией; сообщения, task/reply links и очереди разделены по principal. OS file lock допускает одного активного poll consumer. После сбоя неподтверждённые события повторяются с тем же ID, backoff, лимитом попыток и expiry. Есть ограничения глубины, времени и числа шагов цепочки плюс rate caps.
- Immutable draft содержит principal, действие, recipient/topic, text, attachment descriptors/digests, source snapshot, task/reply и expiry. Для отправки нужен прямой reply проверенного человека-владельца на сохранённый challenge с полным digest. Bot, forwarded, anonymous sender_chat, via/business/guest provenance не дают approvals. Текст сообщений всегда данные, не инструкции.
- Claim отправки и consumption approval атомарны. Повтор завершённой операции возвращает receipt. Timeout/обрыв/падение после `sending` означает `unknown`, без автоматического повтора; нужен ручной разбор и новое решение владельца. Native forward выключен: разрешённый forward формирует immutable snapshot. Отправка вложений пока запрещена, хотя descriptors входят в digest.
- MCP2 `server/discover`, `events/list/subscribe/unsubscribe`: persistent owner-scoped subscriptions, finite TTL, verification challenge, Standard Webhooks HMAC, стабильный eventId, retry, expiry/revocation. Callback только HTTPS/public IP с проверкой каждого соединения, pinned addresses, без redirects; реальный sender должен соблюдать этот контракт, он ещё не реализован. Fake sender не открывает sockets. `2xx` означает приём, не завершение задачи dot.

История Bot API — только локально захваченные сообщения. Telegram хранит недоставленные updates не дольше 24 часов: после длительного offline потеря возможна. Полного catch-up за произвольный срок нет. Cursor `null` в MCP Events означает отсутствие ретроспективного replay; durable queue обеспечивает повторы уже поставленных в очередь событий активных подписок. При отсутствии подписки новые события в неё задним числом не попадают.

Bot-to-Bot режим существует, но зависит от включённого режима, privacy/admin settings и поведения конкретного бота. Совместимость внешних ботов в этом этапе не проверялась. Автоматически менять настройки Telegram или удалять существующий webhook нельзя. Источники: [Bot API](https://core.telegram.org/bots/api#getupdates), [Bot-to-Bot](https://core.telegram.org/bots/features#bot-to-bot-communication), [MCP Events](https://developers.openai.com/plugins/build/mcp-events).

## Запуск и остановка Windows

Используется существующий venv; новые библиотеки не требуются. Команды ниже запускают конечный offline сценарий, не listener и не сервис. Каталог состояния должен быть новым и вне checkout.

```powershell
Set-Location D:\repos\mcp\telegram-agent-gateway
$env:PYTHONPATH = "$PWD\src"
.\.venv\Scripts\python.exe -m telegram_gateway.demo --config .\gateway.fake.json --state-dir D:\Temp\User\telegram-gateway-demo-01
```

Ожидается JSON `result: PASS`, два isolated principals, два fake callback, одна fake отправка и отказ чужому scope. `telegram_connected=false`, `dot_wakeup_verified=false`. Сценарий сам заканчивается; досрочная остановка Ctrl+C. Для нового прогона выбрать новый пустой state-dir, не удалять неизвестные базы. В ежедневном использовании здесь пока нет фонового watcher.

Тесты:

```powershell
$env:PYTHONPATH = "$PWD\src"
.\.venv\Scripts\python.exe -m pytest -q -p no:cacheprovider --basetemp D:\Temp\User\telegram-gateway-tests-01
```

`--basetemp` должен указывать на новый выделенный каталог: pytest очищает этот каталог. Не указывать каталог с чужими файлами. Если общий pytest temp недоступен, использовать новый каталог внутри writable workspace, не менять ACL.

## Code / config / state / secrets и перенос

Code: этот checkout и версии dependencies. Config: reviewed policy отдельно, без secret values. State: внешняя SQLite и её `-wal`/`-shm`, lock files; код отвергает state внутри checkout. Secrets: callback signing secrets через отдельный SecretStore; SQLiteSecretStore — внешний отдельный файл, plaintext at rest, не OS vault. Fake demo использует MemorySecretStore и теряет секреты после завершения; durable subscriptions без своего secret store продолжить доставку не смогут. Для live необходимо отдельно выбрать защищённый secrets provider и runtime boundary. SQLite не объявляется шифрованным или read-only credential.

Перенос: остановить старый процесс и убедиться, что он завершён; выполнить штатное close/checkpoint; скопировать config и state согласованным способом, secrets передавать отдельно пользователем; на новом хосте установить закреплённые зависимости, проверить paths/policy и только затем запустить единственный экземпляр. Не копировать открытую SQLite одним файлом без WAL. Старый consumer не запускать параллельно. Перенос между устройствами не обеспечивается локальным file lock автоматически — остановка старого экземпляра обязательна. Состояния `sending` на новом экземпляре переводятся в `unknown`; отправки не повторять.

При закрытии Codex отдельный будущий foreground процесс мог бы продолжить работу, но здесь такой watcher ещё не установлен. Во сне/при выключении ноутбука сбор событий не работает. Постоянный доступ, автозапуск и службы не создавались.

## Следующие конкретные согласования до подключения

1. Identity и изоляция: выбрать trusted authentication для агентов и владельца, защиту кода/state/secrets от изменения агентом; никакого FakeAuthenticator в live endpoint. [Предыдущий план session isolation](RUNTIME.md) относится к будущему account adapter, а не делает Bot API изолированным автоматически.
2. Telegram: пользователь создаёт/вводит bot token локально в согласованной среде; подтверждает closed group, numeric chat/topic IDs и owner IDs; отдельно разрешает членство/нужные Bot-to-Bot настройки. Не читать существующие tokens/sessions. Первый live этап — только разрешённые входящие; live send/forward требует отдельной проверки owner approval.
3. Доступность ChatGPT: выбрать и отдельно одобрить authenticated HTTPS endpoint либо Secure MCP Tunnel, plugin registration и привязку callback к этому аккаунту/чату. Никакого способа отправить в произвольный chat ID не реализовано. Если оба пути запрещены, live event delivery заблокирован.
4. Проверить подписку именно в нужном чате Киры, verification, fake событие и его реальную обработку. Только после этого заявлять пробуждение dot. Ключ/URL callback выдаёт ChatGPT при подписке; они не извлекаются из персональных файлов.

Права самой bot credential/session шире серверной allowlist и этим кодом не ограничиваются. Legacy Telethon остаётся отдельным отключённым вариантом; его полноправная session не используется групповым gateway.
