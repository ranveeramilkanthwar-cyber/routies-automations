using System.Text.Json;
using Routines.Core.Engine;
using Routines.Core.Models;
using Routines.Core.Storage;
using Xunit;

namespace Routines.Core.Tests;

internal sealed class FakeBrightnessExecutor : IActionExecutor
{
    public int CurrentLevel { get; set; } = 65;

    public bool CanHandle(string actionName) => actionName == "display.brightness";

    public Task<JsonElement?> ReadCurrentStateAsync(string resourceKey, string actionName, CancellationToken ct = default)
        => Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { level = CurrentLevel }));

    public Task<ActionExecutionResult> ExecuteAsync(ActionStep step, IReadOnlyDictionary<string, object?> variables, CancellationToken ct = default)
    {
        CurrentLevel = step.Params["level"].GetInt32();
        return Task.FromResult(new ActionExecutionResult(true, $"Set brightness to {CurrentLevel}", JsonSerializer.SerializeToElement(new { level = CurrentLevel })));
    }

    public Task<bool> RevertAsync(string resourceKey, string actionName, JsonElement targetValue, CancellationToken ct = default)
    {
        CurrentLevel = targetValue.GetProperty("level").GetInt32();
        return Task.FromResult(true);
    }
}

internal sealed class FixedApprovalGate(ApprovalDecision decision) : IApprovalGate
{
    public int CallCount { get; private set; }
    public Task<ApprovalDecision> RequestApprovalAsync(PendingApproval request, CancellationToken ct = default)
    {
        CallCount++;
        return Task.FromResult(decision);
    }
}

public sealed class ReversibleStateStackTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"routines-test-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private static ActionStep BrightnessStep(int level) => new()
    {
        Action = "display.brightness",
        Reversible = true,
        ResourceKey = "display.brightness",
        Params = new Dictionary<string, JsonElement> { ["level"] = JsonSerializer.SerializeToElement(level) }
    };

    [Fact]
    public async Task PriorityConflictResolvesAndRestoresInOrder()
    {
        using var store = new SqliteStateStore(_dbPath);
        await store.InitializeAsync();
        var exec = new FakeBrightnessExecutor { CurrentLevel = 65 };
        var stack = new ReversibleStateStack(store, new[] { exec });

        // Low priority enters: captures baseline 65, sets 40
        await stack.ApplyReversibleStepAsync("routine:battery", 10, BrightnessStep(40), new Dictionary<string, object?>());
        Assert.Equal(40, exec.CurrentLevel);

        // High priority enters: sets 90
        await stack.ApplyReversibleStepAsync("routine:gaming", 80, BrightnessStep(90), new Dictionary<string, object?>());
        Assert.Equal(90, exec.CurrentLevel);

        // High priority exits: reverts to battery's 40 (NOT baseline 65)
        await stack.ExitOwnerAsync("routine:gaming");
        Assert.Equal(40, exec.CurrentLevel);

        // Low priority exits: restores baseline 65
        await stack.ExitOwnerAsync("routine:battery");
        Assert.Equal(65, exec.CurrentLevel);
    }

    [Fact]
    public async Task ManualOverridePreservesUserChoiceOnExit()
    {
        using var store = new SqliteStateStore(_dbPath);
        await store.InitializeAsync();
        var exec = new FakeBrightnessExecutor { CurrentLevel = 65 };
        var stack = new ReversibleStateStack(store, new[] { exec });

        await stack.ApplyReversibleStepAsync("routine:night", 20, BrightnessStep(25), new Dictionary<string, object?>());
        Assert.Equal(25, exec.CurrentLevel);

        // User manually changes brightness to 52
        exec.CurrentLevel = 52;
        await stack.MarkManualOverrideAsync("display.brightness");

        // Routine exits -> must keep user's 52 instead of overwriting with baseline 65
        await stack.ExitOwnerAsync("routine:night");
        Assert.Equal(52, exec.CurrentLevel);
    }

    [Fact]
    public async Task CrashRecoveryRestoresBaselineOnNextStartup()
    {
        var exec = new FakeBrightnessExecutor { CurrentLevel = 70 };
        using (var store1 = new SqliteStateStore(_dbPath))
        {
            await store1.InitializeAsync();
            var stack1 = new ReversibleStateStack(store1, new[] { exec });
            await stack1.ApplyReversibleStepAsync("mode:gaming", 80, BrightnessStep(100), new Dictionary<string, object?>());
            Assert.Equal(100, exec.CurrentLevel);
        }

        // Simulate restart with fresh store & stack
        using var store2 = new SqliteStateStore(_dbPath);
        await store2.InitializeAsync();
        var stack2 = new ReversibleStateStack(store2, new[] { exec });
        var recovered = await stack2.RecoverStaleSessionsAsync();

        Assert.NotEmpty(recovered);
        Assert.Equal(70, exec.CurrentLevel);
    }

    [Fact]
    public async Task OrchestratorSwitchesModesExclusivelyAndEnforcesTrustTier3()
    {
        using var store = new SqliteStateStore(_dbPath);
        var exec = new FakeBrightnessExecutor { CurrentLevel = 60 };
        var gate = new FixedApprovalGate(ApprovalDecision.ApprovedAlways);
        var orchestrator = new AutomationOrchestrator(store, new[] { exec }, gate);

        var bundle = new RoutineBundle
        {
            Modes =
            [
                new ModeDefinition { Id = "work", Name = "Work", Priority = 50, Actions = [BrightnessStep(75)] },
                new ModeDefinition { Id = "sleep", Name = "Sleep", Priority = 60, Actions = [BrightnessStep(20)] }
            ],
            Routines =
            [
                new RoutineDefinition
                {
                    Id = "remote_dim",
                    Name = "Remote Dim",
                    Enabled = true,
                    Priority = 90,
                    TrustTierValue = 3,
                    TriggerKind = TriggerKind.Event,
                    CooldownSeconds = 0,
                    Trigger = JsonSerializer.Deserialize<TriggerGroup>("""{"logic":"ALL","conditions":[{"sensor":"cloud.event","op":"eq","value":"dim"}]}""", new JsonSerializerOptions(JsonSerializerDefaults.Web))!,
                    Actions = [BrightnessStep(15)]
                }
            ]
        };

        await orchestrator.InitializeAsync(bundle);
        await orchestrator.ActivateModeAsync("work");
        Assert.Equal("work", orchestrator.ActiveModeId);
        Assert.Equal(75, exec.CurrentLevel);

        await orchestrator.ActivateModeAsync("sleep");
        Assert.Equal("sleep", orchestrator.ActiveModeId);
        Assert.Equal(20, exec.CurrentLevel);

        await orchestrator.DeactivateModeAsync();
        Assert.Null(orchestrator.ActiveModeId);
        Assert.Equal(60, exec.CurrentLevel);

        // First Tier-3 event prompts once -> ApprovedAlways
        await orchestrator.UpdateSensorsAsync(new Dictionary<string, object?> { ["cloud.event"] = "dim" });
        Assert.Equal(1, gate.CallCount);
        Assert.Equal(15, exec.CurrentLevel);

        // Second Tier-3 event skips prompt because user clicked ApprovedAlways
        await orchestrator.UpdateSensorsAsync(new Dictionary<string, object?> { ["cloud.event"] = "dim" });
        Assert.Equal(1, gate.CallCount);
    }
}
