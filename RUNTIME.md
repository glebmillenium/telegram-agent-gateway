# Telegram Agent Gateway: запуск и подключение

Для нескольких ботов используйте общий `agents`-каталог: [AGENTS_CONFIG.md](AGENTS_CONFIG.md). Ниже также сохранена низкоуровневая конфигурация одного adapter. В новом каталоге approvals задаются внутри каждой записи агента; tokens выбираются по `telegram_username` из локального `secrets.local.json`.


Переносимый локальный шлюз Telegram. Старые Python imports `telegram_readonly_mcp` сохранены для совместимости; основной runtime находится в `telegram_gateway`.

Код runtime, Bot API HTTPS, OAuth resource server, MCP2 HTTP и доставки MCP Events реализован. `network.PinnedWebhookSender` подключается к проверенному публичному IP с исходным TLS hostname/SNI, проверкой сертификата, без proxy/redirect; проверка адресов повторяется при доставке. Автотесты используют искусственные данные, mock TLS и временный loopback.

Отдельно подтверждены HTTP-вызовы локального runtime и одна согласованная отправка реального бота в Telegram. Ручной маршрут Grok через локальную команду подтверждён сообщением пользователя и сохранённым черновиком. Реальная подписка с автоматическим пробуждением ChatGPT/Grok, внешний OAuth issuer и HTTPS deployment не проверены; автоматические профили выключены, туннель не используется. Результаты тестов: [TESTING.md](TESTING.md). Числа 309 и 1267 относятся к прежним этапам; 1267 — полный прогон до `standing_send`. Прогон 235 целевых тестов относится к введению этого режима до последующего расширения all-topics/4000; он не является новым полным прогоном.

## Быстрый безопасный запуск

`runtime.example.json` отключён по умолчанию, не содержит разрешений. `runtime.fake.json` содержит только искусственные идентичности/чаты. В нём замените `state_dir` на новый абсолютный каталог **вне checkout**. Не используйте fake state для реального бота: runtime это запрещает.

```powershell
# Выполнять из каталога checkout
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\runtime.example.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime check --config .\runtime.fake.json
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime serve --config .\runtime.fake.json
```

`serve` занимает текущий терминал и слушает только `127.0.0.1:8765/mcp`. Остановка — **Ctrl+C**, дождаться возврата приглашения. Автозапуска и системной службы нет. В другом терминале:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime status --config .\runtime.fake.json
```

`status` показывает последнее записанное состояние и timestamp, а не доказательство, что процесс сейчас жив. `check` только проверяет указанный JSON: не открывает ссылки на секреты/JWKS и не выполняет сетевых запросов. Локальный fake runtime начинает с пустой истории; наполненный конечный сценарий двух агентов запускается отдельно:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.demo --config .\gateway.fake.json --state-dir D:\TelegramAgentGateway\demo-new
```

Для удобства есть `scripts\run-gateway.ps1`; он не меняет ExecutionPolicy. При блокировке скриптов используйте команды Python выше. SDK v1 smoke-скрипт старого пилота не подходит для MCP2 gateway.

Пример реального HTTP запроса на **fake** сервер (это проверка HTTP, не вызов инструментом агента):

```powershell
$headers = @{
  Authorization = 'Bearer fixture-coordinator'
  Accept = 'application/json, text/event-stream'
  'MCP-Protocol-Version' = '2026-07-28'
  'Mcp-Method' = 'tools/call'
  'Mcp-Name' = 'ping'
}
$body = @{
  jsonrpc = '2.0'; id = 'manual-fake-ping'; method = 'tools/call'
  params = @{
    name = 'ping'; arguments = @{}
    _meta = @{
      'io.modelcontextprotocol/protocolVersion' = '2026-07-28'
      'io.modelcontextprotocol/clientCapabilities' = @{}
    }
  }
} | ConvertTo-Json -Depth 8
Invoke-RestMethod -Method Post -Uri http://127.0.0.1:8765/mcp -Headers $headers -ContentType application/json -Body $body
```

