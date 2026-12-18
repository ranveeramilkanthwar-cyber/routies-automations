using System.Text.Json;
using Routines.CloudClient;
using Routines.Core.Engine;
using Routines.Core.Models;
using Routines.Core.Security;
using Routines.Core.Storage;
using Xunit;

namespace Routines.Core.Tests;

public sealed class CloudAndCompilerTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"routines-cloud-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    [Fact]
    public void OfflineCompilerParsesBatteryAndLenovoPreferences()
    {
        var compiler = new NaturalLanguageRoutineCompiler();
        var routine = compiler.CompileOffline(
            "When unplugged below 25% battery, set 60Hz, brightness to 35%, quiet thermal mode, and dark mode");

        Assert.True(routine.Enabled);
        Assert.Equal("ai", routine.Category);
        Assert.Contains(routine.Actions, a => a.Action == "display.refresh_rate" && a.Params["hz"].GetInt32() == 60);
        Assert.Contains(routine.Actions, a => a.Action == "display.brightness" && a.Params["level"].GetInt32() == 35);
        Assert.Contains(routine.Actions, a => a.Action == "lenovo.thermal_mode" && a.Params["mode"].GetString() == "quiet");
        Assert.Contains(routine.Actions, a => a.Action == "system.dark_mode");
    }

    [Fact]
    public void OfflineCompilerParsesMultiStepAppAndFolderTask()
    {
        var compiler = new NaturalLanguageRoutineCompiler();
        var task = compiler.CompileOffline(@"open antigravity ide -> in antigravity open folder m:\routies automations");

        Assert.Equal(TriggerKind.Event, task.TriggerKind);
        Assert.Single(task.Actions);
        Assert.Equal("app.launch", task.Actions[0].Action);
        Assert.Contains("antigravity", task.Actions[0].Params["target"].GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"m:\routies automations", task.Actions[0].Params["args"].GetString());

        var uiTask = compiler.CompileOffline("open notepad -> type hello world");
        Assert.Contains(uiTask.Actions, a => a.Action == "app.launch" && a.Params["target"].GetString() == "notepad");
        Assert.Contains(uiTask.Actions, a => a.Action == "input.type" && a.Params["text"].GetString() == "hello world");
    }

    [Fact]
    public async Task CloudRelayVerifiesHmacSignatureBeforeActivatingMode()
    {
        using var store = new SqliteStateStore(_dbPath);
        var exec = new FakeBrightnessExecutor { CurrentLevel = 80 };
        var orchestrator = new AutomationOrchestrator(store, new[] { exec }, new FixedApprovalGate(ApprovalDecision.ApprovedOnce));
        await orchestrator.InitializeAsync(new RoutineBundle
        {
            Modes =
            [
                new ModeDefinition
                {
                    Id = "work",
                    Name = "Work",
                    Actions = [new ActionStep { Action = "display.brightness", Reversible = true, Params = new() { ["level"] = JsonSerializer.SerializeToElement(55) } }]
                }
            ]
        });

        var config = new CloudConfig { SharedSecret = CryptoVault.GenerateSecureRandomSecret() };
        using var client = new CloudRelayClient(orchestrator, config);

        const string payloadJson = """{"kind":"activate_mode","modeId":"work"}""";

        // Forged signature must be ignored
        var forgedMsg = $$"""{"type":"intent","payload":{{payloadJson}},"signature":"deadbeef"}""";
        await client.HandleCloudMessageAsync(forgedMsg, CancellationToken.None);
        Assert.Null(orchestrator.ActiveModeId);
        Assert.Equal(80, exec.CurrentLevel);

        // Valid HMAC signature must activate the mode
        var validSig = CloudRelayClient.ComputeHmac(config.SharedSecret, payloadJson);
        var validMsg = $$"""{"type":"intent","payload":{{payloadJson}},"signature":"{{validSig}}"}""";
        await client.HandleCloudMessageAsync(validMsg, CancellationToken.None);
        Assert.Equal("work", orchestrator.ActiveModeId);
        Assert.Equal(55, exec.CurrentLevel);
    }

    [Fact]
    public void CryptoVaultEncryptsDecryptsAndHashesSafely()
    {
        var ciphertext = CryptoVault.EncryptWithPassphrase("sensitive-api-token", "master-passphrase");
        Assert.StartsWith("enc:v1:", ciphertext);
        Assert.DoesNotContain("sensitive-api-token", ciphertext);
        Assert.Equal("sensitive-api-token", CryptoVault.DecryptWithPassphrase(ciphertext, "master-passphrase"));

        var hash = CryptoVault.HashPasswordSalted("my-secret");
        Assert.True(CryptoVault.VerifySaltedHash("my-secret", hash));
        Assert.False(CryptoVault.VerifySaltedHash("wrong-secret", hash));

        var protectedSecret = CryptoVault.ProtectLocalSecret("vault-value-123");
        Assert.NotEqual("vault-value-123", protectedSecret);
        Assert.Equal("vault-value-123", CryptoVault.UnprotectLocalSecret(protectedSecret));
    }
}
