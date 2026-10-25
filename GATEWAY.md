> Здесь сохранены архитектура и сценарий первого fake MVP. Его baseline в 309 тестов — исторический, не результат нового прогона. Сетевые adapters/runtime теперь реализованы; подтверждены локальные HTTP-вызовы и одна согласованная Telegram-отправка. Актуальные режимы и границы: [RUNTIME.md](RUNTIME.md), результаты: [TESTING.md](TESTING.md).

# Локальный Telegram gateway — архитектура и исходный fake MVP

Это расширение того же проекта. Пакет `telegram_gateway` отделён от старого `telegram_readonly_mcp`: групповой Bot API не загружает Telethon, пользовательские session или credentials. Первый fake-этап обходился без Telegram и сетевого listener. Текущий runtime уже поддерживает реальные Bot API и loopback HTTP, но `Protocol` и наличие endpoint сами по себе не создают подключение к ChatGPT. Автоматическое пробуждение ChatGPT/Grok не подтверждено, профили автоматической интеграции выключены; Tunnel не используется.

## Права и границы

`gateway.fake.json` — только два синтетических примера, не live grants: `coordinator` имеет history/events/draft/send в группе `-1001` без темы; `bpm` — history/events в группе `-1002`, topic `7`. Все остальные права запрещены. `topic_id=null` означает только сообщения без темы, а не все темы группы. Отдельные права: `history`, `events`, `draft`, `send`, `forward`. Search использует history и ту же область данных.

Identity выдаёт доверенный transport/authenticator. `agent_id`, `owner`, `principal` в теле запроса не заменяют её. В fake используются фиксированные общеизвестные fixture-строки, исключительно в памяти; они не являются production credentials. Реализованы static bearer и OAuth resource-server verifier; внешний OAuth issuer настраивается отдельно, gateway не выдаёт его токены. Нельзя выставлять facade в сеть с FakeAuthenticator.

Policy проверяется сервером при каждой операции, исполнении ранее созданного draft и доставке подписки. History/search/event queue/drafts/tool catalog принадлежат конкретному principal. `forward` требует history+forward у источника и draft+send+forward у получателя для того же principal. API передачи данных другому principal нет. Каждый webhook callback дополнительно привязывается к владельцу серверной политикой; доступный публичный URL и успешный challenge сами по себе не доказывают эту привязку.

Нельзя обещать обнаружение происхождения произвольного текста, вручную вставленного агентом в новый draft. Логическая policy не защищает от пользователя ОС, способного менять код или базу. Локальный plaintext-файл и отдельный каталог не дают изоляции от shell агента; для такой границы нужна отдельно согласованная защищённая среда исполнения.

## Что работает локально

- Bot API adapter с внедряемым transport: `getUpdates` (long polling), нормализация group/supergroup, точные chat/topic grants или явный all-topics grant одной группы, фильтрация до сохранения и bounded text. Реальный `network.BotHTTPTransport` реализован отдельно; fake transport сети не касается. Нет автоматического управления webhook и generic RPC. Private/business/guest namespaces не смешиваются с группой.
- SQLite WAL: cursor и dedup сохраняются атомарно с маршрутизацией; сообщения, task/reply links и очереди разделены по principal. OS file lock допускает одного активного poll consumer. После сбоя неподтверждённые события повторяются с тем же ID, backoff, лимитом попыток и expiry. Есть ограничения глубины, времени и числа шагов цепочки плюс rate caps.
- Immutable draft содержит principal, bot namespace, действие, recipient/topic, text, attachment descriptors/digests, source snapshot, task/reply и expiry. Обычный режим требует прямой reply проверенного человека-владельца на challenge с полным digest. Отдельный `standing_send` связывает заранее согласованные отправки с конкретными principal, ботом, группой и темой либо явно всеми темами этой одной группы. Он не берёт разрешения из текста Telegram. Bot, forwarded, anonymous sender_chat, via/business/guest provenance не дают approvals. Текст сообщений всегда данные, не инструкции.
- Claim отправки и consumption approval атомарны. Повтор завершённой операции возвращает receipt. Timeout/обрыв/падение после `sending` означает `unknown`, без автоматического повтора; нужен ручной разбор и новое решение владельца. Native forward выключен: разрешённый forward формирует immutable snapshot. Отправка вложений пока запрещена, хотя descriptors входят в digest.
- MCP2 `server/discover`, `events/list/subscribe/unsubscribe`: persistent owner-scoped subscriptions, finite TTL, verification challenge, Standard Webhooks HMAC, стабильный eventId, retry, expiry/revocation. Реализованный `network.PinnedWebhookSender` повторно проверяет публичные DNS-адреса, подключается к закреплённому IP с исходным TLS SNI/hostname и проверкой сертификата, без redirects/proxy. Fake sender не открывает sockets. `2xx` означает приём, не завершение задачи dot; реальное автоматическое пробуждение остаётся отдельной непроверенной интеграцией.

Текущий standing-режим сохраняет неизменяемый черновик и все проверки адресата. Он запрещает forward/вложения, ограничивает текст 4000 символами, допускает не более 8 попыток на разговор и 8 за 900 секунд; бюджет разговора обновляет только захваченное прямое сообщение человека. Эквивалентный content/reply дедуплицируется, а неопределённый исход ставит долговечную блокировку следующих standing-отправок. Полная схема и различие `approval_mode` описаны в [RUNTIME.md](RUNTIME.md).

История Bot API — только локально захваченные сообщения. Telegram хранит недоставленные updates не дольше 24 часов: после длительного offline потеря возможна. Полного catch-up за произвольный срок нет. Cursor `null` в MCP Events означает отсутствие ретроспективного replay; durable queue обеспечивает повторы уже поставленных в очередь событий активных подписок. При отсутствии подписки новые события в неё задним числом не попадают.

