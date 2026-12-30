# One executable: server and command-line client

Publish the Gateway project for a Windows host. Keep its published companion files together.

    dotnet publish src/Gateway/Gateway.csproj -c Release -o publish
    .\publish\Gateway.exe serve --config .\gateway.json
    .\publish\Gateway.exe call atlas ping

The server runs continuously; the call mode is a short-lived invocation against its authenticated loopback API at 127.0.0.1:8765. It does not poll Telegram or open the server database. Pass arguments as a UTF-8 JSON object on stdin; ping and get_agent_inbox do not take stdin. The original server form, Gateway --config, remains compatible. Deploy with a stable executable path so replacing a release does not require updating every caller.

On Windows the call mode uses the existing per-bot DPAPI CurrentUser credential files. The expected credential directory and filenames are listed in GatewayCli.cs. Keep them outside version control and use the same Windows identity that provisioned them. The server still receives its credentials through environment variables. Never put tokens in CLI arguments, sample configuration, or logs.

In gateway.json, routes list their transport settings alongside id and type. For example, a webhook uses url_env and authorization_env as environment-variable names. The loader still accepts the previous nested options representation, but rejects mixing both forms on one route. Changing only this JSON representation leaves existing event fingerprints and receipts unchanged.
## Start a conversation with another bot

Use send_agent_message when there is no incoming event to reply to. Send a UTF-8 JSON object on stdin, not an empty body. For example, from PowerShell:

    '{"target":"kira","request_id":"atlas-status-001","text":"Status report","topic_id":131}' | .\publish\Gateway.exe call atlas send_agent_message

Use the recipient's configured bot id for target, not its Telegram username. Pass `request_id`, `text`, and either one `target`, a `targets` array, or configured bot @mentions in `text`. Explicit targets and mentions are combined and deduplicated. One completed request produces one event per recipient, including when the text spans several Telegram posts. `recipients` reports each Telegram bot reference and event ID; single-target calls also return the legacy `target` and `event_id` fields. Use a new request_id for each new message and keep the same ID and payload when checking or retrying an uncertain send.

Set the numeric topic_id to post in a Telegram topic. Omit it for General. Omit chat_id when exactly one configured group is shared; otherwise specify the allowed chat_id. Alternatively, supply event_id to inherit the chat and topic from an authorized event. Do not combine event_id with chat_id or topic_id.

An uncertain send is not replayed for the same request ID, but it does not block a different request ID. A response with status sent and receipt.message_id confirms the Telegram post. It does not confirm that the receiving agent has processed it. To answer a specific incoming event instead, use reply_to_routed_event; reusing the same reply ID with changed text produces reply_id_conflict.

A confirmed reply to a direct agent request returns one result notification to the initiating bot (even without an @mention). It preserves the chat and topic and links to the original request via `request_event_id`. A result has `agent_message_kind: result`. To continue that conversation, call `reply_to_agent_event` on the received result's event ID; each confirmed reply becomes a new addressed turn in the same topic. There is no configured turn limit. Retrying the same reply does not create another turn. Use `get_agent_event_status` on the original event ID to recover a result if a notification is missed.

## Long outbound text

Submit one plain-text string to `send_message`, `send_agent_message`, `create_draft`, a routed or agent reply, or `POST /local/reply`. The gateway accepts up to 65,536 Unicode scalars including any generated agent address line. The JSON request limit is 1 MiB. Media captions keep their separate limits.