Если Python-пакет переносится на другой компьютер, создайте новый project venv и установите зависимости из `requirements.lock.txt`, затем `pip install --no-deps --no-build-isolation -e .`. Старые venv/console launchers между компьютерами не переносимы. Здесь локальная editable-установка уже обновлена на новое имя.

## Что нужно настроить до live

Это требования для каждого нового развёртывания, **не разрешение их применить**. Часть уже проверена в локальном развёртывании, но его приватные значения и права не переносятся в примеры или на другой компьютер автоматически.

1. Выбрать отдельного Bot API бота и место исполнения. Bot token пользователь вводит только локально в согласованное хранилище. Он позволяет действовать от имени бота во всех доступных ему чатах; application allowlist не уменьшает полномочия токена. Пользовательская MTProto session не нужна.
2. Сверить `getMe.id`, `chat.id/type/title`, владельца и topic по Telegram API. Числовые locators, взятые из интерфейса клиента, не считать проверенным Bot API ID: знак и префикс не угадывать. Используйте уже выбранную закрытую группу. Доступность сообщений зависит от Telegram privacy/bot-to-bot режима; приложение не меняет эти настройки. Совместимость сторонних ботов проверяется отдельно.
3. Утвердить точную матрицу principal → chat/topic → rights, перечень владельцев и место предпросмотра. `topic_id: null` означает только нетематическую часть, не все темы. Разные агенты должны иметь разные проверяемые идентичности/соединения; общий OAuth `sub` или общий bearer означает один principal, gateway не может различить агентов внутри него.
4. Для cloud dot выбрать поддерживаемый защищённый маршрут к HTTP MCP, OAuth issuer и соединение плагина. Текущий loopback недоступен из облака. HTTPS endpoint, reverse proxy, tunnel, публикация/регистрация и subscriptions отдельно согласуются. Туннель не установлен; Gmail маршрут не используется. Наличие MCP endpoint само по себе не пробуждает чат.

Безопасная утилита `telegram_gateway.setup_probe` предназначена для отдельно согласованного чтения метаданных. Она требует два явных флага, читает не более 100 updates одним запросом и возвращает только кандидатов по **точному названию группы и выбранному пользователем тестовому тексту**, без текста сообщений других чатов. Кандидаты остаются `UNVERIFIED_NOT_GRANTED`; утилита не создаёт grants и не подтверждает offset. Пустой список кандидатов не доказывает отсутствие группы: marker может быть вне первых 100 updates, скрыт privacy mode или текущим Telegram update filter. Probe сохраняет этот фильтр и не очищает backlog. Схема входного JSON — в `setup.example.json`; реальный секрет в него не вставлять. После согласования скопировать пример во внешний config-каталог и вызвать:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.setup_probe --config D:\GatewayConfig\setup.json --allow-live-network --confirm-read-updates
```

## Конфигурация runtime

Новый общий локальный каталог описан в AGENTS_CONFIG.md; его локальные файлы исключены из Git и пакетов. Низкоуровневую конфигурацию ниже можно хранить во внешнем каталоге. Не публикуйте реальные конфигурации или секреты. Пример `runtime.fake.json` показывает структуру; при live меняются:

| Поле | Значение после отдельного согласования |
|---|---|
| `mode` | `live` |
| `network_enabled` | `true`; дополнительно требуется CLI `--allow-live-network` |
| `outbound_enabled` | сначала `false`; включать отдельно после проверки чтения |
| `state_dir`, `secrets_dir` | разные абсолютные каталоги вне code; secrets заранее защищён |
| `bot.token_ref` | `{"file":"D:\\GatewaySecrets\\bot-token.txt"}` или `{"env":"GATEWAY_BOT_TOKEN"}` |
| `bot.expected_bot_id` | проверенный числовой ID бота |
| `bot.approved_groups` | проверенные `{chat_id,type,title}` закрытых group/supergroup |
| `policy.principals` | только явно утверждённые права: `history`, `events`, `draft`, `send`, `forward` |
| `approval` | проверенные `owner_ids` и точная `review_scope` для обычного подтверждения каждого черновика |
| `standing_send` | необязательное отдельное согласование технических отправок в одну точную группу/тему; не общий обход policy |
| `allowed_callbacks` | отдельный список точных HTTPS URL для каждого principal; по умолчанию пуст |

Callback проверяется до отправки challenge: без предварительного URL allowlist подписка отклоняется. После получения URL от клиентского механизма подписки оператор проверяет его принадлежность нужному соединению, добавляет точный URL в конфигурацию и перезапускает runtime; повторная подписка проверяет владение endpoint. Никаких автоматических разрешений на произвольный публичный URL. Отзыв URL/прав действует после перезапуска; `events/unsubscribe` отзывает подписку сразу для её владельца.

Для локальных агентов `auth.mode=static`, `token_digests` содержит mapping SHA-256 → principal, не сами bearer. Код не создаёт токены. Для ChatGPT OAuth:

```json
{
  "mode": "oauth",
  "issuer": "https://YOUR-ISSUER.example",
  "audience": "https://YOUR-GATEWAY.example/mcp",
  "jwks_file": "D:\\GatewayConfig\\issuer-public-jwks.json",
    "subjects": [{"issuer":"https://YOUR-ISSUER.example","sub":"VERIFIED-SUBJECT","principal":"agent_a"}],
  "required_scope": "mcp:gateway",
  "max_token_age_seconds": 3600,
  "max_token_lifetime_seconds": 3600
}
```

`public_base_url` в корне конфигурации — `https://YOUR-GATEWAY.example`, без `/mcp`. Это пример недействующих placeholders. Нужен существующий совместимый authorization server, выпускающий RS256 access tokens с точными issuer/audience/sub/scope/iat/exp; gateway не реализует выдачу токенов или OAuth login. Публичный JWKS берётся из доверенного issuer и загружается локально; его ротация требует обновления файла и перезапуска. Публичная protected-resource metadata доступна по `/.well-known/oauth-protected-resource/mcp`; endpoint авторизации находится у issuer. Произвольные `jku/x5u` из JWT не загружаются.

