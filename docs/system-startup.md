# Gateway application startup on Windows

`TelegramGateway-CSharp-System` is the only enabled logon entry. It runs
`production/Start-System.ps1 -RunController` from the installed runtime. The
Start menu shortcut **Telegram Gateway** calls the same script without that
switch and asks the controller to start or restore the application.

The transport and tray remain separate component tasks:
`TelegramGateway-CSharp` and `TelegramGateway-CSharp-Tray`. Their triggers and
native failure retries are removed; the controller adopts existing stable
processes without restarting them. The shipped transport, tray and credential
launcher binaries/scripts stay unchanged. The tray's Stop/Start/Restart buttons
and bot overview continue to use the original transport task.

The controller observes task results and stable executable ownership. An
unexpected failure is retried with bounded backoff (5 to 60 seconds, eight
attempts per component). A normal tray exit or a task termination requested by
the tray is intentional and is not compensated. Opening **Telegram Gateway**
again explicitly restores both components. A new Windows logon also starts
both. Intent is saved atomically in `production/system-state.json`, scoped to
the current Windows logon so a controller crash does not undo a user's Stop.
Disabled component tasks remain disabled. A foreign listener on the local API
port prevents starting another transport.

This installation targets the existing stable runtime at
`D:\TelegramAgentGateway\dotnet-runtime`, with its local API at
`127.0.0.1:8765`. It does not read credentials or message storage. The
controller records only task/process status, intent and health metadata.

## Install and rollback

Use PowerShell 7 as the interactive user who owns the existing component
tasks. Choose a new backup directory for each installation:

```powershell
./scripts/system/Install-SystemStartup.ps1 `
  -RuntimeDirectory D:\TelegramAgentGateway\dotnet-runtime `
  -BackupDirectory D:\TelegramAgentGateway\startup-backup-YYYYMMDD-HHMMSS
```

Installation saves task XML, replaced startup files, the previous shortcut and
stable component hashes before changing registration. It does not stop or
start either component. Open **Telegram Gateway** afterward to activate the
controller and adopt the running components. The installer refuses to replace
an already running controller; stop only that controller before updating it.

To restore the saved startup registration:

```powershell
./scripts/system/Restore-SystemStartup.ps1 `
  -BackupDirectory D:\TelegramAgentGateway\startup-backup-YYYYMMDD-HHMMSS
```

Rollback stops only the controller, restores its prior registration (if any),
component task definitions, startup files and shortcut. It leaves the working
transport and tray running. No secret, routing or message data is changed.
The backup directory also contains a standalone copy of the rollback script.

Run isolated lifecycle checks with:

```powershell
pwsh -NoProfile -File ./tests/system/Startup.Tests.ps1
```

Live validation should adopt existing processes through the actual shortcut,
check health and a single tray icon, exercise a normal tray exit and restore
through that shortcut. Do not stop the working transport just to test startup.
An actual logoff/login and live transport Stop/Restart require a suitable
maintenance window; isolated checks cover the intentional-stop race.

Live installation and acceptance evidence: [2026-12-09](system-startup-verification-20261209.md).
