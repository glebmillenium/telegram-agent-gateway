# Windows desktop

Build the Windows variant of the gateway. It uses the same server and CLI as
the headless build and adds the tray and bot overview to the same executable.

```powershell
dotnet publish src/Gateway/Gateway.csproj -c Release -r win-x64 `
  --self-contained true -p:GatewayDesktop=true -p:RestoreLockedMode=true
Gateway.exe desktop --config C:\path\to\gateway.json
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

## Local checks

With the published directory in $build, run these from the repository root.
Both checks use their own loopback port and temporary SQLite state, with no bots.

~~~powershell
pwsh -NoProfile -File ./tests/desktop/Smoke.ps1 -GatewayExe "$build/Gateway.exe"
dotnet run --project tests/desktop/DesktopChecks.csproj -c Release -p:GatewayBuild="$build" -- "$build"
~~~

## Switching an existing Windows installation

Keep the existing credential loader and configuration. Configure the loader
to run `Gateway.exe desktop --config <file> --minimized` instead of `serve`.
Use one interactive-user logon task or a Start menu shortcut to that loader.
Before starting the desktop build, shut down the old controller and components
so there is only one owner of the listening port and SQLite state. Remove the
old component and controller task registrations only after verifying the new
entry works. Do not copy or replace the configuration or SQLite state as part
of installing the new executable.