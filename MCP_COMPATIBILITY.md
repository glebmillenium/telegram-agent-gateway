# Локальная диагностика MCP

Текущий HTTP gateway поддерживает MCP2 `2026-07-28`. Это описание существующего протокола, не подтверждение совместимости Grok.

Проверить контракт без listener, туннеля, Telegram и чтения реальных секретов:

```powershell
.\.venv\Scripts\python.exe .\scripts\probe_protocol_local.py --temp-parent $env:TEMP
```

Скрипт создаёт новый временный fake runtime вне checkout, обращается к ASGI-приложению внутри процесса и закрывает/удаляет только своё временное состояние. Внешний HTTP не используется. Тестовая авторизация фиксированная и не предназначена для публичного endpoint.

Проверенные результаты:

| Запрос | HTTP | JSON-RPC error |
|---|---:|---:|
| Без authentication | 401 | -33001 |
| MCP2 tools/list | 200 | — |
| MCP2 tools/call ping | 200 | — |
| initialize | 404 | -32601 |
| Иная версия протокола | 400 | -32022 |
| Нет MCP-Method | 400 | -32020 |
| GET /mcp | 405 | — |

Для POST `/mcp` нужны `Content-Type: application/json`, `Accept: application/json, text/event-stream`, `Authorization`, `MCP-Protocol-Version`, `MCP-Method`; для tools/call также `MCP-Name`. Версия и метод должны совпасть с телом запроса; `_meta` содержит `io.modelcontextprotocol/protocolVersion` и `io.modelcontextprotocol/clientCapabilities`.

Ответ сейчас JSON. Initialize/legacy handshake, GET SSE и автоматическое переключение версий не реализованы. Authentication выполняется до разбора тела и выдачи tools. Диагностика не ослабляет Host/Origin или authentication.

Для проверки Grok нужны фактические возможности его формы подключения и запрос клиента: версия протокола, метод и наличие нужных заголовков, без их секретных значений. Если контракт отличается, это отдельная совместимость, а не основание отключить проверку auth/протокола. Webhook wake и MCP Events также проверяются отдельно.
