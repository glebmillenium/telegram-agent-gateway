# Telegram Agent Gateway: запуск и подключение

Переносимый локальный шлюз Telegram. Старые Python imports `telegram_readonly_mcp` сохранены для совместимости; основной runtime находится в `telegram_gateway`.

Код runtime, Bot API HTTPS, OAuth resource server, MCP2 HTTP и доставки MCP Events реализован. Проверки используют искусственные данные, mock TLS и временный loopback. Реальные Telegram, OAuth issuer, HTTPS deployment и пробуждение этого dot ещё не проверены. Результаты: [TESTING.md](TESTING.md). Исходный fake baseline сохранён в локальных отчётах, исключённых из публикации.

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
  Authorization = 'Bearer fixture-kira'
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

Это список будущих конкретных решений, **не разрешение их применить**. Ни одно из них этим этапом не выполнено.

1. Выбрать отдельного Bot API бота и место исполнения. Bot token пользователь вводит только локально в согласованное хранилище. Он позволяет действовать от имени бота во всех доступных ему чатах; application allowlist не уменьшает полномочия токена. Пользовательская MTProto session не нужна.
2. Сверить `getMe.id`, `chat.id/type/title`, владельца и topic по Telegram API. Числовые locators, взятые из интерфейса клиента, не считать проверенным Bot API ID: знак и префикс не угадывать. Используйте уже выбранную закрытую группу. Доступность сообщений зависит от Telegram privacy/bot-to-bot режима; приложение не меняет эти настройки. Совместимость сторонних ботов проверяется отдельно.
3. Утвердить точную матрицу principal → chat/topic → rights, перечень владельцев и место предпросмотра. `topic_id: null` означает только нетематическую часть, не все темы. Разные агенты должны иметь разные проверяемые идентичности/соединения; общий OAuth `sub` или общий bearer означает один principal, gateway не может различить агентов внутри него.
4. Для cloud dot выбрать поддерживаемый защищённый маршрут к HTTP MCP, OAuth issuer и соединение плагина. Текущий loopback недоступен из облака. HTTPS endpoint, reverse proxy, tunnel, публикация/регистрация и subscriptions отдельно согласуются. Туннель не установлен; Gmail маршрут не используется. Наличие MCP endpoint само по себе не пробуждает чат.

Безопасная утилита `telegram_gateway.setup_probe` предназначена для будущего согласованного чтения метаданных. Она требует два явных флага, читает не более 100 updates одним запросом и возвращает только кандидатов по **точному названию группы и выбранному пользователем тестовому тексту**, без текста сообщений других чатов. Кандидаты остаются `UNVERIFIED_NOT_GRANTED`; утилита не создаёт grants и не подтверждает offset. Её пока не запускали с реальным токеном. Пустой список кандидатов не доказывает отсутствие группы: marker может быть вне первых 100 updates, скрыт privacy mode или текущим Telegram update filter. Probe сохраняет этот фильтр и не очищает backlog. Схема входного JSON — в `setup.example.json`; реальный секрет в него не вставлять. После согласования скопировать пример во внешний config-каталог и вызвать:

```powershell
& .\.venv\Scripts\python.exe -m telegram_gateway.setup_probe --config D:\GatewayConfig\setup.json --allow-live-network --confirm-read-updates
```

## Конфигурация runtime

Внешний JSON конфигурации хранится отдельно от code/state/secrets. Не храните реальные конфигурации или секреты в репозитории. Пример `runtime.fake.json` показывает структуру; при live меняются:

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
| `approval` | проверенные `owner_ids` и `review_scope`; обязательны для исходящих |
| `allowed_callbacks` | отдельный список точных HTTPS URL для каждого principal; по умолчанию пуст |

Callback проверяется до отправки challenge: без предварительного URL allowlist подписка отклоняется. После получения URL от клиентского механизма подписки оператор проверяет его принадлежность нужному соединению, добавляет точный URL в конфигурацию и перезапускает runtime; повторная подписка проверяет владение endpoint. Никаких автоматических разрешений на произвольный публичный URL. Отзыв URL/прав действует после перезапуска; `events/unsubscribe` отзывает подписку сразу для её владельца.

Для локальных агентов `auth.mode=static`, `token_digests` содержит mapping SHA-256 → principal, не сами bearer. Код не создаёт токены. Для ChatGPT OAuth:

```json
{
  "mode": "oauth",
  "issuer": "https://YOUR-ISSUER.example",
  "audience": "https://YOUR-GATEWAY.example/mcp",
  "jwks_file": "D:\\GatewayConfig\\issuer-public-jwks.json",
  "subjects": [{"issuer":"https://YOUR-ISSUER.example","sub":"VERIFIED-SUBJECT","principal":"kira"}],
  "required_scope": "mcp:gateway",
  "max_token_age_seconds": 3600,
  "max_token_lifetime_seconds": 3600
}
```

`public_base_url` в корне конфигурации — `https://YOUR-GATEWAY.example`, без `/mcp`. Это пример недействующих placeholders. Нужен существующий совместимый authorization server, выпускающий RS256 access tokens с точными issuer/audience/sub/scope/iat/exp; gateway не реализует выдачу токенов или OAuth login. Публичный JWKS берётся из доверенного issuer и загружается локально; его ротация требует обновления файла и перезапуска. Публичная protected-resource metadata доступна по `/.well-known/oauth-protected-resource/mcp`; endpoint авторизации находится у issuer. Произвольные `jku/x5u` из JWT не загружаются.