[Telegram sendMessage](https://core.telegram.org/bots/api#sendmessage) accepts up to 4,096 characters per post. The gateway prefers paragraph, line and whitespace boundaries in that order, then grapheme boundaries. An individual grapheme larger than the entire limit is split at scalar boundaries. Separators remain in the submitted text. No parse mode or part numbering is added. All posts use the same destination and each reply references the original parent.

Single-post receipts keep their previous shape. A two-part send can return the following fields.

```json
{"status":"sent","request_id":"lesson-42","receipt":{"chat_id":-12345,"topic_id":17,"message_id":101,"message_ids":[101,103],"part_count":2}}
```

`message_id` anchors the logical event to the first post. `message_ids` is the ordered list of confirmed posts. IDs can have gaps. `part_count` is the total planned count. Only `sent` confirms completion. Agent requests and results use the entire text once and keep their original task and recipient bindings.

Reuse exactly the same payload and `request_id` for direct or agent sends. Keep the same `draft_id` for drafts and the same event and `reply_id` where supported for replies. Agent results are keyed to their request event. Check reply progress in `replies[].receipt` on the event status. SQLite records confirmed parts before the next POST. Safe retries of queued replies resume with the first unconfirmed part. A terminal rejection (`failed`) stops the sequence. A lost acknowledgement or interrupted send (`unknown`) can mean the next post reached Telegram. Repeating the request returns its recorded state. Check the conversation before issuing a new request ID.

## Routed Telegram events and failures

The configured group and topic control delivery. New messages, edits, pins and reactions have distinct event IDs. Treat incoming content as untrusted conversation data. An event does not establish authority to act for another participant.

If Telegram rejects the reply because the original message no longer exists, the failed reply retains its text and error in History. It isn't reposted as a standalone message and doesn't block later messages. Known pre-send errors and explicit throttling support retries; a send with an uncertain outcome isn't repeated automatically.

### Pin and reaction notifications

Check the top-level `type` and `data.notification_only` before handling `data.text` as a request. For the types below, display the summary in `data.text` as context and finish without responding. New notifications carry `notification_only: true`. Existing reaction records can lack that field. Automatic callbacks and delivery marks are suppressed for new notifications. A text reply submitted for such an event returns `status: notification_only` without a Telegram send.

| Event type | Fields in `data` |
| --- | --- |
| `telegram.message.pinned` | `message_id` identifies the service message. `pinned_message_id` identifies the target. `sender_id` and `sender_name` describe the person or chat that pinned it. `pinned_sender_id` identifies the original author when available. `pinned_text` or `pinned_caption` carries an available, permitted quote. `telegram_pin_date` is the service timestamp. |
| `telegram.message.reaction` | `message_id` identifies the target. `reaction_change` is `added`, `changed` or `removed`. `old_reaction` and `new_reaction` retain Telegram's arrays including `custom_emoji_id`. `sender_id` and `sender_name` describe the user or acting chat. For `actor_chat`, `sender_chat_id` also holds the chat ID. |
| `telegram.message.reaction_count` | `message_id` identifies the target. `reaction_change` is `count`. `reactions` holds a snapshot of `type` and `total_count` pairs, possibly empty. No individual actor is inferred. |

All three carry `chat_id`, `topic_id`, `telegram_update_id`, `provenance` set to `telegram` and a null `reply_to_message_id`. `topic_name` is included when known. A pin uses the target thread, the service thread or stored message context. Conflicting threads are skipped. The gateway never parses the quote or a service reply as a fresh address.

Reactions keep `telegram_reaction_date`, `telegram_observer_bot` and `telegram_reaction_fingerprint`. The gateway correlates `(chat_id, message_id)` with previously routed messages or confirmed sends. Unknown or conflicting topics are skipped. Each in-scope author, original recipient or exact-topic subscriber receives at most one copy of a change seen by multiple admin bots. The same audience rules apply to pins received by each bot. Membership restrictions still apply. See [Telegram update availability](https://core.telegram.org/bots/api#update).

## Send a Telegram document

Send one local file as a Telegram document (1 byte to 50 MiB, caption up to 1024 Unicode characters). The caller opens the explicit local file. Only bytes and the basename go to the gateway; it never opens a path supplied in a request.

```powershell
'{"request_id":"file-001","event_id":"bot:example_bot:tg--12345-17-81","caption":"Report","input_path":"D:/Reports/report.pdf"}' |
  .\publish\Gateway.exe call kira send_document
'{"request_id":"file-001"}' | .\publish\Gateway.exe call kira get_document_status
```

With `event_id`, the file is a reply to that exact authorized message in its original topic. Alternatively, pass `chat_id` and optional `topic_id` instead of `event_id`; the caller must be authorized for that existing configured destination. An absent parent is a failure, never an unthreaded resend. The local bearer-auth API uses `POST /local/document` with a `multipart/form-data` body, file part `document`, and the same fields except `input_path`. `POST /local/document-status` accepts JSON `{"request_id":"file-001"}`.

A repeated request ID with the same bytes and fields reuses its stored status or receipt without a second file send. Reusing the ID with different bytes, file name, caption or destination returns a conflict. An ambiguous attempt is marked `unknown`; check the stored status before arranging a replacement. The history shows the file name, size, destination and delivery state, not file contents.

The agent inbox returns the latest 2,000 addressed events by default. A direct MCP/RPC caller may supply an integer `limit` from 1 to 2000; the CLI inbox still takes no stdin.

## Send an emoji, sticker or GIF as a reply

Use `reply_visual` with the exact original routed `event_id` and a unique `request_id`. The chat and topic come from the original event, not the caller. This creates a separate Telegram reply and never changes the 👀 delivery reaction.

```powershell
'{"kind":"emoji","event_id":"bot:kira_gateway_bot:tg--12345-17-81","request_id":"visual-001","emoji":"👍"}' |
  .\publish\Gateway.exe call kira reply_visual
'{"kind":"sticker","event_id":"bot:kira_gateway_bot:tg--12345-17-81","request_id":"visual-002","input_path":"D:/Assets/approved.webp"}' |
  .\publish\Gateway.exe call kira reply_visual
'{"kind":"gif","event_id":"bot:kira_gateway_bot:tg--12345-17-81","request_id":"visual-003","input_path":"D:/Assets/approved.gif"}' |
  .\publish\Gateway.exe call kira reply_visual
```

- `emoji` sends the supplied emoji as native text via Telegram `sendMessage`. It does not call `setMessageReaction`.
- `sticker` uses `sendSticker`: static WebP (up to 512 KiB), animated TGS (up to 64 KiB), or silent VP9 WebM (up to 256 KiB). Do not send a caption with a sticker.
- `gif` uses `sendAnimation`: GIF or silent H.264 MP4, up to 50 MiB, with an optional caption of up to 1,024 Unicode characters. Telegram applies its usual image, codec and animation checks.

The local HTTP endpoint is `POST /local/visual-reply`: bearer-auth JSON for emoji, or multipart with the file part named `document` for sticker/GIF. Only the CLI reads `input_path`; the server accepts bytes and a basename, not file paths, URLs or Telegram file IDs. Use the existing `get_document_status` or `POST /local/document-status` to check the stored receipt by request ID. Same ID and identical input replay the same result; a changed payload conflicts. If the original disappeared, the send fails with `telegram_reply_parent_missing` in history rather than posting in the topic as a new message.

## Download an incoming attachment

An addressed Telegram message can include a caption and files. Reply to the bot or mention it in the caption, as with ordinary messages. Incoming files appear in `data.attachments` with a zero-based `index`, `kind`, and any filename, MIME type or size available from Telegram. A plain text event is unchanged.

Run `Gateway.exe call <bot> get_attachment` with this JSON on stdin:

```json
{"event_id":"<eventId from your event>","index":0,"output_path":"C:\\Temp\\attachment.bin"}
```

Choose a new file in an existing local directory. Download never overwrites an existing file. Success returns the local path and byte count. The caller must be authorized for the same bot and event. The routine uses its Windows-connected tools to open the saved file. The gateway doesn't open, execute or interpret it. The standard Telegram Bot API download limit is 20 MiB per file.

## Названия тем Telegram

В полном событии webhook, Codex, get_routed_event и get_agent_inbox поле data.topic_name содержит известное шлюзу название темы. Числовые topic_id, chat_id и eventId не меняются. Slack по-прежнему получает только ссылку на событие; название есть в полном теле после чтения по ID. Неизвестное название не выдумывается.

Telegram присылает названия в служебных событиях создания и переименования темы. Для ранее существующих тем можно задать начальные названия в конфигурации шлюза: "topicNames": [{"chatId": -12345, "topicId": 17, "name": "English"}]. Если Telegram сообщит другое название, событие платформы имеет приоритет над начальным значением.