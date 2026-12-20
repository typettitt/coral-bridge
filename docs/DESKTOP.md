# CoralBridge Desktop

The Windows tray app checks the local detector and charts its inference rate. Closing the window hides it in the notification area. Double-click the icon to reopen it, or right-click and choose **Exit monitor** to stop polling. Neither action changes the Windows service, Frigate, or the TPU.

## Try it without hardware

From the repository root in Windows PowerShell with the .NET 10 SDK installed, run

```powershell
dotnet run --project src/CoralBridge.Desktop -- --demo
```

Demo mode uses simulated samples and hides the sign-in setting. For a reproducible 2× PNG of the demo, replace `--demo` with `--preview "$PWD\dashboard.png"`. The preview command overwrites the specified output.

## Keep the monitor in the tray

Use a stable folder separate from the service. On Windows x64 with the .NET 10 Desktop Runtime, publish and launch the app as your normal user.

```powershell
$folder = Join-Path $env:LOCALAPPDATA 'Programs\CoralBridge.Desktop'
dotnet publish src/CoralBridge.Desktop -c Release -r win-x64 --self-contained false -o $folder
if ($LASTEXITCODE -ne 0) { throw "Publish failed" }
& "$folder\CoralBridge.Desktop.exe"
```

Select **Start in tray at sign-in** to register this executable with `--tray` for the current user. This sets the `CoralBridge.Desktop` value under `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. Use the published EXE directly. The checkbox is disabled when launched through `dotnet CoralBridge.Desktop.dll`.

To remove the app, clear the checkbox before moving or deleting the folder, exit the monitor, then remove just the published desktop folder. To update it in place, exit the monitor and repeat the publish and launch commands.

## Reading the dashboard

- **Edge TPU active** means the service reports healthy and both endpoints report hardware acceleration. Verify [Frigate separately](../README.md#connect-frigate) to confirm traffic from the detector.
- **Throughput** plots up to 60 samples, with the newest on the right. The vertical scale follows the recent peak. The monitor waits two seconds between polls, including while hidden, so the tray tooltip reflects the current state.
- **Pause updates** suspends polling after the current request. Resuming starts a new graph. A missing temperature reading appears as a dash.
- **Detector unavailable** or **No telemetry** clears the readings and retries automatically. Check `http://127.0.0.1:5555/health` and `/stats` on the Windows host. These two local GET endpoints are the monitor's only service requests. For a custom port or a remote service, use `coralctl stats --watch --url <service-url>`.

## Check the connection over SSH

From the published folder, run `dotnet CoralBridge.Desktop.dll --check` in PowerShell.
This loads the dashboard and refreshes it once without opening a window or adding a tray icon.
Check `$LASTEXITCODE` for 0 (healthy with an active TPU), 1 (inactive device or unhealthy report)
or 2 (telemetry unavailable, including an HTTP error).