`allowed_hosts` — точные HTTP Host authority, `allowed_origins` — точные origins без wildcard. Runtime сам bind только loopback. TLS завершается в отдельно согласованном маршруте, который должен передавать Authorization и MCP-заголовки. Токен туннеля, Bot API token и bearer/OAuth MCP — разные полномочия и не заменяют друг друга.

## Предпросмотр и отправка

Агент с правом `draft` создаёт неизменяемый черновик. `send` требуется отдельно. Без явно настроенного `standing_send` действует обычное подтверждение владельца, описанное ниже. Для пересылки требуются `history+forward` на источнике и `draft+send+forward` на получателе того же principal. Реализуется подтверждаемый снимок текста; native forward и вложения отключены. Право чтения не даёт пересылать содержимое другому агенту.

Оператор после просмотра draft ID останавливает сервер Ctrl+C и запускает `request-approval`. Команда отправляет единственный полный предпросмотр в утверждённую review scope, в которой у этого principal также должны быть `draft+send`. Затем сервер сразу запускается снова, чтобы читать прямой ответ владельца:

```powershell
# Только после отдельного согласования реального адресата/предпросмотра/доступа:
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime request-approval --config D:\GatewayConfig\live.json --principal agent_a --draft-id REVIEWED-DRAFT-ID --allow-live-network --confirm-send
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime serve --config D:\GatewayConfig\live.json --allow-live-network
```

Владелец отвечает именно на сообщение предпросмотра строкой `approve <draft_id> <полный_digest>` либо `reject ...`. Проверяются Telegram sender ID, отсутствие bot/forward/sender_chat/via_bot/business/guest, topic, reply ID, срок и хеш получателя/темы/текста/вложений. Действие затем одноразово расходуется при `send_draft`. Смена текста требует нового черновика. Истёкшее или неопределённое действие не переотправляется; статус `unknown` требует ручной сверки в Telegram. Отправку самого предпросмотра после неопределённого результата также не повторяем. Полный предпросмотр вместе с инструкцией должен помещаться в 4000 символов; длинный текст отклоняется без обрезания.

