using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using OpenPixel.Core;

namespace OpenPixel.Services
{
    /// <summary>
    /// Seamless local-first control bridge for N.O.V.A. voice commands.
    /// Exposes 100% of NovaDock actions over:
    ///   1. HTTP JSON/Query on http://127.0.0.1:47823/nova/command, /nova/state, /nova/capabilities
    ///   2. Named Pipe IPC on \\.\pipe\NovaDockControl (newline-delimited JSON)
    ///   3. CLI dispatch via --nova-cmd "&lt;json-or-action&gt;"
    /// </summary>
    public static class NovaControlBridge
    {
        public const string PipeName = "NovaDockControl";

        private static CancellationTokenSource _cts;
        private static Thread _pipeThread;

        [DllImport("user32.dll")]
        private static extern bool LockWorkStation();

        [DllImport("powrprof.dll", SetLastError = true)]
        private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

        public static void Start(GlobalAppState state)
        {
            if (state == null || _pipeThread != null) return;
            _cts = new CancellationTokenSource();
            _pipeThread = new Thread(() => RunPipeServerLoop(state, _cts.Token))
            {
                IsBackground = true,
                Name = "NovaDockControlPipe"
            };
            _pipeThread.Start();
        }

        public static void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            _pipeThread = null;
        }

        private static void RunPipeServerLoop(GlobalAppState state, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        PipeName,
                        PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    server.WaitForConnectionAsync(token).GetAwaiter().GetResult();
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 4096, leaveOpen: true);
                    using var writer = new StreamWriter(server, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };

