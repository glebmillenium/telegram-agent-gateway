# Проверки

Последний полный baseline 25 октября 2026 (до последующей подготовки multi-webhook import): **1658 passed, 0 failures/errors, 76.00 с**. JUnit: `gateway-regression-20261025.xml` (локальный артефакт). Тесты используют fake/mock/локальный loopback, без реальных Telegram-токенов и внешних webhook-вызовов.

Проверены standing/all-topics, multi-bot isolation, Grok Routine outbox/config/runtime, полный Authorization из local_webhook с привязкой к точному URL, redaction, независимые cursors, отзыв маршрутов, restart/dedup/unknown без autoretry. Исправлены два замечания независимого review: полный cleanup после ошибки одного ресурса и разгрузка переполненной outbox. Это не доказательство автономного запуска ИИ или реального обратного ответа.

После этого добавлены multi-webhook parser и disabled pending profiles: **63 целевых теста прошли, 0 ошибок, 0.36 с**. Полный suite после этого небольшого расширения не повторялся.

## Исторические прогоны

Предыдущий полный прогон после профилей платформ и локального клиента: **1267 passed, 0 failures/errors, 61,17 с**. JUnit: `validation/gateway-final-local-results.xml` (локальный игнорируемый артефакт). Отдельно проверен реальный loopback HTTP с разрешённой live-конфигурацией: auth, scope isolation и создание черновика; Telegram-отправок не было.

# Проверки

После интеграции `all_topics` **1189 тестов прошли, 0 failures/errors/skipped, 52,65 с**. Флаг проверен сквозь config/policy, Bot API, aggregate history/search/events, runtime/router, MCP tool schemas и subscriptions. Старые null-scopes и ID подписок сохраняются; finite topic grants не дают whole-group доступ; неизвестные флаги/чужие чаты закрыты. Подтверждения и исходящие остаются привязаны к одной точной теме. Все эти тесты используют fake/mock/loopback, без реального Telegram и credentials.

Локальная ASGI-диагностика `scripts/probe_protocol_local.py` прошла 7 проверок существующего MCP2 контракта. Совместимость Grok она не подтверждает: новая версия протокола/handshake не реализовывалась. См. [MCP_COMPATIBILITY.md](MCP_COMPATIBILITY.md).

Независимый review применённого и подготовленного all-topics кода не оставил открытых P1/P2. Итоговый общий прогон выполнен после разрешённой интеграции runtime/router/protocol.

Предыдущий многоботовый baseline:  **1060 тестов прошли, 0 failures, 0 errors, 0 skipped; 64,72 с** на Windows / Python 3.14. Полный прогон выполнен после интеграции общего каталога, загрузчика токенов и всех исправлений review. Это fake/mock/временный loopback; автоматические тесты не читали реальные токены и не обращались в Telegram.

Включены 21 сценарий MultiRuntime, 17 сценариев MultiEvents и отдельный сквозной тест настоящего локального HTTP с двумя fake-ботами. Проверены одинаковые Telegram IDs в разных ботах, маршрутизация только по проверенному principal, изоляция истории/очередей/подписок/подтверждений, сбой и перезапуск одного бота, отмена shutdown/restart, rate limits и сохранение unknown send без автоматического повтора. Загрузчик проверяет только выбранный token: повреждённая запись другого бота не блокирует исправного. Общая схема/дублирующиеся имена по-прежнему fail closed.

Отдельная проверка сборки на искусственном canary подтвердила: `secrets.local.json` и `gateway.config.json` не попадают в wheel/sdist; пустые примеры входят в sdist. Настоящие локальные файлы при сборочной проверке не читались. Независимый source review не оставил открытых P1/P2.

Локальные XML/evidence находятся в игнорируемом `validation/`. Доставка в облачный dot, внешняя OAuth-интеграция и работа реальных ботов в группе остаются отдельной проверкой; HTTP-тест не является вызовом инструмента облачного агента.

Исторические результаты до многоботового расширения:

Основной runtime прошёл полный локальный прогон **814 тестов, 0 ошибок, 37.90 с** на Windows / Python 3.14. Это проверка кода на fake/mock/loopback, не подтверждение реального Telegram или cloud dot.

После удаления персональных примеров из вывода legacy login и test fixtures повторно пройдены **132 профильных теста, 0 ошибок, 2.40 с**. Полный результат 814 относится к runtime baseline перед этой подготовкой публикации.

Проверены:

- настоящий временный loopback HTTP: 401 без auth, authenticated MCP2 ping, штатная остановка;
- discovery/subscribe → fake Bot updates → изолированные очереди/callbacks → SQLite restart/dedup;
- запрет доступа к чужим chat/topic/history/search/subscriptions и подмены principal;
- draft → fake предпросмотр → подтверждение только проверенным владельцем → одна fake отправка;
- crash/cancellation/unknown outcome без автоматической повторной отправки;
- OAuth issuer/audience/sub/scope/iat/exp, public JWKS и запрет произвольной загрузки JWT key URL;
- DNS/SSRF, TLS peer pin/SNI/Host, запрет redirects, signature/replay/expiry/revocation;
- проверка startup gates и невозможность перенести fake state в live;
- недоверенное происхождение bot/forward/anonymous/business/guest;
- setup probe без offset ACK, изменения update filter, отправки или автоматической выдачи прав.

Независимый source review не оставил открытых P1/P2. Реальный TLS deployment, Telegram, OAuth issuer и dot interoperability остаются отдельными этапами.

Для воспроизведения из checkout:

```powershell
& .\.venv\Scripts\python.exe -m pytest -q
```

При недоступности системного pytest temp используйте `--basetemp` с новым пустым каталогом, доступным текущему пользователю. Не меняйте ACL ради тестов. Локальные отчёты, machine-specific конфиги и state исключены из публикации.

## Проверка после добавления переносимых профилей (2026-10-25)

Полный актуальный прогон: **1743 passed, 0 failed**, 70.72 s. Включает multi-bot runtime, scoped standing send, Grok outbox, изоляцию, хранение локальных секретов и 22 проверки renderer. Использовались fake/mock и локальные loopback fixtures; этот результат не подтверждает Telegram B2B или автономный ответ модели из Routine.
