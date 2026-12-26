# Windows desktop

Build the Windows variant of the gateway. It uses the same server and CLI as
the headless build and adds the tray and the WPF overview and journal to the same executable.

```powershell
dotnet publish src/Gateway/Gateway.csproj -c Release -r win-x64 `
  --self-contained true -p:GatewayDesktop=true -p:RestoreLockedMode=true
Gateway.exe --config C:\path\to\gateway.json
```

For a direct launch, place gateway.json next to Gateway.exe and double-click
the executable. If the application directory is read-only, set stateDirectory
to an absolute, writable location in that configuration. An optional explicit
config path remains useful for scheduled and test runs.

- Closing the overview with **×** hides the window. Telegram delivery continues.
- Double-click the tray icon to reopen the overview and message history.
- **Stop** stops the server inside the application; **Start** starts it again.
  **Restart** stops and starts that server without replacing the process.
- **Exit** stops the server and closes the application.
- Use `--minimized` after the config path to start in the tray without opening the overview.
- `serve --config` and `call` remain available without opening a window.

## Reading the journal

The journal distinguishes "ID via Slack" (Slack accepted the reference) from
"Read by bot" (the local gateway authorized a request by ID and issued the
response). The read row shows the authenticated bot and credential-source name,
local time to milliseconds, IDs and the exact message text at the time of the
request. A read row confirms that the gateway issued the response, not that an
agent processed it. Older receipts without a payload-format marker and older
text requests are not reconstructed.

## Local checks

With the published directory in $build, run these from the repository root.
Both checks use their own loopback ports and temporary SQLite state. DesktopChecks also
exercises the WPF group tree, per-topic subscriptions, member refresh and host restart
against a loopback Telegram fixture with two disposable bot identities. Neither check
uses production bot credentials or sends to Telegram.

~~~powershell
pwsh -NoProfile -File ./tests/desktop/Smoke.ps1 -GatewayExe "$build/Gateway.exe"
dotnet run --project tests/desktop/DesktopChecks.csproj -c Release -p:GatewayBuild="$build" -- "$build"
~~~

## Switching an existing Windows installation

Set the existing production state directory explicitly in gateway.json; the
desktop application does not move the database. Keep credentials out of JSON
and out of Git. In addition to environment credentials, the Windows desktop
application can load gateway.secrets.dpapi beside its configuration. That file
is a UTF-8 JSON object mapping TGNET_* environment names to values, encrypted
with Windows DPAPI for the same user who runs the app.

Set up one interactive-user logon task to run Gateway.exe --minimized with no
time limit. It opens the desktop gateway with the adjacent configuration but
does not show the overview until requested. Stop the old controller and
components before starting it on the production port. Once the new process
owns that port and health is confirmed, keep the old tasks disabled.

The group catalog adds SQLite tables in place. Keep the existing state directory, JSON
and DPAPI file. Close the old process using **Exit** before replacing the published
files. For rollback, close the new process and restore the previous application files.
Keep the current database so accepted events, replies and polling offsets are not replayed.

## Read-only bot profile catalog

To enable the **Профили ботов** view, set the optional
"profileCatalogFile" in gateway.json to a local JSON path (absolute or relative
to gateway.json). The view supports schemaVersion 1 with version, status and
profiles entries containing id, role, tone, skillRefs (list of names), and an
optional source. The UI only reads the file; it never activates profiles,
changes skills, or accesses provider memory.