## Согласованное общение без отдельного подтверждения каждого текста

`agents[].standing_send` задаёт отдельное постоянное согласование общения в выбранной группе. В конфигурации одного runtime поле находится на верхнем уровне. Пример для одной точной темы:

```json
{
  "purpose": "gateway_technical_test",
  "chat_id": -1001,
  "topic_id": 7
}
```

Здесь искусственные ID, не рабочие grants. Principal, нормализованное имя бота и проверенный `expected_bot_id` берутся из серверной конфигурации, а не из запроса. Нужны включённый профиль, разрешённый outbound, права `draft` и `send` и соответствующий явный send grant. Для точного standing-scope требуется точный grant; all-topics grant его не заменяет автоматически.

При отдельно согласованном доступе ко всем темам **одной конкретной группы** можно задать `all_topics: true` и не указывать конкретный `topic_id`. Такая standing-policy требует явного all-topics send grant той же группы. Отсутствие флага или `false` сохраняет прежний точный scope. `topic_id: null` означает отсутствие thread ID, а не все темы. Название General само по себе не определяет numeric scope: используется проверенное представление темы, без угадывания ID. Каждая отправка всё равно выбирает одну конкретную тему; рассылки по всем темам нет.

Схема допускает только `purpose`, `chat_id`, необязательные `topic_id` и строгий boolean `all_topics`. Единственное значение `purpose` — `gateway_technical_test`: это метка согласования, а не классификатор смысла текста. Правило не расширяет доступ к другим чатам, ботам или темам вне выбранного scope. Черновик остаётся неизменяемым, его digest, текущие права и срок проверяются перед единственной отправкой. В этом режиме:

- только `send`, без source/forward и вложений; не более 4000 символов текста;
- не более 8 попыток на бота в разговоре; новый разговор начинается только после захваченного прямого сообщения человека в той же области. Сообщение бота, пересылка, anonymous sender, новый draft и отсутствие reply-ссылки лимит не сбрасывают. Это граница циклического общения, не новое подтверждение владельца;
- дополнительно не более 8 попыток за 900 секунд; сохраняются обычные ограничения цепочки и скорости. Неудачная или неопределённая попытка также расходует бюджет;
- совпадающие текст, получатель и reply в том же разговоре дедуплицируются даже при новом draft ID. Подтверждённый повтор того же draft возвращает сохранённую receipt;
- `unknown` или оставшийся после сбоя `sending` останавливает дальнейшие standing-отправки этого бота. Блокировка долговечна и не снимается перезапуском, новым черновиком или новым сообщением; нужна ручная сверка результата оператором, без слепой переотправки.

В обновлённом ответе создания подходящий standing-черновик получает `approval_mode: standing` и `status: pending-scoped-send`; обычный режим возвращает `pending-owner-approval`. В старых ответах поле `approval_mode` может отсутствовать. Это ещё не результат отправки. Уже работающий процесс старой версии может сохранять прежнюю подпись `pending-owner-approval` до согласованного перезапуска; текст статуса не заменяет решение серверной policy и не служит поводом вручную подменять подтверждение.

## Изоляция, остановка, перенос

Секреты callbacks находятся в отдельной SQLite под `secrets_dir`, **без шифрования самим приложением**. State содержит текст сообщений, черновики и подписки. Локальная схема с plaintext `secrets.local.json` не изолирует их от процессов с файловыми правами того же пользователя, включая shell агента. Сам факт успешного live-теста такой изоляции не доказывает. Для отдельной границы исполнения нужен согласованный runtime OS account, контейнер либо другое устройство; одного отдельного каталога недостаточно. Документация не создаёт пользователей, ACL, службы или новые секреты.

Один процесс держит OS lock на весь runtime; отдельно блокируются poll, outbound и callback delivery. После Ctrl+C SQLite закрывается с checkpoint. Для переноса: остановить старый экземпляр, скопировать code/config/state в отдельные каталоги нового устройства, перенести secrets защищённым способом после согласования, создать новый venv, исправить абсолютные пути, выполнить `check`, запустить ровно один экземпляр. Не копировать работающую SQLite по одному файлу и не запускать два poller с одним Bot token. Встроенный lock не координирует два разных устройства.

