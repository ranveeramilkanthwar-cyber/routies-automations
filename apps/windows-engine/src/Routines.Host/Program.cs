using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Routines.CloudClient;
using Routines.Core.Engine;
using Routines.Core.Models;
using Routines.Core.Security;
using Routines.Core.Storage;
using Routines.Windows.Executors;
using Routines.Windows.Sensors;
using Routines.Windows.Services;

namespace Routines.Host;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        var appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "RoutinesAutomations");
        Directory.CreateDirectory(appDataDir);

        var bundlePath = ResolveBundlePath(appDataDir);
        var dbPath = Path.Combine(appDataDir, "state.db");
        var cloudConfigPath = Path.Combine(appDataDir, "cloud.json");

        var cloudConfig = LoadCloudConfig(cloudConfigPath);
        var bundle = LoadBundle(bundlePath);

        using var store = new SqliteStateStore(dbPath);
        var lenovoClient = new LenovoBridgeClient();
        var approvalGate = new InteractiveApprovalGate();
        NotifyIcon? trayIcon = null;

        void ShowToast(string title, string body)
        {
            if (trayIcon is null) return;
            trayIcon.ShowBalloonTip(3500, title, body, ToolTipIcon.Info);
        }

        WindowsSensorMonitor? sensorMonitor = null;
        var winExecutor = new WindowsActionExecutor(
            lenovoClient,
            ShowToast,
            onBrightnessWritten: () => sensorMonitor?.NotifyEngineAdjustedBrightness());

        var orchestrator = new AutomationOrchestrator(store, new IActionExecutor[] { winExecutor }, approvalGate);
        var cloudClient = new CloudRelayClient(orchestrator, cloudConfig);
        orchestrator.RegisterExecutor(cloudClient);
        sensorMonitor = new WindowsSensorMonitor(orchestrator, lenovoClient);

        approvalGate.OnApprovalRequested += req =>
        {
            ShowToast($"Approval Required: {req.RoutineName}", $"{req.Summary} — Open Routines UI to approve.");
        };

        orchestrator.InitializeAsync(bundle).GetAwaiter().GetResult();
        sensorMonitor.Start();
        cloudClient.Start();

        var compiler = new NaturalLanguageRoutineCompiler();
        var hostUrl = Environment.GetEnvironmentVariable("ROUTINES_HOST_URL") ?? "http://127.0.0.1:48321";

        var webApp = BuildApiHost(hostUrl, orchestrator, store, lenovoClient, cloudClient, cloudConfig, cloudConfigPath, bundlePath, approvalGate, compiler);
        _ = Task.Run(() => webApp.RunAsync());

        trayIcon = CreateTrayIcon(orchestrator, hostUrl, () =>
        {
            sensorMonitor.Dispose();
            cloudClient.Dispose();
            webApp.StopAsync().GetAwaiter().GetResult();
            Application.Exit();
        });

        if (args.Contains("--headless", StringComparer.OrdinalIgnoreCase))
        {
            Thread.Sleep(Timeout.Infinite);
        }
        else
        {
            Application.Run();
        }
    }

    private static WebApplication BuildApiHost(
        string url,
        AutomationOrchestrator orchestrator,
        SqliteStateStore store,
        LenovoBridgeClient lenovoClient,
        CloudRelayClient cloudClient,
        CloudConfig cloudConfig,
        string cloudConfigPath,
        string bundlePath,
        InteractiveApprovalGate approvalGate,
        NaturalLanguageRoutineCompiler compiler)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls(url);
        builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod()));

        var app = builder.Build();
        app.UseCors();

        var uiDistPath = ResolveUiDistPath();
        if (uiDistPath is not null)
        {
            var fp = new PhysicalFileProvider(uiDistPath);
            app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fp });
            app.UseStaticFiles(new StaticFileOptions { FileProvider = fp });
        }

        app.MapGet("/api/health", () => Results.Ok(new { ok = true, machine = Environment.MachineName, time = DateTimeOffset.UtcNow }));

        app.MapGet("/api/state", async (CancellationToken ct) =>
        {
            var layers = await store.GetAllLayersAsync(ct);
            var audit = await store.GetRecentAuditAsync(40, ct);
            return Results.Ok(new
            {
                activeModeId = orchestrator.ActiveModeId,
                activeRoutineIds = orchestrator.ActiveRoutineIds,
                sensors = orchestrator.SensorSnapshot,
                activeLayers = layers,
                pendingApprovals = approvalGate.GetPending(),
                audit,
                cloud = new
                {
                    enabled = cloudConfig.Enabled,
                    connected = cloudClient.IsConnected,
                    lastSyncUtc = cloudClient.LastSyncUtc,
                    relayHttpUrl = cloudConfig.RelayHttpUrl,
                    relayWsUrl = cloudConfig.RelayWsUrl,
                    deviceId = cloudConfig.DeviceId
                }
            });
        });

        app.MapGet("/api/bundle", () => Results.Ok(orchestrator.Bundle));

        app.MapPut("/api/bundle", async (HttpContext ctx, CancellationToken ct) =>
        {
            var updated = await ctx.Request.ReadFromJsonAsync<RoutineBundle>(cancellationToken: ct);
            if (updated is null) return Results.BadRequest(new { error = "Invalid RoutineBundle payload" });
            orchestrator.UpdateBundle(updated);
            await File.WriteAllTextAsync(bundlePath, JsonSerializer.Serialize(updated, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), ct);
            return Results.Ok(new { ok = true });
        });

        app.MapPost("/api/modes/{id}/activate", async (string id, CancellationToken ct) =>
        {
            await orchestrator.ActivateModeAsync(id, manual: true, ct);
            return Results.Ok(new { activeModeId = orchestrator.ActiveModeId });
        });

        app.MapPost("/api/modes/deactivate", async (CancellationToken ct) =>
        {
            await orchestrator.DeactivateModeAsync(ct);
            return Results.Ok(new { activeModeId = orchestrator.ActiveModeId });
        });

        app.MapPost("/api/routines/{id}/run", async (string id, CancellationToken ct) =>
        {
            var ok = await orchestrator.RunRoutineNowAsync(id, ct);
            return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Routine not found" });
        });

        app.MapPost("/api/approvals/{approvalId}", (string approvalId, ApprovalActionBody body) =>
        {
            var decision = body.Decision?.ToLowerInvariant() switch
            {
                "always" => ApprovalDecision.ApprovedAlways,
                "once" => ApprovalDecision.ApprovedOnce,
                _ => ApprovalDecision.Denied
            };
            return approvalGate.Resolve(approvalId, decision)
                ? Results.Ok(new { ok = true })
                : Results.NotFound(new { error = "Approval not found or already resolved" });
        });

        app.MapPost("/api/ai/compile", async (CompilePromptRequest req, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Prompt))
                return Results.BadRequest(new { error = "Prompt is required" });
            var compiled = await compiler.CompileAsync(req.Prompt, cloudConfig, ct);
            return Results.Ok(compiled);
        });

        app.MapPost("/api/ai/run", async (CompilePromptRequest req, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Prompt))
                return Results.BadRequest(new { error = "Prompt is required" });
            var compiled = await compiler.CompileAsync(req.Prompt, cloudConfig, ct);
            var existing = orchestrator.Bundle;
            existing.Routines.RemoveAll(r => r.Id == compiled.Id);
            existing.Routines.Insert(0, compiled);
            orchestrator.UpdateBundle(existing);
            await File.WriteAllTextAsync(bundlePath, JsonSerializer.Serialize(existing, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), ct);
            await orchestrator.RunRoutineNowAsync(compiled.Id, ct);
            return Results.Ok(new { ok = true, routine = compiled });
        });

        app.MapGet("/api/lenovo/status", async (CancellationToken ct) =>
        {
            var res = await lenovoClient.SendAsync("get_state", null, ct);
            return Results.Ok(res);
        });

        app.MapPut("/api/cloud/config", async (CloudConfigUpdate req, CancellationToken ct) =>
        {
            cloudConfig.Enabled = req.Enabled;
            cloudConfig.RelayHttpUrl = req.RelayHttpUrl;
            cloudConfig.RelayWsUrl = req.RelayWsUrl;
            if (!string.IsNullOrWhiteSpace(req.SharedSecret))
                cloudConfig.SharedSecret = req.SharedSecret;
            if (req.AiApiKey is not null)
                cloudConfig.AiApiKey = string.IsNullOrWhiteSpace(req.AiApiKey) ? null : req.AiApiKey.Trim();
            await SaveProtectedCloudConfigAsync(cloudConfigPath, cloudConfig, ct);
            cloudClient.Restart();
            return Results.Ok(new { ok = true, restartRequired = false });
        });

        return app;
    }

    private static NotifyIcon CreateTrayIcon(AutomationOrchestrator orchestrator, string hostUrl, Action onExit)
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open Routines Control Center", null, (_, _) =>
        {
            var uiUrl = Environment.GetEnvironmentVariable("ROUTINES_UI_URL") ?? hostUrl;
            Process.Start(new ProcessStartInfo(uiUrl) { UseShellExecute = true });
        });
        menu.Items.Add(new ToolStripSeparator());
        foreach (var mode in orchestrator.Bundle.Modes)
        {
            var m = mode;
            menu.Items.Add($"Activate {m.Name}", null, (_, _) => _ = orchestrator.ActivateModeAsync(m.Id, manual: true));
        }
        menu.Items.Add("Turn Off Active Mode", null, (_, _) => _ = orchestrator.DeactivateModeAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit Routines Engine", null, (_, _) => onExit());

        return new NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = $"Routines Engine ({hostUrl})",
            Visible = true,
            ContextMenuStrip = menu
        };
    }

    private static string ResolveBundlePath(string appDataDir)
    {
        var userBundle = Path.Combine(appDataDir, "routines.json");
        if (File.Exists(userBundle)) return userBundle;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "templates", "starter-routines.json"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "templates", "starter-routines.json")),
            Path.Combine(Directory.GetCurrentDirectory(), "templates", "starter-routines.json")
        };
        var starter = candidates.FirstOrDefault(File.Exists);
        if (starter is not null)
        {
            File.Copy(starter, userBundle, overwrite: false);
        }
        return userBundle;
    }

    private static RoutineBundle LoadBundle(string path)
    {
        if (!File.Exists(path)) return new RoutineBundle();
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<RoutineBundle>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new RoutineBundle();
    }

    private static CloudConfig LoadCloudConfig(string path)
    {
        if (!File.Exists(path))
        {
            var cfg = new CloudConfig
            {
                SharedSecret = Environment.GetEnvironmentVariable("ROUTINES_CLOUD_SECRET") ?? CryptoVault.GenerateSecureRandomSecret()
            };
            SaveProtectedCloudConfigAsync(path, cfg, CancellationToken.None).GetAwaiter().GetResult();
            return cfg;
        }
        var loaded = JsonSerializer.Deserialize<CloudConfig>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new CloudConfig();
        if (string.IsNullOrWhiteSpace(loaded.SharedSecret))
            loaded.SharedSecret = CryptoVault.GenerateSecureRandomSecret();
        else
            loaded.SharedSecret = CryptoVault.UnprotectLocalSecret(loaded.SharedSecret);
        if (!string.IsNullOrWhiteSpace(loaded.AiApiKey))
            loaded.AiApiKey = CryptoVault.UnprotectLocalSecret(loaded.AiApiKey);
        return loaded;
    }

    private static async Task SaveProtectedCloudConfigAsync(string path, CloudConfig cfg, CancellationToken ct)
    {
        var diskCopy = new CloudConfig
        {
            Enabled = cfg.Enabled,
            RelayHttpUrl = cfg.RelayHttpUrl,
            RelayWsUrl = cfg.RelayWsUrl,
            DeviceId = cfg.DeviceId,
            SharedSecret = CryptoVault.ProtectLocalSecret(cfg.SharedSecret),
            AiApiKey = string.IsNullOrWhiteSpace(cfg.AiApiKey) ? null : CryptoVault.ProtectLocalSecret(cfg.AiApiKey),
            AiModel = cfg.AiModel
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(diskCopy, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }), ct);
    }

    private static string? ResolveUiDistPath()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "ui"),
            Path.Combine(Directory.GetCurrentDirectory(), "apps", "desktop-ui", "dist"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "desktop-ui", "dist")),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "..", "apps", "desktop-ui", "dist"))
        };
        return candidates.FirstOrDefault(p => Directory.Exists(p) && File.Exists(Path.Combine(p, "index.html")));
    }

    private sealed record ApprovalActionBody(string? Decision);
    private sealed record CompilePromptRequest(string Prompt);
    private sealed record CloudConfigUpdate(bool Enabled, string RelayHttpUrl, string RelayWsUrl, string? SharedSecret, string? AiApiKey);
}

internal sealed class InteractiveApprovalGate : IApprovalGate
{
    private readonly ConcurrentDictionary<string, (PendingApproval Info, TaskCompletionSource<ApprovalDecision> Tcs)> _pending = new();

    public event Action<PendingApproval>? OnApprovalRequested;

    public IReadOnlyList<PendingApproval> GetPending() => _pending.Values.Select(v => v.Info).ToList();

    public async Task<ApprovalDecision> RequestApprovalAsync(PendingApproval request, CancellationToken ct = default)
    {
        var tcs = new TaskCompletionSource<ApprovalDecision>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[request.ApprovalId] = (request, tcs);
        OnApprovalRequested?.Invoke(request);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromMinutes(2));
        await using var reg = timeoutCts.Token.Register(() => tcs.TrySetResult(ApprovalDecision.Denied));

        try
        {
            return await tcs.Task;
        }
        finally
        {
            _pending.TryRemove(request.ApprovalId, out _);
        }
    }

    public bool Resolve(string approvalId, ApprovalDecision decision)
    {
        if (!_pending.TryGetValue(approvalId, out var entry)) return false;
        return entry.Tcs.TrySetResult(decision);
    }
}
