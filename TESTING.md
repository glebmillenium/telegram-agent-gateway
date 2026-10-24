# Проверки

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