`allowed_hosts` — точные HTTP Host authority, `allowed_origins` — точные origins без wildcard. Runtime сам bind только loopback. TLS завершается в отдельно согласованном маршруте, который должен передавать Authorization и MCP-заголовки. Токен туннеля, Bot API token и bearer/OAuth MCP — разные полномочия и не заменяют друг друга.

## Предпросмотр и отправка

Агент с правом `draft` создаёт неизменяемый черновик. `send` требуется отдельно. Для пересылки требуются `history+forward` на источнике и `draft+send+forward` на получателе того же principal. Реализуется подтверждаемый снимок текста; native forward и вложения отключены. Право чтения не даёт пересылать содержимое другому агенту.

Оператор после просмотра draft ID останавливает сервер Ctrl+C и запускает `request-approval`. Команда отправляет единственный полный предпросмотр в утверждённую review scope, в которой у этого principal также должны быть `draft+send`. Затем сервер сразу запускается снова, чтобы читать прямой ответ владельца:

```powershell
# Только после отдельного согласования реального адресата/предпросмотра/доступа:
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime request-approval --config D:\GatewayConfig\live.json --principal kira --draft-id REVIEWED-DRAFT-ID --allow-live-network --confirm-send
& .\.venv\Scripts\python.exe -m telegram_gateway.runtime serve --config D:\GatewayConfig\live.json --allow-live-network
```

Владелец отвечает именно на сообщение предпросмотра строкой `approve <draft_id> <полный_digest>` либо `reject ...`. Проверяются Telegram sender ID, отсутствие bot/forward/sender_chat/via_bot/business/guest, topic, reply ID, срок и хеш получателя/темы/текста/вложений. Действие затем одноразово расходуется при `send_draft`. Смена текста требует нового черновика. Истёкшее или неопределённое действие не переотправляется; статус `unknown` требует ручной сверки в Telegram. Отправку самого предпросмотра после неопределённого результата также не повторяем. Полный предпросмотр вместе с инструкцией должен помещаться в 4000 символов; длинный текст отклоняется без обрезания.

## Изоляция, остановка, перенос

Секреты callbacks находятся в отдельной SQLite под `secrets_dir`, **без шифрования самим приложением**. State содержит текст сообщений, черновики и подписки. Эти данные и Bot token должны быть недоступны shell/filesystem агентов. Нужен отдельно согласованный runtime OS account, контейнер или другое устройство с отдельным доступом; одного отдельного каталога недостаточно. Здесь пользователи/ACL/службы/ключи не создавались. До конкретного решения по изоляции реальные секреты не вводить.

Один процесс держит OS lock на весь runtime; отдельно блокируются poll, outbound и callback delivery. После Ctrl+C SQLite закрывается с checkpoint. Для переноса: остановить старый экземпляр, скопировать code/config/state в отдельные каталоги нового устройства, перенести secrets защищённым способом после согласования, создать новый venv, исправить абсолютные пути, выполнить `check`, запустить ровно один экземпляр. Не копировать работающую SQLite по одному файлу и не запускать два poller с одним Bot token. Встроенный lock не координирует два разных устройства.

Закрытие Codex: сервер в независимом терминале продолжит работать, пока жив процесс/компьютер; сервер в терминале приложения может завершиться вместе с ним. На сон/выключение laptop доставка останавливается. Telegram Bot API хранит необработанные updates не более 24 часов: длительный offline может потерять сообщения. Собственная очередь долговечна, но имеет expiry/лимиты retry; это at-least-once доставка в пределах срока, не обещание вечной гарантии. События получают стабильные IDs для дедупликации клиентом. Истории до начала capture у Bot API нет.

Machine-specific регистрации Codex не входят в публикацию. При переносе отдельно проверьте зарегистрированные пути к MCP. Для неё нужен отдельный разрешённый шаг обновления и новая проверка настоящего агентского MCP tool. Старый read-only stdio адаптер не превращается от этого в Events gateway.

## Подтверждение интеграции

1. Вызов `ping` через **инструмент агента** с корректным principal; HTTP/SDK smoke не засчитывается вместо этого.
2. Read-only preflight конкретного бота/группы и одно согласованное входящее сообщение.
3. `server/discover`, `events/list`, owner-scoped `events/subscribe`, signed verification callback, одно событие с проверкой signature/timestamp/eventId и фактический запуск нужного dot.
4. После чтения — отдельно утверждённый fake→реальный сценарий предпросмотра и одного текста.

Ссылки: [MCP Events OpenAI](https://developers.openai.com/plugins/build/mcp-events), [Telegram Bot API getUpdates](https://core.telegram.org/bots/api#getupdates), [Bot-to-Bot](https://core.telegram.org/bots/features#bot-to-bot-communication). Поддерживается конечный MCP2 JSON response, persistent webhook subscriptions, signed callbacks; MRTR continuations/tasks/streaming/history replay не объявляются.
