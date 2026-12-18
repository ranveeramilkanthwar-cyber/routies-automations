using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Routines.Core.Engine;
using Routines.Core.Models;
using Routines.Core.Security;

namespace Routines.CloudClient;

public sealed class CloudConfig
{
    public bool Enabled { get; set; } = true;
    public string RelayHttpUrl { get; set; } = "http://127.0.0.1:8787";
    public string RelayWsUrl { get; set; } = "ws://127.0.0.1:8787/ws";
    public string DeviceId { get; set; } = $"device-{CryptoVault.HashIdentifier(Environment.MachineName)}";
    public string SharedSecret { get; set; } = Environment.GetEnvironmentVariable("ROUTINES_CLOUD_SECRET") ?? string.Empty;
    public string? AiApiKey { get; set; }
    public string AiModel { get; set; } = "gemini-2.5-flash";
}

/// <summary>
/// Maintains an outbound-only WebSocket tunnel to the 24/7 Cloud Relay so
/// cloud crons and phone routines reach the laptop without opening firewall ports.
/// </summary>
public sealed class CloudRelayClient : IActionExecutor, IDisposable
{
    private readonly AutomationOrchestrator _orchestrator;
    private readonly CloudConfig _config;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private CancellationTokenSource? _cts;
    private ClientWebSocket? _ws;

    public bool IsConnected => _ws?.State == WebSocketState.Open;
    public DateTimeOffset? LastSyncUtc { get; private set; }

    public CloudRelayClient(AutomationOrchestrator orchestrator, CloudConfig config)
    {
        _orchestrator = orchestrator;
        _config = config;
    }

    public void Start()
    {
        Stop();
        if (!_config.Enabled) return;
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => ConnectionLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _ws?.Dispose();
        _ws = null;
    }

    public void Restart() => Start();

    public bool CanHandle(string actionName) => actionName is "cloud.webhook" or "ai.run_workflow";

    public Task<JsonElement?> ReadCurrentStateAsync(string resourceKey, string actionName, CancellationToken ct = default)
        => Task.FromResult<JsonElement?>(null);

    public async Task<ActionExecutionResult> ExecuteAsync(ActionStep step, IReadOnlyDictionary<string, object?> variables, CancellationToken ct = default)
    {
        if (step.Action == "cloud.webhook")
        {
            if (!_config.Enabled)
                return new ActionExecutionResult(false, "Cloud Relay disabled in config");

            var channel = step.Params.TryGetValue("channel", out var ch) ? ch.GetString() ?? "default" : "default";
            var message = step.Params.TryGetValue("message", out var msg) ? msg.GetString() ?? "" : "";

            var resp = await _http.PostAsJsonAsync($"{_config.RelayHttpUrl.TrimEnd('/')}/api/outbound", new
            {
                deviceId = _config.DeviceId,
                channel,
                message,
                timestamp = DateTimeOffset.UtcNow.ToString("O")
            }, ct);
            return new ActionExecutionResult(resp.IsSuccessStatusCode,
                resp.IsSuccessStatusCode ? $"Cloud webhook sent to '{channel}'" : $"Cloud webhook HTTP {(int)resp.StatusCode}");
        }

        if (step.Action == "ai.run_workflow")
        {
            var prompt = step.Params.TryGetValue("prompt", out var p) ? p.GetString() ?? "" : "";
            var apiKey = _config.AiApiKey ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
            if (string.IsNullOrWhiteSpace(apiKey))
                return new ActionExecutionResult(true, $"AI step recorded (no API key configured): {prompt}", OutputVariable: $"[Mock AI summary for: {prompt}]");

            var resultText = await CallGeminiAsync(apiKey, _config.AiModel, prompt, ct);
            return new ActionExecutionResult(true, "AI workflow completed", OutputVariable: resultText);
        }

        return new ActionExecutionResult(false, $"Unsupported cloud action: {step.Action}");
    }

    public Task<bool> RevertAsync(string resourceKey, string actionName, JsonElement targetValue, CancellationToken ct = default)
        => Task.FromResult(true);