Bot-to-Bot режим существует, но зависит от включённого режима, privacy/admin settings и поведения конкретного бота. Совместимость внешних ботов в этом этапе не проверялась. Автоматически менять настройки Telegram или удалять существующий webhook нельзя. Источники: [Bot API](https://core.telegram.org/bots/api#getupdates), [Bot-to-Bot](https://core.telegram.org/bots/features#bot-to-bot-communication), [MCP Events](https://developers.openai.com/plugins/build/mcp-events).

## Запуск и остановка Windows

Используется существующий venv; новые библиотеки не требуются. Команды ниже запускают конечный offline сценарий, не listener и не сервис. Каталог состояния должен быть новым и вне checkout.

```powershell
Set-Location D:\repos\mcp\telegram-agent-gateway
$env:PYTHONPATH = "$PWD\src"
.\.venv\Scripts\python.exe -m telegram_gateway.demo --config .\gateway.fake.json --state-dir (Join-Path $env:TEMP "telegram-gateway-demo-01")
```

Ожидается JSON `result: PASS`, два isolated principals, два fake callback, одна fake отправка и отказ чужому scope. `telegram_connected=false`, `dot_wakeup_verified=false` относятся к этому offline demo. Сценарий сам заканчивается; досрочная остановка Ctrl+C. Для нового прогона выбрать новый пустой state-dir, не удалять неизвестные базы. Долгоживущий runtime запускается отдельной командой `serve`, описанной в [RUNTIME.md](RUNTIME.md).

Тесты:

```powershell
$env:PYTHONPATH = "$PWD\src"
.\.venv\Scripts\python.exe -m pytest -q -p no:cacheprovider --basetemp D:\Temp\User\telegram-gateway-tests-01
```

`--basetemp` должен указывать на новый выделенный каталог: pytest очищает этот каталог. Не указывать каталог с чужими файлами. Если общий pytest temp недоступен, использовать новый каталог внутри writable workspace, не менять ACL.

## Code / config / state / secrets и перенос

Code: этот checkout и версии dependencies. Config: reviewed policy отдельно, без secret values. State: внешняя SQLite и её `-wal`/`-shm`, lock files; код отвергает state внутри checkout. Secrets: callback signing secrets через отдельный SecretStore; SQLiteSecretStore — внешний отдельный файл, plaintext at rest, не OS vault. Fake demo использует MemorySecretStore и теряет секреты после завершения; durable subscriptions без своего secret store продолжить доставку не смогут. Для live необходимо отдельно выбрать защищённый secrets provider и runtime boundary. SQLite не объявляется шифрованным или read-only credential.

Для локального каталога пользователь выбрал приватные `gateway.config.json` и plaintext `secrets.local.json` рядом с кодом; они исключены из Git и пакетов. Состояние по-прежнему хранится снаружи. Это описывает размещение файлов, не защиту от процессов того же пользователя и не разрешение читать их произвольно.

Перенос: остановить старый процесс и убедиться, что он завершён; выполнить штатное close/checkpoint; скопировать config и state согласованным способом, secrets передавать отдельно пользователем; на новом хосте установить закреплённые зависимости, проверить paths/policy и только затем запустить единственный экземпляр. Не копировать открытую SQLite одним файлом без WAL. Старый consumer не запускать параллельно. Перенос между устройствами не обеспечивается локальным file lock автоматически — остановка старого экземпляра обязательна. Состояния `sending` на новом экземпляре переводятся в `unknown`; отправки не повторять.

Runtime в независимом терминале или отдельном процессе может продолжить работу после закрытия Codex; foreground-процесс в терминале приложения зависит от его жизненного цикла. Проверяйте конкретный процесс и timestamp статуса. Во сне/при выключении ноутбука сбор событий не работает. Автозапуск и системные службы не установлены; отдельный скрытый процесс останавливают по проверенному PID, а не все процессы Python.

## Следующие конкретные согласования до подключения

1. Identity и изоляция: выбрать trusted authentication для агентов и владельца, защиту кода/state/secrets от изменения агентом; никакого FakeAuthenticator в live endpoint. [Предыдущий план session isolation](RUNTIME.md) относится к будущему account adapter, а не делает Bot API изолированным автоматически.
2. Telegram: для нового развёртывания пользователь вводит bot token локально в согласованной среде, подтверждает closed group, numeric chat/topic IDs и owner IDs; отдельно разрешает членство/нужные Bot-to-Bot настройки. Не извлекать существующие tokens/sessions. Одна локальная live-отправка уже подтверждена; перенос её прав на другие scopes недопустим. Обычный send/forward использует owner approval; отдельная standing-policy не разрешает forward.
3. Доступность ChatGPT: выбрать и отдельно одобрить authenticated HTTPS endpoint либо Secure MCP Tunnel, plugin registration и привязку callback к этому аккаунту/чату. Никакого способа отправить в произвольный chat ID не реализовано. Если оба пути запрещены, live event delivery заблокирован.
4. Проверить подписку именно в нужном чате, verification, fake событие и его реальную обработку. Только после этого заявлять пробуждение dot. Ручной local_commands-маршрут уже имеет подтверждение пользователя и запись черновика; он не заменяет эту проверку. Ключ/URL callback выдаёт ChatGPT при подписке; они не извлекаются из персональных файлов.

Права самой bot credential/session шире серверной allowlist и этим кодом не ограничиваются. Legacy Telethon остаётся отдельным отключённым вариантом; его полноправная session не используется групповым gateway.
