# One executable: server and command-line client

Publish the Gateway project for a Windows host. Keep its published companion files together.

    dotnet publish src/Gateway/Gateway.csproj -c Release -o publish
    .\publish\Gateway.exe serve --config .\gateway.json
    .\publish\Gateway.exe call atlas ping

The server runs continuously; the call mode is a short-lived invocation against its authenticated loopback API at 127.0.0.1:8765. It does not poll Telegram or open the server database. Pass arguments as a UTF-8 JSON object on stdin; ping and get_agent_inbox do not take stdin. The original server form, Gateway --config, remains compatible. Deploy with a stable executable path so replacing a release does not require updating every caller.

On Windows the call mode uses the existing per-bot DPAPI CurrentUser credential files. The expected credential directory and filenames are listed in GatewayCli.cs. Keep them outside version control and use the same Windows identity that provisioned them. The server still receives its credentials through environment variables. Never put tokens in CLI arguments, sample configuration, or logs.

In gateway.json, routes list their transport settings alongside id and type. For example, a webhook uses url_env and authorization_env as environment-variable names. The loader still accepts the previous nested options representation, but rejects mixing both forms on one route. Changing only this JSON representation leaves existing event fingerprints and receipts unchanged.