                    while (server.IsConnected && !token.IsCancellationRequested)
                    {
                        string line = reader.ReadLine();
                        if (line == null) break;
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        string resp = ExecuteJsonOrAction(state, line);
                        writer.WriteLine(resp);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    Thread.Sleep(250);
                }
            }
        }

        public static string ExecuteJsonOrAction(GlobalAppState state, string rawInput)
        {
            if (state == null) return "{\"ok\":false,\"error\":\"state-unavailable\"}";
            string trimmed = (rawInput ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) return "{\"ok\":false,\"error\":\"empty-command\"}";

            if (trimmed.StartsWith("{", StringComparison.Ordinal))
            {
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    var root = doc.RootElement;
                    string action = root.TryGetProperty("action", out var aProp) ? (aProp.GetString() ?? "") : "";
                    var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    if (root.TryGetProperty("params", out var pObj) && pObj.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in pObj.EnumerateObject())
                            p[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.ToString();
                    }
                    foreach (var prop in root.EnumerateObject())
                    {
                        if (prop.Name.Equals("action", StringComparison.OrdinalIgnoreCase) ||
                            prop.Name.Equals("params", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!p.ContainsKey(prop.Name))
                            p[prop.Name] = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.ToString();
                    }
                    return ExecuteAction(state, action, p);
                }
                catch (Exception ex)
                {
                    return JsonSerializer.Serialize(new { ok = false, error = "invalid-json", detail = ex.Message });
                }
            }

            return ExecuteAction(state, trimmed, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
        }

        public static string ExecuteAction(GlobalAppState state, string action, IDictionary<string, string> p)
        {
            if (state == null) return "{\"ok\":false,\"error\":\"state-unavailable\"}";
            string cmd = (action ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(cmd)) return "{\"ok\":false,\"error\":\"missing-action\"}";

            string GetStr(string key, string fallback = "") =>
                p != null && p.TryGetValue(key, out string v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : fallback;
            bool TryGetFloat(string key, out float val)
            {
                val = 0f;
                return p != null && p.TryGetValue(key, out string v) && float.TryParse(v, out val);
            }
            bool TryGetBool(string key, out bool val)
            {
                val = false;
                if (p == null || !p.TryGetValue(key, out string v)) return false;
                if (v.Equals("1", StringComparison.Ordinal) || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v.Equals("on", StringComparison.OrdinalIgnoreCase))
                { val = true; return true; }
                if (v.Equals("0", StringComparison.Ordinal) || v.Equals("false", StringComparison.OrdinalIgnoreCase) || v.Equals("off", StringComparison.OrdinalIgnoreCase))
                { val = false; return true; }
                return false;
            }

            try
            {
                switch (cmd)
                {
                    // --- N.O.V.A. Presence & Voice State ---
                    case "nova.status":
                    case "nova.state":
                    {
                        string status = GetStr("status", "Listening");
                        string step = GetStr("step", GetStr("text", "Voice command active"));
                        bool active = !status.Equals("Idle", StringComparison.OrdinalIgnoreCase) &&
                                      !status.Equals("Off", StringComparison.OrdinalIgnoreCase);
                        lock (state.SyncRoot)
                        {
                            state.NovaConnected = true;
                            state.NovaStatusText = status;
                        }
                        if (active)
                        {
                            WindowsSystemHooks.UpsertAgentSession(state, "N.O.V.A.", step, status, -1, false,
                                status.Equals("Needs input", StringComparison.OrdinalIgnoreCase));
                        }
                        WindowsSystemHooks.RequestUiWake();
                        return Ok(cmd, new { status, step });
                    }

                    // --- Island & Navigation ---
                    case "island.show":
                    case "island.open":
                    {
                        PanelId? tab = ParsePanel(GetStr("tab"));
                        IslandMainForm.SetIslandOpen(true, tab);
                        return Ok(cmd, new { tab = tab?.ToString() ?? "" });
                    }
                    case "island.hide":
                    case "island.collapse":
                        IslandMainForm.SetIslandOpen(false, null);
                        return Ok(cmd);
                    case "island.visibility":
                    {
                        bool hidden = TryGetBool("hidden", out bool h) ? h : !state.IslandHidden;
                        IslandMainForm.SetIslandHidden(hidden);
                        return Ok(cmd, new { hidden });
                    }
                    case "island.tab":
                    {
                        PanelId? tab = ParsePanel(GetStr("tab", GetStr("name")));
                        if (!tab.HasValue) return Err(cmd, "unknown-tab");
                        IslandMainForm.SetIslandOpen(true, tab);
                        return Ok(cmd, new { tab = tab.Value.ToString() });
                    }
                    case "island.lock":
                    {
                        bool locked = TryGetBool("locked", out bool l) ? l : !state.Settings.ScreenshotModeBypass;
                        IslandMainForm.SetLockOpen(locked);
                        return Ok(cmd, new { locked });
                    }

                    // --- Universal Media Player ---
                    case "media.play":
                    case "media.pause":
                    case "media.toggle":
                        WindowsSystemHooks.MediaTogglePlayPause(state);
                        return Ok(cmd);
                    case "media.next":
                    case "media.skip":
                        WindowsSystemHooks.MediaNextTrack(state);
                        return Ok(cmd);
                    case "media.prev":
                    case "media.previous":
                        WindowsSystemHooks.MediaPreviousTrack(state);
                        return Ok(cmd);
                    case "media.seek":
                    {
                        if (!TryGetFloat("seconds", out float sec)) return Err(cmd, "missing-seconds");
                        WindowsSystemHooks.SeekMediaPosition(state, Math.Max(0, sec));
                        return Ok(cmd, new { seconds = sec });
                    }

                    // --- Universal Mic Mute & Calls ---
                    case "mic.mute":
                        WindowsSystemHooks.SetGlobalMicMute(state, true);
                        return Ok(cmd, new { muted = true });
                    case "mic.unmute":
                        WindowsSystemHooks.SetGlobalMicMute(state, false);
                        return Ok(cmd, new { muted = false });
                    case "mic.toggle":
                        WindowsSystemHooks.ToggleGlobalMicMute(state);
                        return Ok(cmd, new { muted = state.GlobalMicMuted });

                    // --- In-Island Web Drawer & Ad Blocker ---
                    case "web.open":
                    {
                        string url = GetStr("url", state.PinnedSites.Count > 0 ? state.PinnedSites[0].Url : "https://www.youtube.com");
                        if (!url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                            !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        {
                            url = url.Contains('.') && !url.Contains(' ')
                                ? "https://" + url
                                : "https://www.google.com/search?q=" + Uri.EscapeDataString(url);
                        }
                        lock (state.SyncRoot)
                        {
                            state.CurrentWebDrawerUrl = url;
                            state.CurrentWebDrawerTitle = GetStr("title", "NovaDock Web");
                            state.WebDrawerVisible = true;
                        }
                        IslandMainForm.InvokeOnUi(() => UI.AuxiliaryWindows.UpdateDrawers(state));
                        return Ok(cmd, new { url });
                    }
                    case "web.close":
                        lock (state.SyncRoot) state.WebDrawerVisible = false;
                        IslandMainForm.InvokeOnUi(() => UI.AuxiliaryWindows.UpdateDrawers(state));
                        return Ok(cmd);
                    case "web.adblock":
                    case "web.adblock.toggle":
                    {
                        bool enabled = TryGetBool("enabled", out bool e) ? e : !state.Settings.WebAdBlockerEnabled;
                        lock (state.SyncRoot) state.Settings.WebAdBlockerEnabled = enabled;
                        ConfigManager.Save(state.Settings);
                        return Ok(cmd, new { enabled });
                    }

                    // --- System HUD & Quick Controls ---
                    case "system.volume":
                    {
                        if (TryGetBool("mute", out bool m))
                        {
                            WindowsSystemHooks.ToggleMasterOutputMute(state, showPopup: true);
                            return Ok(cmd, new { muted = state.MasterOutputMuted });
                        }
                        float target = TryGetFloat("level", out float lvl)
                            ? lvl
                            : state.MasterVolume + (TryGetFloat("delta", out float d) ? d : 0f);
                        target = Math.Clamp(target, 0f, 100f);
                        WindowsSystemHooks.SetMasterVolume(state, target, showPopup: true);
                        return Ok(cmd, new { volume = target });
                    }
                    case "system.brightness":
                    {
                        float target = TryGetFloat("level", out float lvl)
                            ? lvl
                            : state.MonitorBrightness + (TryGetFloat("delta", out float d) ? d : 0f);
                        target = Math.Clamp(target, 0f, 100f);
                        WindowsSystemHooks.SetMonitorBrightnessLevel(state, target, showPopup: true);
                        return Ok(cmd, new { brightness = target });
                    }
                    case "system.wifi":
                    case "system.wifi.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.WifiEnabled;
                        WindowsSystemHooks.SetWifiEnabled(state, on);
                        return Ok(cmd, new { wifi = on });
                    }
                    case "system.bluetooth":
                    case "system.bluetooth.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.BluetoothEnabled;
                        WindowsSystemHooks.SetBluetoothEnabled(state, on);
                        return Ok(cmd, new { bluetooth = on });
                    }
                    case "system.nightlight":
                    case "system.nightlight.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.NightLightEnabled;
                        WindowsSystemHooks.SetNightLightEnabled(on);
                        return Ok(cmd, new { nightLight = on });
                    }
                    case "system.focus":
                    case "system.focus.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.FocusModeEnabled;
                        WindowsSystemHooks.SetFocusModeEnabled(state, on);
                        return Ok(cmd, new { focus = on });
                    }
                    case "system.powermode":
                    {
                        int idx = TryGetFloat("index", out float fi) ? (int)fi : (state.PowerModeIndex + 1) % 3;
                        WindowsSystemHooks.SetPowerMode(state, idx);
                        return Ok(cmd, new { powerModeIndex = idx });
                    }
                    case "system.snip":
                        IslandMainForm.InvokeOnUi(() => WindowsSystemHooks.LaunchRegionSnip(state));
                        return Ok(cmd);
                    case "system.record":
                    {
                        bool start = TryGetBool("start", out bool s) ? s : !state.IsRecordingScreen;
                        IslandMainForm.InvokeOnUi(() =>
                        {
                            if (start && !state.IsRecordingScreen) WindowsSystemHooks.StartScreenRecording(state);
                            else if (!start && state.IsRecordingScreen) WindowsSystemHooks.StopScreenRecording(state);
                        });
                        return Ok(cmd, new { recording = start });
                    }
                    case "system.colorpicker":
                        IslandMainForm.InvokeOnUi(() => WindowsSystemHooks.PickScreenColorUnderCursor(state));
                        return Ok(cmd);
                    case "system.lock":
                        LockWorkStation();
                        return Ok(cmd);
                    case "system.sleep":
                        SetSuspendState(false, false, false);
                        return Ok(cmd);

                    // --- Reminders & Notifications ---
                    case "reminder.add":
                    {
                        string title = GetStr("title", GetStr("text", "Voice Reminder"));
                        float mins = TryGetFloat("minutes", out float m) ? Math.Max(0.1f, m) : 10f;
                        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        var item = new ReminderItem
                        {
                            Id = ConfigManager.GetTickMs(),
                            Title = title,
                            DueTimestampMs = ConfigManager.GetTickMs() + (long)(mins * 60_000),
                            DueUnixMs = nowUnix + (long)(mins * 60_000),
                            RepeatRule = GetStr("repeat", "None"),
                            Triggered = false,
                            Completed = false
                        };
                        lock (state.SyncRoot) state.Reminders.Add(item);
                        ConfigManager.SaveRemindersAtomic(state);
                        WindowsSystemHooks.RequestUiWake();
                        return Ok(cmd, new { id = item.Id, title = item.Title, minutes = mins });
                    }
                    case "reminder.snooze":
                    {
                        float mins = TryGetFloat("minutes", out float m) ? Math.Max(1f, m) : 5f;
                        lock (state.SyncRoot)
                        {
                            var active = state.Reminders.FindLast(r => r.Triggered && !r.Completed);
                            if (active != null)
                            {
                                active.Triggered = false;
                                active.DueTimestampMs = ConfigManager.GetTickMs() + (long)(mins * 60_000);
                                active.DueUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + (long)(mins * 60_000);
                            }
                            state.ToastActive = false;
                        }
                        ConfigManager.SaveRemindersAtomic(state);
                        return Ok(cmd, new { snoozedMinutes = mins });
                    }
                    case "reminder.done":
                        lock (state.SyncRoot)
                        {
                            var active = state.Reminders.FindLast(r => r.Triggered && !r.Completed);
                            if (active != null) active.Completed = true;
                            state.ToastActive = false;
                        }
                        ConfigManager.SaveRemindersAtomic(state);
                        return Ok(cmd);
                    case "notifications.clear":
                        lock (state.SyncRoot) state.Notifications.Clear();
                        WindowsSystemHooks.RequestUiWake();
                        return Ok(cmd);

                    // --- Themes, Shape, Taskbar & Widgets ---
                    case "theme.set":
                    {
                        string themeName = GetStr("theme", GetStr("name"));
                        if (!Enum.TryParse<SurfaceTheme>(themeName.Replace(" ", ""), ignoreCase: true, out var theme))
                            return Err(cmd, "unknown-theme");
                        lock (state.SyncRoot) state.Settings.Theme = theme;
                        IslandMainForm.NotifySettingsChanged();
                        return Ok(cmd, new { theme = theme.ToString() });
                    }
                    case "shape.set":
                    {
                        string shapeName = GetStr("shape", GetStr("name"));
                        if (!Enum.TryParse<IslandShape>(shapeName, ignoreCase: true, out var shape))
                            return Err(cmd, "unknown-shape");
                        lock (state.SyncRoot) state.Settings.Shape = shape;
                        IslandMainForm.NotifySettingsChanged();
                        return Ok(cmd, new { shape = shape.ToString() });
                    }
                    case "taskbar.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.Settings.BottomTaskbarEnabled;
                        lock (state.SyncRoot) state.Settings.BottomTaskbarEnabled = on;
                        IslandMainForm.NotifySettingsChanged();
                        return Ok(cmd, new { bottomTaskbar = on });
                    }
                    case "widgets.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.Settings.LockDesktopWidgets;
                        lock (state.SyncRoot) state.Settings.LockDesktopWidgets = on;
                        IslandMainForm.NotifySettingsChanged();
                        return Ok(cmd, new { lockDesktopWidgets = on });
                    }
                    case "novadeck.toggle":
                    {
                        bool on = TryGetBool("enabled", out bool e) ? e : !state.Settings.PcDeckEnabled;
                        lock (state.SyncRoot) state.Settings.PcDeckEnabled = on;
                        IslandMainForm.NotifySettingsChanged();
                        return Ok(cmd, new { novaDeck = on });
                    }

                    default:
                        return Err(cmd, "unknown-action");
                }
            }
            catch (Exception ex)
            {
                return JsonSerializer.Serialize(new { ok = false, action = cmd, error = ex.Message });
            }
        }

        public static string GetStateJson(GlobalAppState state)
        {
            if (state == null) return "{}";
            lock (state.SyncRoot)
            {
                return JsonSerializer.Serialize(new
                {
                    app = "NovaDock",
                    version = AutoUpdater.CurrentVersion,
                    islandOpen = state.IslandOpen,
                    islandHidden = state.IslandHidden,
                    activeTab = state.ActivePanel.ToString(),
                    theme = state.Settings.Theme.ToString(),
                    shape = state.Settings.Shape.ToString(),
                    media = new
                    {
                        hasSession = state.Media.HasSession,
                        isPlaying = state.Media.IsPlaying,
                        title = state.Media.Title,
                        artist = state.Media.Artist,
                        app = state.Media.SourceAppName
                    },
                    mic = new
                    {
                        active = state.Sensors.MicActive,
                        muted = state.GlobalMicMuted,
                        app = state.Sensors.MicAppName
                    },
                    system = new
                    {
                        volume = state.MasterVolume,
                        outputMuted = state.MasterOutputMuted,
                        brightness = state.MonitorBrightness,
                        wifi = state.WifiEnabled,
                        bluetooth = state.BluetoothEnabled,
                        nightLight = state.NightLightEnabled,
                        focus = state.FocusModeEnabled,
                        powerModeIndex = state.PowerModeIndex
                    },
                    webDrawer = new
                    {
                        visible = state.WebDrawerVisible,
                        url = state.CurrentWebDrawerUrl,
                        adBlockerEnabled = state.Settings.WebAdBlockerEnabled
                    },
                    nova = new
                    {
                        connected = state.NovaConnected,
                        status = state.NovaStatusText
                    },
                    novaDeckEnabled = state.Settings.PcDeckEnabled,
                    bottomTaskbarEnabled = state.Settings.BottomTaskbarEnabled,
                    lockDesktopWidgets = state.Settings.LockDesktopWidgets,
                    remindersCount = state.Reminders.Count,
                    notificationsCount = state.Notifications.Count,
                    agentsCount = state.Agents.Count
                });
            }
        }

        public static string GetCapabilitiesJson()
        {
            return JsonSerializer.Serialize(new
            {
                app = "NovaDock",
                protocol = "nova-dock-control-v1",
                transports = new
                {
                    http = "http://127.0.0.1:47823/nova/command",
                    state = "http://127.0.0.1:47823/nova/state",
                    pipe = @"\\.\pipe\NovaDockControl",
                    cli = "--nova-cmd"
                },
                actions = new[]
                {
                    "nova.status",
                    "island.show", "island.hide", "island.visibility", "island.tab", "island.lock",
                    "media.play", "media.pause", "media.toggle", "media.next", "media.prev", "media.seek",
                    "mic.mute", "mic.unmute", "mic.toggle",
                    "web.open", "web.close", "web.adblock.toggle",
                    "system.volume", "system.brightness", "system.wifi.toggle", "system.bluetooth.toggle",
                    "system.nightlight.toggle", "system.focus.toggle", "system.powermode",
                    "system.snip", "system.record", "system.colorpicker", "system.lock", "system.sleep",
                    "reminder.add", "reminder.snooze", "reminder.done", "notifications.clear",
                    "theme.set", "shape.set", "taskbar.toggle", "widgets.toggle", "novadeck.toggle"
                }
            });
        }

        private static PanelId? ParsePanel(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            string n = name.Trim().ToLowerInvariant();
            return n switch
            {
                "music" or "media" => PanelId.Music,
                "web" or "browser" => PanelId.Web,
                "notifications" or "reminders" => PanelId.Notifications,
                "shelf" or "files" => PanelId.Shelf,
                "clipboard" => PanelId.Clipboard,
                "widgets" => PanelId.Widgets,
                "controls" or "quick" => PanelId.Controls,
                "launcher" or "apps" => PanelId.Launcher,
                "phonedeck" or "novadeck" or "phone" or "deck" => PanelId.PhoneDeck,
                "calls" or "mic" => PanelId.Calls,
                "agents" or "ai" or "antigravity" or "aiusage" => PanelId.AiUsage,
                "memory" => PanelId.Memory,
                _ => Enum.TryParse<PanelId>(name, ignoreCase: true, out var parsed) ? parsed : null
            };
        }

        private static string Ok(string action, object data = null) =>
            JsonSerializer.Serialize(new { ok = true, action, data });

        private static string Err(string action, string error) =>
            JsonSerializer.Serialize(new { ok = false, action, error });
    }
}
