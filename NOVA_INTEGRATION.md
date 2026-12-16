# NovaDock & N.O.V.A. Integration Guide

**NovaDock** (forked from `JustNightt/OpenPixel` v0.5.151) includes a local-first **N.O.V.A. Control Bridge** (`csharp/Services/NovaControlBridge.cs`) so N.O.V.A. can control every feature of NovaDock with voice commands over zero-latency IPC.

## 1. Transports

1. **Named Pipe (Lowest Latency, Recommended for N.O.V.A.):**
   - Pipe: `\\.\pipe\NovaDockControl`
   - Protocol: Newline-delimited JSON (`{"action":"...","params":{...}}\n` → `{"ok":true,...}\n`)
2. **Loopback HTTP:**
   - `POST http://127.0.0.1:47823/nova/command` (JSON body `{"action":"...","params":{...}}`)
   - `GET http://127.0.0.1:47823/nova/command?action=media.toggle`
   - `GET http://127.0.0.1:47823/nova/state` (returns live JSON snapshot of media, mic, volume, brightness, toggles, web drawer, theme, reminders, agents, and N.O.V.A. status)
   - `GET http://127.0.0.1:47823/nova/capabilities` (returns full machine-readable action list)
3. **CLI Dispatch:**
   - `OpenPixel.exe --nova-cmd "{\"action\":\"mic.toggle\"}"`

## 2. Supported Voice Command Actions

- **N.O.V.A. Presence:** `nova.status` (`status`, `step`)
- **Island & Tabs:** `island.show` (`tab`), `island.hide`, `island.visibility` (`hidden`), `island.tab` (`tab`: `music`, `web`, `notifications`, `shelf`, `clipboard`, `widgets`, `controls`, `launcher`, `novadeck`, `calls`, `agents`, `memory`), `island.lock` (`locked`)
- **Media:** `media.play`, `media.pause`, `media.toggle`, `media.next`, `media.prev`, `media.seek` (`seconds`)
- **Mic & Calls:** `mic.mute`, `mic.unmute`, `mic.toggle`
- **In-Island Web Drawer & Ad Blocker:** `web.open` (`url`, `title`), `web.close`, `web.adblock.toggle` (`enabled`)
- **System HUD & Quick Controls:** `system.volume` (`level` | `delta` | `mute`), `system.brightness` (`level` | `delta`), `system.wifi.toggle` (`enabled`), `system.bluetooth.toggle` (`enabled`), `system.nightlight.toggle` (`enabled`), `system.focus.toggle` (`enabled`), `system.powermode` (`index`: `0`/`1`/`2`), `system.snip`, `system.record` (`start`), `system.colorpicker`, `system.lock`, `system.sleep`
- **Reminders & Notifications:** `reminder.add` (`title`, `minutes`, `repeat`), `reminder.snooze` (`minutes`), `reminder.done`, `notifications.clear`
- **Themes, Shape, Taskbar & NovaDeck:** `theme.set` (`LiquidGlass`, `CandyGlass`, `Acrylic`, `Black`, `PureBlack`, `Graphite`, `Rose`, `Lavender`, `Peach`, `Sakura`), `shape.set` (`Island`, `Notch`), `taskbar.toggle` (`enabled`), `widgets.toggle` (`enabled`), `novadeck.toggle` (`enabled`)

## 3. Changes Applied in This Fork (Ready for Windows Build)

- **Removed:** Stream Chat (`PanelId.Chat`, `ChatDrawer`, `SettingsCategory.Streaming`) and OBS Recording Pill (`OBS REC` pill).
- **Added:** Built-in Ad & Tracker Blocker (`csharp/Services/WebAdBlocker.cs`) in `WebViewWindow.cs` with live blocked-request counter and shield toggle (`WebAdBlockerEnabled`).
- **Focused:** AI Coding Agent Monitor (`AntigravityOnlyAgentMonitor = true`) tracks **Antigravity** (and N.O.V.A.) by default.
- **Rebranded:** UI strings, Web Drawer, Onboarding, Settings, and Android/iOS companion (`NovaDeck`) rebranded from OpenPixel to **NovaDock** / **NovaDeck** while keeping internal `OpenPixel.*` namespaces and `OpenPixel.csproj` intact so existing build/test scripts work cleanly.

## 4. Next Steps on Windows (for Antigravity)

```powershell
dotnet build OpenPixel.csproj -c Release
.\OpenPixel.exe --self-test
```

Verify compilation of `NovaControlBridge.cs` and `WebAdBlocker.cs`, test `POST http://127.0.0.1:47823/nova/command`, and optionally rename `AssemblyName` / `OpenPixel.csproj` to `NovaDock.csproj` once the build is green.