    private async Task ConnectionLoopAsync(CancellationToken ct)
    {
        var delayMs = 2000;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var ws = new ClientWebSocket();
                ws.Options.SetRequestHeader("x-device-id", _config.DeviceId);
                ws.Options.SetRequestHeader("x-device-token", ComputeHmac(_config.SharedSecret, _config.DeviceId));
                var uri = new Uri($"{_config.RelayWsUrl}?deviceId={Uri.EscapeDataString(_config.DeviceId)}");
                await ws.ConnectAsync(uri, ct);
                _ws = ws;
                delayMs = 2000;
                LastSyncUtc = DateTimeOffset.UtcNow;

                await SendEnvelopeAsync(ws, "hello", new { machine = Environment.MachineName, activeMode = _orchestrator.ActiveModeId }, ct);
                await ReceiveLoopAsync(ws, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                _ws = null;
                await Task.Delay(delayMs, ct);
                delayMs = Math.Min(delayMs * 2, 30_000);
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            var sb = new StringBuilder();
            WebSocketReceiveResult res;
            do
            {
                res = await ws.ReceiveAsync(buffer, ct);
                if (res.MessageType == WebSocketMessageType.Close) return;
                sb.Append(Encoding.UTF8.GetString(buffer, 0, res.Count));
            } while (!res.EndOfMessage);

            LastSyncUtc = DateTimeOffset.UtcNow;
            await HandleCloudMessageAsync(sb.ToString(), ct);
        }
    }

    public async Task HandleCloudMessageAsync(string json, CancellationToken ct)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type is not ("intent" or "wake_queue_drain")) return;

        if (!root.TryGetProperty("payload", out var payload)) return;

        // Verify signature when present or required
        if (root.TryGetProperty("signature", out var sigEl) && sigEl.ValueKind == JsonValueKind.String)
        {
            var expected = ComputeHmac(_config.SharedSecret, payload.GetRawText());
            if (!CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(expected),
                Encoding.UTF8.GetBytes(sigEl.GetString() ?? "")))
            {
                return;
            }
        }

        var kind = payload.TryGetProperty("kind", out var k) ? k.GetString() : null;
        switch (kind)
        {
            case "activate_mode":
            {
                var modeId = payload.GetProperty("modeId").GetString();
                if (!string.IsNullOrWhiteSpace(modeId))
                    await _orchestrator.ActivateModeAsync(modeId, manual: false, ct);
                break;
            }
            case "deactivate_mode":
                await _orchestrator.DeactivateModeAsync(ct);
                break;
            case "run_routine":
            {
                var routineId = payload.GetProperty("routineId").GetString();
                if (!string.IsNullOrWhiteSpace(routineId))
                    await _orchestrator.RunRoutineNowAsync(routineId, ct);
                break;
            }
            case "sensor_patch":
            {
                var patch = new Dictionary<string, object?>();
                foreach (var prop in payload.GetProperty("sensors").EnumerateObject())
                {
                    patch[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Number => prop.Value.GetDouble(),
                        JsonValueKind.String => prop.Value.GetString(),
                        _ => prop.Value.ToString()
                    };
                }
                await _orchestrator.UpdateSensorsAsync(patch, ct);
                break;
            }
        }
    }

    private async Task SendEnvelopeAsync(ClientWebSocket ws, string type, object payload, CancellationToken ct)
    {
        var envelope = JsonSerializer.Serialize(new
        {
            type,
            id = Guid.NewGuid().ToString("N"),
            timestamp = DateTimeOffset.UtcNow.ToString("O"),
            deviceId = _config.DeviceId,
            payload
        });
        await ws.SendAsync(Encoding.UTF8.GetBytes(envelope), WebSocketMessageType.Text, true, ct);
    }

    public static string ComputeHmac(string secret, string payload)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private async Task<string> CallGeminiAsync(string apiKey, string model, string prompt, CancellationToken ct)
    {
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var resp = await _http.PostAsJsonAsync(url, new
        {
            contents = new[] { new { parts = new[] { new { text = prompt } } } }
        }, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
        return doc?.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
    }

    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _ws?.Dispose();
        _http.Dispose();
    }
}