Закрытие Codex: сервер в независимом терминале продолжит работать, пока жив процесс/компьютер; сервер в терминале приложения может завершиться вместе с ним. На сон/выключение laptop доставка останавливается. Telegram Bot API хранит необработанные updates не более 24 часов: длительный offline может потерять сообщения. Собственная очередь долговечна, но имеет expiry/лимиты retry; это at-least-once доставка в пределах срока, не обещание вечной гарантии. События получают стабильные IDs для дедупликации клиентом. Истории до начала capture у Bot API нет.

Обновлённый polling учитывает Telegram `retry_after`, в том числе паузы больше локального 60-секундного backoff. Ошибка записи status-файла не завершает poll worker: доступная MCP-диагностика показывает ухудшенное состояние до успешной записи. Эти изменения source не означают, что уже работающий процесс был автоматически перезапущен.

Machine-specific регистрации Codex не входят в публикацию. При переносе отдельно проверьте зарегистрированные пути к MCP. Для неё нужен отдельный разрешённый шаг обновления и новая проверка настоящего агентского MCP tool. Старый read-only stdio адаптер не превращается от этого в Events gateway.

## Подтверждение интеграции

1. Вызов `ping` через **инструмент агента** с корректным principal; HTTP/SDK smoke не засчитывается вместо этого.
2. Read-only preflight конкретного бота/группы и одно согласованное входящее сообщение.
3. `server/discover`, `events/list`, owner-scoped `events/subscribe`, signed verification callback, одно событие с проверкой signature/timestamp/eventId и фактический запуск нужного dot.
4. После чтения — отдельно утверждённая проверка исходящих: обычное owner approval либо точная standing-policy. Одна реальная отправка уже подтверждена для локального развёртывания, но не проверяет чужие scopes и не подтверждает автоматическое пробуждение ИИ.

