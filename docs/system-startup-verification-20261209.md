# Unified startup acceptance, 2026-12-09 UTC

Executed on an interactive Windows session, against the
installed C# runtime `D:\TelegramAgentGateway\dotnet-runtime`. Final status
checked at `2026-12-09T23:15:54Z` (2026-12-10 07:15:54 local host time).

The new startup module and entry script were installed into `production`.
Task registration and the actual Start menu shortcut **Telegram Gateway** were
created and exercised. This is deployed orchestration; the transport and tray
binaries were not rebuilt or replaced. Their SHA-256 values, the tray DLL and
the existing credential launcher `Start-Gateway.ps1` match the pre-installation
snapshot. No messages were sent by these checks and no route/secret/message
storage changes were made. Bot overview checks use the existing local ping API.

| Check | Observed result |
| --- | --- |
| Open actual Start menu shortcut | Controller PID 25392 started and adopted Gateway PID 2720 and tray PID 14364; neither component restarted |
| Application health | HTTP 200, runtime `dotnet`, status `ok`; controller state `ready` |
| Enabled logon entry | Only `TelegramGateway-CSharp-System` has an enabled logon trigger; Interactive principal, three controller failure retries |
| Component task ownership | Original transport and tray tasks remain enabled/running, each with zero triggers and zero independent failure retries |
| Old Python task | Remains disabled |
| Actual tray context menu | One gateway icon; working status, Start disabled while running, Stop/Restart and bot overview enabled |
| Normal menu command `Exit tray` | Tray task returned 0, controller recorded Desired=false/action=paused and did not respawn it during the eight-second observation; Gateway PID 2720 and HTTP 200 unchanged |
| Reopen the same Start menu shortcut | Restored one tray, PID 19460; same controller and same Gateway PID 2720, healthy |
| Unexpected tray termination | Only verified stable tray PID 19460 was terminated; task result -1 was observed, controller automatically restored a single tray PID 22968; transport unchanged and HTTP 200 |
| Open bot overview from actual tray menu | Visually inspected fresh Overview tab: six configured bots, all six local APIs responding |
| Isolated lifecycle checks | `tests/system/Startup.Tests.ps1`: 20 passed, including intentional Stop, Restart stop/start phase, normal exit, persisted intent, new logon, occupied component and bounded retries |
| Final deployment check | Controller 25392, Gateway 2720, tray 22968; state ready, healthy=true, HTTP 200; deployed module/entry hashes match source |

Not exercised live: a real Windows logoff/login, transport Stop/Start/Restart,
transport crash recovery, or external end-to-end Telegram/Slack/webhook
delivery. The working transport was kept running throughout. Intentional
transport Stop/Restart behavior is covered by the isolated lifecycle checks
and the unchanged original tray implementation. No Git push was performed during this acceptance run.

## Rollback

The pre-change task definitions, prior file/shortcut manifest and standalone
restore script are saved at:

`D:\TelegramAgentGateway\startup-backup-YYYYMMDD-HHMMSS`

Run in PowerShell 7 as the same task owner:

```powershell
& 'D:\TelegramAgentGateway\startup-backup-YYYYMMDD-HHMMSS\Restore-SystemStartup.ps1' `
  -BackupDirectory 'D:\TelegramAgentGateway\startup-backup-YYYYMMDD-HHMMSS'
```

Rollback stops only the new controller and restores startup registration;
it does not stop the transport or tray. Rollback was prepared and inspected,
not executed against the accepted live installation.