/// <summary>
/// Compiles plain-English prompts and multi-step autonomous app tasks into
/// inspectable, deterministic RoutineDefinitions (Gemini API when configured + smart offline parser).
/// </summary>
public sealed class NaturalLanguageRoutineCompiler
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(25) };

    public async Task<RoutineDefinition> CompileAsync(string prompt, CloudConfig? config = null, CancellationToken ct = default)
    {
        var apiKey = config?.AiApiKey ?? Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            try
            {
                var model = string.IsNullOrWhiteSpace(config?.AiModel) ? "gemini-2.5-flash" : config!.AiModel;
                var llmRoutine = await CompileWithGeminiAsync(prompt, apiKey!, model, ct);
                if (llmRoutine is not null && llmRoutine.Actions.Count > 0)
                    return llmRoutine;
            }
            catch
            {
                // Fall back to deterministic multi-step offline compiler if LLM fails or times out
            }
        }
        return CompileOffline(prompt);
    }

    private static async Task<RoutineDefinition?> CompileWithGeminiAsync(string prompt, string apiKey, string model, CancellationToken ct)
    {
        var sysPrompt = """
            Convert the user request into a valid JSON RoutineDefinition object with fields:
            id (lowercase slug), name, description, category (system|hardware|focus|files|cloud|ai|custom),
            enabled (boolean), target ("local"|"cloud"|"hybrid"), priority (int), trust_tier (1|2|3),
            trigger_kind ("state"|"event"|"schedule"), on_exit ("auto_reverse"|"keep"),
            trigger: { logic: "ALL"|"ANY", conditions: [{ sensor, op, value }] },
            actions: [{ action, params, reversible }].
            Available sensors: power.ac_connected, power.battery_percent, bluetooth.connected_devices,
            network.wifi_ssid, display.external_count, app.foreground_process, app.foreground_fullscreen,
            audio.mic_in_use, audio.camera_in_use, time.hhmm, cloud.phone_mode.
            Available actions: app.launch ({target, args}), app.focus ({process}), app.wait ({ms}),
            input.hotkey ({keys}), input.type ({text, submit}), ui.click_element ({process, name, value}),
            system.shell ({command}), app.close ({process}), display.brightness ({level}),
            display.refresh_rate ({hz}), audio.master_volume ({level, muted}), audio.default_output ({match}),
            audio.media_pause ({}), power.mode ({mode}), power.lock ({}), system.dark_mode ({enabled}),
            system.dnd ({enabled}), system.toast ({title, body}), files.organize_downloads ({dry_run}),
            lenovo.thermal_mode ({mode}), lenovo.conservation_mode ({enabled}), lenovo.keyboard_light ({level}),
            lenovo.winkey_lock ({locked}), cloud.webhook ({channel, message}).
            Return ONLY raw JSON without markdown fences.
            """;

        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        var resp = await Http.PostAsJsonAsync(url, new
        {
            contents = new[] { new { parts = new[] { new { text = $"{sysPrompt}\n\nUser request: {prompt}" } } } }
        }, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = await resp.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: ct);
        var text = doc?.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "";
        text = Regex.Replace(text.Trim(), @"^```json\s*|\s*```$", "", RegexOptions.Multiline).Trim();
        return JsonSerializer.Deserialize<RoutineDefinition>(text, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    public RoutineDefinition CompileOffline(string prompt)
    {
        var lower = prompt.ToLowerInvariant();
        var conditions = new List<JsonElement>();
        var actions = new List<ActionStep>();

        void AddCond(string sensor, string op, object val) =>
            conditions.Add(JsonSerializer.SerializeToElement(new { sensor, op, value = val }));

        void AddAction(string action, object parameters, bool reversible, string? resourceKey = null) =>
            actions.Add(new ActionStep
            {
                Action = action,
                Reversible = reversible,
                ResourceKey = resourceKey ?? action,
                Params = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(parameters))!
            });

        // 1. Parse Triggers
        var hasExplicitCondition = lower.Contains("when ") || lower.Contains("if ") || lower.Contains("while ") || lower.Contains("every ");
        if (lower.Contains("unplugged") || lower.Contains("on battery"))
            AddCond("power.ac_connected", "eq", false);
        if (lower.Contains("plugged in") || lower.Contains("on ac") || lower.Contains("charging"))
            AddCond("power.ac_connected", "eq", true);

        var batMatch = Regex.Match(lower, @"(?:battery\s*(?:below|under|<|<=)\s*|below\s+)(\d{1,3})\s*%?");
        if (batMatch.Success && int.TryParse(batMatch.Groups[1].Value, out var batPct))
            AddCond("power.battery_percent", "lte", Math.Clamp(batPct, 1, 100));

        var btMatch = Regex.Match(prompt, @"(?:bluetooth|headphone|earbuds|speaker)\s+([A-Za-z0-9 _-]{2,32}?)\s+connect", RegexOptions.IgnoreCase);
        if (btMatch.Success)
            AddCond("bluetooth.connected_devices", "contains", btMatch.Groups[1].Value.Trim());

        var atTime = Regex.Match(lower, @"(?:at|every day at)\s+(\d{1,2}:\d{2})");
        if (atTime.Success)
            AddCond("time.hhmm", "eq", atTime.Groups[1].Value.PadLeft(5, '0'));

        if (lower.Contains("mic") || lower.Contains("call") || lower.Contains("meeting"))
            AddCond("audio.mic_in_use", "eq", true);
        if (lower.Contains("external monitor") || lower.Contains("docked"))
            AddCond("display.external_count", "gte", 1);
        if (lower.Contains("night") || lower.Contains("23:00"))
            AddCond("time.hhmm", "between", new[] { "23:00", "07:00" });
        if (lower.Contains("fullscreen") || lower.Contains("game"))
            AddCond("app.foreground_fullscreen", "eq", true);
        if (lower.Contains("phone away"))
            AddCond("cloud.phone_mode", "eq", "away");

        // 2. Parse Sequential App & UI Task Clauses (split on '->', ' then ', ';')
        var clauses = Regex.Split(prompt, @"\s*(?:->|;|\bthen\b)\s*", RegexOptions.IgnoreCase)
            .Select(c => c.Trim())
            .Where(c => !string.IsNullOrEmpty(c))
            .ToList();

        string? lastLaunchedApp = null;
        foreach (var clause in clauses)
        {
            var cl = clause.ToLowerInvariant();

            // Detect URLs directly
            var urlMatch = Regex.Match(clause, @"https?://[^\s]+", RegexOptions.IgnoreCase);
            if (urlMatch.Success)
            {
                AddAction("app.launch", new { target = urlMatch.Value }, false);
                continue;
            }

            // Detect "open folder <path>" (optionally "in <app> open folder <path>")
            var folderInApp = Regex.Match(clause, @"(?:in\s+(antigravity|vscode|vs code|code|explorer)\s+)?open(?:ing)?\s+folder\s+[""']?([^""'\r\n]+)[""']?", RegexOptions.IgnoreCase);
            if (folderInApp.Success)
            {
                var appArg = folderInApp.Groups[1].Success && !string.IsNullOrWhiteSpace(folderInApp.Groups[1].Value)
                    ? folderInApp.Groups[1].Value.Trim()
                    : lastLaunchedApp;
                var folderPath = folderInApp.Groups[2].Value.Trim();

                if (!string.IsNullOrWhiteSpace(appArg) && appArg.Contains("antigravity", StringComparison.OrdinalIgnoreCase) ||
                    (appArg is not null && appArg.Contains("code", StringComparison.OrdinalIgnoreCase)))
                {
                    // Replace previous bare app.launch with launching the IDE directly onto the workspace folder
                    if (actions.Count > 0 && actions[^1].Action == "app.launch" &&
                        actions[^1].Params.TryGetValue("target", out var prevTarget) &&
                        string.Equals(prevTarget.GetString(), lastLaunchedApp, StringComparison.OrdinalIgnoreCase) &&
                        !actions[^1].Params.ContainsKey("args"))
                    {
                        actions.RemoveAt(actions.Count - 1);
                    }
                    AddAction("app.launch", new { target = appArg!, args = $"\"{folderPath}\"" }, false);
                }
                else
                {
                    AddAction("app.launch", new { target = folderPath }, false);
                }
                continue;
            }

            // Detect "open <app>" or "launch <app>"
            var openMatch = Regex.Match(clause, @"(?:open|launch|start)\s+(antigravity(?:\s+ide)?|vs\s*code|vscode|chrome|edge|spotify|discord|terminal|notepad|explorer|arduino(?:\s+ide)?|[A-Za-z0-9_.:\\/-]+)", RegexOptions.IgnoreCase);
            if (openMatch.Success)
            {
                var appName = openMatch.Groups[1].Value.Trim();
                lastLaunchedApp = appName;
                AddAction("app.launch", new { target = appName }, false);
            }

            // Detect "wait X s/ms"
            var waitMatch = Regex.Match(cl, @"wait\s+(\d+(?:\.\d+)?)\s*(ms|s|sec|seconds)?");
            if (waitMatch.Success && double.TryParse(waitMatch.Groups[1].Value, out var waitVal))
            {
                var isMs = waitMatch.Groups[2].Value == "ms";
                AddAction("app.wait", new { ms = (int)(isMs ? waitVal : waitVal * 1000) }, false);
            }

            // Detect "press <hotkey>"
            var hotkeyMatch = Regex.Match(clause, @"(?:press|hotkey|shortcut)\s+([A-Za-z0-9+/]+(?:\s+[A-Za-z0-9+/]+)?)", RegexOptions.IgnoreCase);
            if (hotkeyMatch.Success)
                AddAction("input.hotkey", new { keys = hotkeyMatch.Groups[1].Value.Trim() }, false);

            // Detect "type <text>" or "search <query>"
            var typeMatch = Regex.Match(clause, @"(?:type|write|search(?:\s+for)?)\s+[""']?(.+?)[""']?(?:\s+(?:and\s+)?(?:enter|submit))?$", RegexOptions.IgnoreCase);
            if (typeMatch.Success)
            {
                if (actions.All(a => a.Action != "app.wait") && lastLaunchedApp is not null)
                    AddAction("app.wait", new { ms = 1200 }, false);
                AddAction("input.type", new { text = typeMatch.Groups[1].Value.Trim(), submit = cl.Contains("enter") || cl.Contains("submit") || cl.Contains("search") }, false);
            }

            // Detect "click <element>"
            var clickMatch = Regex.Match(clause, @"(?:click|press button)\s+[""']?([^""'\r\n]+)[""']?", RegexOptions.IgnoreCase);
            if (clickMatch.Success)
            {
                if (actions.All(a => a.Action != "app.wait") && lastLaunchedApp is not null)
                    AddAction("app.wait", new { ms = 1400 }, false);
                AddAction("ui.click_element", new { process = lastLaunchedApp ?? "", name = clickMatch.Groups[1].Value.Trim() }, false);
            }

            // Detect "run command/powershell <cmd>"
            var shellMatch = Regex.Match(clause, @"(?:run\s+(?:powershell|command|cmd|script)\s+)(.+)$", RegexOptions.IgnoreCase);
            if (shellMatch.Success)
                AddAction("system.shell", new { command = shellMatch.Groups[1].Value.Trim() }, false);
        }

        // 3. Hardware, Display, Audio, System & Cloud actions across whole prompt
        var hzMatch = Regex.Match(lower, @"(\d{2,3})\s*hz");
        if (hzMatch.Success && int.TryParse(hzMatch.Groups[1].Value, out var hz))
            AddAction("display.refresh_rate", new { hz }, true);

        var brightMatch = Regex.Match(lower, @"brightness(?:\s+to)?\s+(\d{1,3})\s*%?");
        if (brightMatch.Success && int.TryParse(brightMatch.Groups[1].Value, out var br))
            AddAction("display.brightness", new { level = Math.Clamp(br, 5, 100) }, true);

        var volMatch = Regex.Match(lower, @"volume(?:\s+to)?\s+(\d{1,3})\s*%?");
        if (volMatch.Success && int.TryParse(volMatch.Groups[1].Value, out var vol))
            AddAction("audio.master_volume", new { level = Math.Clamp(vol, 0, 100), muted = false }, true);

        var audioOutMatch = Regex.Match(prompt, @"(?:switch\s+audio\s+to|audio\s+output\s+to)\s+([A-Za-z0-9 _-]{2,32})", RegexOptions.IgnoreCase);
        if (audioOutMatch.Success)
            AddAction("audio.default_output", new { match = audioOutMatch.Groups[1].Value.Trim() }, true);

        if (lower.Contains("quiet"))
            AddAction("lenovo.thermal_mode", new { mode = "quiet" }, true);
        else if (lower.Contains("performance"))
            AddAction("lenovo.thermal_mode", new { mode = "performance" }, true);

        if (lower.Contains("conservation") || lower.Contains("80%"))
            AddAction("lenovo.conservation_mode", new { enabled = true }, true);

        if (lower.Contains("dark mode"))
            AddAction("system.dark_mode", new { enabled = true }, true);

        if (lower.Contains("do not disturb") || lower.Contains("dnd") || lower.Contains("mute notifications"))
            AddAction("system.dnd", new { enabled = true }, true);

        if (lower.Contains("lock win") || lower.Contains("winkey"))
            AddAction("lenovo.winkey_lock", new { locked = true }, true);

        if (lower.Contains("lock screen") || lower.Contains("lock workstation") || lower.Contains("lock laptop"))
            AddAction("power.lock", new { }, false);

        if (lower.Contains("pause music") || lower.Contains("pause media"))
            AddAction("audio.media_pause", new { }, false);

        if (lower.Contains("sort downloads") || lower.Contains("organize downloads"))
            AddAction("files.organize_downloads", new { dry_run = false }, false);

        if (lower.Contains("notify phone") || lower.Contains("send webhook") || lower.Contains("telegram"))
            AddAction("cloud.webhook", new { channel = "default", message = prompt }, false);

        if (conditions.Count == 0)
            AddCond(hasExplicitCondition ? "power.ac_connected" : "cloud.manual_task", "eq", true);

        if (actions.Count == 0)
            AddAction("system.toast", new { title = "Custom Routine", body = prompt }, false);

        var slug = Regex.Replace(lower, @"[^a-z0-9]+", "_").Trim('_');
        if (slug.Length > 36) slug = slug[..36].TrimEnd('_');

        var isTaskOnly = !hasExplicitCondition;
        var hasHighRisk = actions.Any(a => a.Action is "app.close" or "power.lock" or "system.shell");
        var hasAppAutomation = actions.Any(a => a.Action.StartsWith("app.") || a.Action.StartsWith("input.") || a.Action.StartsWith("ui."));

        return new RoutineDefinition
        {
            Id = $"ai_{slug}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds() % 10000}",
            Name = prompt.Length > 52 ? prompt[..52].Trim() + "..." : prompt,
            Description = $"Compiled from prompt: {prompt}",
            Category = "ai",
            Enabled = !isTaskOnly,
            Target = "local",
            Priority = 35,
            TrustTierValue = hasHighRisk ? 3 : (hasAppAutomation ? 2 : 1),
            TriggerKind = isTaskOnly ? TriggerKind.Event : TriggerKind.State,
            OnExit = isTaskOnly ? ExitBehavior.Keep : ExitBehavior.AutoReverse,
            Trigger = new TriggerGroup { Logic = TriggerLogic.ALL, Conditions = conditions },
            Actions = actions
        };
    }
}