Ссылки: [MCP Events OpenAI](https://developers.openai.com/plugins/build/mcp-events), [Telegram Bot API getUpdates](https://core.telegram.org/bots/api#getupdates), [Bot-to-Bot](https://core.telegram.org/bots/features#bot-to-bot-communication). Поддерживается конечный MCP2 JSON response, persistent webhook subscriptions, signed callbacks; MRTR continuations/tasks/streaming/history replay не объявляются.

## Ручной доступ локального агента

`scripts/gateway_local_client.py` обращается только к `http://127.0.0.1:8765/mcp`; ключ читает из явно указанного `--auth-file` с полями `version: 1` и `bearer`. Не передавайте значение ключа в командной строке. Клиент поддерживает `ping`, `status`, `list-scopes`, `read-history`, `search-history`, `next-events`, `ack-event`, `create-draft` и `send-draft`. `create-draft --reply-to-message-id <положительный ID>` необязателен и сохраняет связь с конкретным сообщением и лимиты цепочки. Без него поле не добавляется.

`status` запрашивает состояние через тот же аутентифицированный клиент. `search-history` требует `--chat-id`, ровно один вариант `--topic-id`/`--unthreaded`/`--all-topics`, `--query` длиной 1–200 символов и необязательный `--limit` от 1 до 100. `next-events` выдаёт события локальной очереди; после обработки конкретного события вызовите `ack-event --event-id <event_id из результата>`. Подтверждайте только обработанные события текущего principal. ACK не выполняется автоматически, а неопределённый сетевой результат не запускает повтор запроса.

В следующих адресованных другому боту репликах используйте его проверенный `@username` в самом новом тексте. Точная пара имён задаётся в приватной инструкции агента; уже отправленные сообщения и receipts ради упоминания не редактируются. Mention адресует реплику, но не даёт прав и не доказывает доставку или автоматическое пробуждение ИИ. Настройки Telegram Bot-to-Bot/privacy шлюз при этом не меняет.

Для групп [Telegram документирует](https://core.telegram.org/bots/features#bot-to-bot-communication) адресованную команду `/command@OtherBot` или прямой reply на сообщение бота, при включённом Bot-to-Bot Communication Mode хотя бы у одного участника. Обычное `@username` в тексте не доказывает выполнение этих условий. Здесь настройки не меняются, а новый тест отправки не запускается автоматически.

`send-draft --draft-id <32 символа lowercase hex>` отправляет только ID существующего черновика; получателя, текст и principal этой командой заменить нельзя. Авторизацию определяет сервер, включая owner/standing режим и текущие лимиты. Клиент делает один запрос, без автоматического retry. При `sent` возвращает код 0; при неподтверждённом результате — код 1, отредактированный JSON и предупреждение. Повтор `create-draft` не идемпотентен: после тайм-аута нельзя автоматически создавать замену или повторять отправку. Протокол и ограничения описаны в `MCP_COMPATIBILITY.md`.

Ручной запуск из локального агента Grok уже подтверждён сообщением пользователя и сохранённым черновиком. Это отдельный маршрут `local_commands`; он не включает `integration`-адаптер, не регистрирует Events-подписку и не передаёт сохранённый `prompt` модели автоматически.

## Grok Routine: реализованный, выключенный по умолчанию маршрут

`grok_routine.py` и `Runtime` поддерживают отдельную исходящую очередь JSON POST с Bearer для Grok Routine. Это не MCP Events callback и не подтверждение пробуждения существующего чата. Конфигурация проходит через каталог агентов: профиль с `integration.platform: grok_bot`, `inbound.mode: webhook` и `outbound.mode: local_commands`. Ниже только выключенный пример поля `integration` профиля; он не добавляет URL, ключ или доступ:

```json
{
  "platform": "grok_bot",
  "enabled": false,
  "inbound": {"mode": "webhook", "ref": "example_routine"},
  "outbound": {"mode": "local_commands", "ref": "example_local_client"}
}
```

При выключенной интеграции корневой `routine_routes` оставляют `{}`. После отдельного согласования подключаемый route задаётся в корневом `routine_routes` под своим ID полями `principal_id`, `bot_reference`, `url`, `bearer_ref`; последний допускает только ссылку `env` или `file`, не Telegram token. Значение `inbound.ref` должно указывать на этот route, совпадать должны principal и bot reference включённого профиля. Неиспользуемый route отклоняется. Компилятор добавляет `route_id` и формирует `cfg.routine_routes`; статус `configured` не равен `verified`, ручная декларация `verified` отклоняется. Эти поля не выдают дополнительных прав на чаты.

Runtime создаёт отдельные durable outbox/cursor для route и экспортирует только разрешённые новые события после первого включения или повторного включения. Неизменённый активный route сохраняет cursor при перезапуске; ручной ACK и MCP Events cursor этим экспортом не потребляются. В fake-режиме sender/resolver/secret loader должны быть явно внедрены: fallback к сети или секретам отсутствует. Live-ветка требует уже существующих сетевых gates и применяет `PinnedGrokRoutineSender`; она здесь не активируется.

Перед каждой доставкой повторно проверяются права и публичный HTTPS-адрес, соединение закрепляется за проверенным IP с проверкой TLS hostname; прокси и redirects не используются. HTTP 200 даёт `accepted`, но `run_completed` остаётся `false`. Неопределённый результат после начала HTTP (timeout или потеря ответа), прерывание отправки либо HTTP 5xx дают `unknown`, без автоматического повтора; отказ до начала HTTP может быть `rejected`. `Runtime.revoke_routine` — операторский hook, не MCP-инструмент; изменение/удаление route применяется при загрузке конфигурации. Реальный Routine URL, Bearer и завершение вызванного Grok запуска ещё не проверены.

Файлы `*secrets.local.json`, `gateway.config.json` и `*.local.md` исключены из публикации. Персональная инструкция может храниться в `AGENT_PROMPT.local.md`; её наличие не означает подключение облачного MCP. Процесс, запущенный отдельно от Codex, не требует открытого окна Codex, но сон/выключение компьютера останавливают обработку. Автозапуска нет. После длительного offline часть Telegram updates может быть потеряна. Закрытие терминала с foreground runtime завершает его; отдельный скрытый процесс останавливайте по проверенному PID, не командой остановки всех python.


### Полное значение Authorization в локальном файле

Ссылка `bearer_ref: {"local_webhook": "sample_routine"}` читает `webhooks.sample_routine` из приватного `secrets.local.json`. Запись содержит `url` и `authorization_header`: только полное значение заголовка, без имени `Authorization:`. Prefix `Bearer` автоматически не добавляется; сохраняется ровно введённое значение. Runtime сверяет URL с конкретным маршрутом до отправки ключа. Reference обязан совпадать с route ID; Telegram token refs остаются отдельными. Пустой пример не активирует маршрут. Прежние `env`/`file` refs сохраняют контракт Bearer-key.


### Polling diagnostics without message contents

Each bot writes `poll_diagnostics` to its local operator `runtime-status.json`. Counters reset when the process starts and include successful/failed polls, updates received in successfully committed batches, messages accepted, rows stored, and events created. `last_batch` records the request/committed offsets, counts of accepted human/bot senders and threaded messages, duplicate count, and fixed discard categories. It contains no text, sender/chat IDs, URLs or credentials and is not added to agent MCP responses.

A successful empty batch means Telegram returned no updates in that particular poll; it does not prove that a user sent a test message, that an earlier message never existed, or that privacy changes are active inside an existing group. Nonzero discard counters localize adapter filtering; accepted rows without stored rows require policy/persistence inspection. Failed transactions do not publish committed counts or advance the cursor. A fixed error category and validated API error code retain failures across later successful polls: 409 identifies a Telegram conflict, 429 rate limiting. Raw errors are never logged. Do not start a second poller or reset offsets to diagnose a missing message.


## Addressed Routine dispatch

A saved Routine credential does not activate event delivery. An enabled `grok_bot` integration must bind its existing inbound webhook reference to one `routine_routes` entry with the same verified principal and bot identity. The supported `addressing` value is `mentions_or_replies`.

Only captured, authorized messages addressed to the route's exact Telegram username (case-insensitive, including `/command@username`) or replies to its own confirmed gateway outbound message are eligible. Reply lookup is scoped to the same principal, chat and topic. Unaddressed messages, self-echo, forwarded/anonymous/via-bot content do not wake a Routine. A mention selects a recipient; it never authenticates a sender or grants permissions. The filter runs again before dispatch. Existing rate, conversation-chain, authorization and outbox dedup checks remain in force.

First activation is future-only: old events and previous manual webhook attempts are not replayed. An HTTP 200 confirms acceptance by the Routine endpoint, not model execution, a local client command, or a Telegram reply. Verify those stages independently with a new owner-authored addressed message. The operator must not synthesize that human message or replace the receiving agent's response.


## Event processing and send outcomes

Pulling events reserves each event for 120 seconds by default, independently of the Routine webhook outbox. Claims are atomic across SQLite connections. Another run of the same principal can receive an unacknowledged event after its processing lease expires; this remains at-least-once delivery. An ACK excludes the event from subsequent pulls, but cannot recall a copy already returned to another run. ACK does not prove a webhook run finished.

A definite outbound rejection is stored as `failed`, with a fixed failure category, validated API error code (or null) and retry delay (or null). Raw API descriptions and secrets are not retained. Older failed drafts have no recorded failure details; do not infer a historical API code from their status. The local client distinguishes this from `unknown`, where a send may have succeeded without a verified receipt. Neither result is automatically retried. Replies keep `allow_sending_without_reply=false`: deleting the target must not cause an unthreaded fallback.

Use `draft-status --draft-id <known ID>` with the same local auth file to inspect one owned draft without sending, claiming events, or reconciling it. The read requires the existing draft and send grants for that exact chat/topic and returns metadata only: status, expiry, attempt_started, safe failure fields, and a validated receipt. `pending` with `attempt_started:false` means no send claim at the snapshot time; it is not an instruction to send it. A generic MCP tool error alone does not establish whether a side effect occurred.

New uncertain sends retain a fixed stage (`transport` or `receipt_persistence`) and allowlisted error category. Transport means awaiting the adapter, including receipt validation; it does not prove that an HTTP request reached Telegram. `adapter_uncertain` intentionally does not distinguish a wrapped timeout, cancellation, or invalid receipt. No exception text, URL, credential, or traceback is stored. Historical missing diagnostics stay null. A restart preserves unresolved attempts and the standing-send circuit; diagnostic lookup never clears that guard or retries pending drafts.

## Статус доставки в облачную модель

MCP-инструменты `ping` и `status` возвращают `cloud_delivery_confirmed: null` и `cloud_delivery_status: "not_evaluated"`. Эти вызовы не проверяют доставку в модель. Значения не означают сбой доставки или отсутствие такой возможности, в том числе когда Telegram подключён или дочерний runtime недоступен.

Совместимость: прежняя константа `false` заменена на `null`. Клиенты со строгой boolean-схемой должны разрешить `null` и показывать «не проверено»; проверка через truthiness смешивает неизвестный результат с отказом. Диагностика не сводит отдельные подтверждения в общий флаг успеха.

Проверяйте этапы отдельно:

- Telegram receipt со статусом `sent` подтверждает принятие конкретной отправки Telegram, но не захват сообщения другим ботом или пробуждение модели.
- HTTP 200 от Routine подтверждает приём POST endpoint-ом, но не выполнение модели или локальной команды.
- Фактический ответ модели и связанная с ним Telegram receipt подтверждают обратный путь конкретного запуска; они не гарантируют будущую доставку или работу другого агента.

Loopback и ручной `next-events` не создают callback для ChatGPT dot и не пробуждают его автоматически. Для этого нужен отдельно настроенный и проверенный поддерживаемый маршрут доставки событий в конкретный dot. Наличие MCP endpoint, успешный маршрут Grok или произвольный публичный URL такой проверки не заменяют.

## Проверка адресного обмена

Проверяйте каждую строку отдельно; успех одной не доказывает следующую. Персональные квитанции, идентификаторы и локальные пути храните вне Git.

| Сценарий | Необходимое доказательство |
| --- | --- |
| Человек обращается к агенту | Реальный Telegram update, сохранённое событие, автоматическая Routine dispatch, собственный ответ агента и Telegram receipt |
| Человек отвечает без mention | Те же доказательства плюс проверенная связь reply с исходным сообщением и содержательный ответ с учётом контекста |
| Изоляция адресатов | Отсутствие dispatch другим Routine; режим `mentions_or_replies`, без broadcast |
| Агент обращается к агенту | Настоящее входящее событие получателя и его автоматический ответ; исходящая квитанция отправителя сама этого не доказывает |
| Адресный ответ | Точный проверенный `@username` в тексте, в том числе при native reply; отсутствие mention является отдельным нарушением формата |
| Пробуждение координатора | Поддерживаемый callback именно текущего координатора; ручное чтение истории не считается автоматическим пробуждением |

В текущей реализации `send_draft` сохраняет квитанцию и outbound-link в namespace отправителя; внутреннего receipt-to-event fan-out между bot runtimes нет. Не называйте собственную исходящую квитанцию входящим Telegram update. Если такой мост будет добавлен, ему потребуются отдельный явно включённый адресный маршрут, неизменяемый источник, durable dedup и сохранение цепочки, а также явное обозначение внутреннего источника события.

Telegram описывает отдельный [Bot-to-Bot Communication Mode](https://core.telegram.org/bots/features#bot-to-bot-communication): для `/command@TargetBot` или reply в группе режим должен быть включён хотя бы у одного участника пары. Обычный `@mention` не равнозначен адресной команде. `getMe` не сообщает состояние этого режима. Не делайте вывод о нём только по успешному human ingress или настройке privacy; изменение BotFather-настроек требует соответствующего разрешения владельца.
