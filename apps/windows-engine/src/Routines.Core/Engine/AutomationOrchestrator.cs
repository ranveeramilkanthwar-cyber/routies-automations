using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Routines.Core.Models;

namespace Routines.Core.Engine;

/// <summary>
/// Evaluates Modes & Routines against live sensors, enforces Trust Tiers,
/// coordinates mutually exclusive Modes, and drives ReversibleStateStack.
/// </summary>
public sealed class AutomationOrchestrator
{
    private readonly IStateStore _store;
    private readonly ReversibleStateStack _stack;
    private readonly List<IActionExecutor> _executors;
    private readonly IApprovalGate _approvalGate;
    private readonly ConditionEvaluator _evaluator = new();
    private readonly SemaphoreSlim _evalLock = new(1, 1);

    private readonly Dictionary<string, object?> _currentSensors = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, object?>? _previousSensors;

    private readonly HashSet<string> _activeRoutines = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastTriggeredAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _conditionFirstTrueAt = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, bool> _inFlightRoutines = new(StringComparer.OrdinalIgnoreCase);

    private RoutineBundle _bundle = new();
    private string? _activeModeId;
    private string? _autoActivatedModeId;

    public AutomationOrchestrator(
        IStateStore store,
        IEnumerable<IActionExecutor> executors,
        IApprovalGate approvalGate)
    {
        _store = store;
        _executors = executors.ToList();
        _stack = new ReversibleStateStack(store, _executors);
        _approvalGate = approvalGate;
    }

    public void RegisterExecutor(IActionExecutor executor)
    {
        _executors.Add(executor);
        _stack.RegisterExecutor(executor);
    }

    public string? ActiveModeId => _activeModeId;
    public IReadOnlyCollection<string> ActiveRoutineIds => _activeRoutines.ToList();
    public IReadOnlyDictionary<string, object?> SensorSnapshot => new Dictionary<string, object?>(_currentSensors);
    public RoutineBundle Bundle => _bundle;
    public ReversibleStateStack StateStack => _stack;

    public async Task InitializeAsync(RoutineBundle bundle, CancellationToken ct = default)
    {
        await _store.InitializeAsync(ct);
        await _stack.RecoverStaleSessionsAsync(ct);
        _bundle = bundle;
    }

    public void UpdateBundle(RoutineBundle bundle) => _bundle = bundle;

    public async Task UpdateSensorsAsync(IReadOnlyDictionary<string, object?> patch, CancellationToken ct = default)
    {
        await _evalLock.WaitAsync(ct);
        try
        {
            _previousSensors = new Dictionary<string, object?>(_currentSensors, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in patch)
                _currentSensors[kv.Key] = kv.Value;

            await EvaluateAllInternalAsync(ct);
        }
        finally
        {
            _evalLock.Release();
        }
    }

    public async Task ActivateModeAsync(string modeId, bool manual = true, CancellationToken ct = default)
    {
        await _evalLock.WaitAsync(ct);
        try
        {
            await ActivateModeInternalAsync(modeId, manual, ct);
        }
        finally
        {
            _evalLock.Release();
        }
    }

    public async Task DeactivateModeAsync(CancellationToken ct = default)
    {
        await _evalLock.WaitAsync(ct);
        try
        {
            await DeactivateCurrentModeInternalAsync(ct);
        }
        finally
        {
            _evalLock.Release();
        }
    }

    public async Task<bool> RunRoutineNowAsync(string routineId, CancellationToken ct = default)
    {
        await _evalLock.WaitAsync(ct);
        try
        {
            var routine = _bundle.Routines.FirstOrDefault(r => r.Id == routineId);
            if (routine is null) return false;
            await ExecuteRoutineAsync(routine, isManualRun: true, ct);
            return true;
        }
        finally
        {
            _evalLock.Release();
        }
    }

    private async Task EvaluateAllInternalAsync(CancellationToken ct)
    {
        // 1. Evaluate Auto-Triggered Modes (highest priority match wins; manual mode takes precedence unless deactivated).
        var matchedMode = _bundle.Modes
            .Where(m => m.AutoTrigger is not null && _evaluator.EvaluateGroup(m.AutoTrigger, _currentSensors, _previousSensors))
            .OrderByDescending(m => m.Priority)
            .FirstOrDefault();

        if (matchedMode is not null && _activeModeId != matchedMode.Id && (_activeModeId is null || _autoActivatedModeId == _activeModeId))
        {
            await ActivateModeInternalAsync(matchedMode.Id, manual: false, ct);
        }
        else if (matchedMode is null && _autoActivatedModeId is not null && _activeModeId == _autoActivatedModeId)
        {
            await DeactivateCurrentModeInternalAsync(ct);
        }

        // 2. Evaluate Routines
        var now = DateTimeOffset.UtcNow;
        foreach (var routine in _bundle.Routines)
        {
            if (!routine.Enabled)
            {
                if (_activeRoutines.Remove(routine.Id) && routine.OnExit == ExitBehavior.AutoReverse)
                    await ExitRoutineAsync(routine, ct);
                continue;
            }

            if (_inFlightRoutines.ContainsKey(routine.Id))
                continue; // Anti-recursion guard

            var matched = _evaluator.EvaluateGroup(routine.Trigger, _currentSensors, _previousSensors);

            if (routine.TriggerKind == TriggerKind.Event)
            {
                if (matched && IsCooldownSatisfied(routine, now))
                {
                    await ExecuteRoutineAsync(routine, isManualRun: false, ct);
                }
                continue;
            }

            // State-based routine
            if (matched)
            {
                if (_activeRoutines.Contains(routine.Id))
                    continue;

                if (routine.DebounceMs > 0)
                {
                    var firstSeen = _conditionFirstTrueAt.GetOrAdd(routine.Id, now);
                    if ((now - firstSeen).TotalMilliseconds < routine.DebounceMs)
                        continue;
                }

                if (!IsCooldownSatisfied(routine, now))
                    continue;

                await ExecuteRoutineAsync(routine, isManualRun: false, ct);
            }
            else
            {
                _conditionFirstTrueAt.TryRemove(routine.Id, out _);
                if (_activeRoutines.Remove(routine.Id))
                {
                    if (routine.OnExit == ExitBehavior.AutoReverse)
                        await ExitRoutineAsync(routine, ct);
                    else
                        await _store.AppendAuditAsync(routine.Id, routine.Name, "exit", "Routine condition ended (kept state)", true, ct);
                }
            }
        }
    }

    private async Task ActivateModeInternalAsync(string modeId, bool manual, CancellationToken ct)
    {
        var mode = _bundle.Modes.FirstOrDefault(m => m.Id == modeId);
        if (mode is null) return;

        if (_activeModeId == modeId) return;

        if (_activeModeId is not null)
            await DeactivateCurrentModeInternalAsync(ct);

        _activeModeId = mode.Id;
        _autoActivatedModeId = manual ? null : mode.Id;

        var ownerKey = $"mode:{mode.Id}";
        var vars = new Dictionary<string, object?>(_currentSensors, StringComparer.OrdinalIgnoreCase);

        foreach (var step in mode.Actions)
        {
            if (step.DelayMs > 0) await Task.Delay(step.DelayMs, ct);
            var resolved = ResolveStepParams(step, vars);
            if (step.Reversible)
            {
                await _stack.ApplyReversibleStepAsync(ownerKey, mode.Priority, resolved, vars, ct);
            }
            else
            {
                var exec = _executors.FirstOrDefault(e => e.CanHandle(resolved.Action));
                if (exec is not null)
                    await exec.ExecuteAsync(resolved, vars, ct);
            }
        }

        await _store.AppendAuditAsync(ownerKey, mode.Name, "mode_enter",
            $"Activated mode '{mode.Name}' ({(manual ? "manual" : "auto")})", true, ct);
    }

    private async Task DeactivateCurrentModeInternalAsync(CancellationToken ct)
    {
        if (_activeModeId is null) return;
        var mode = _bundle.Modes.FirstOrDefault(m => m.Id == _activeModeId);
        var ownerKey = $"mode:{_activeModeId}";
        _activeModeId = null;
        _autoActivatedModeId = null;

        if (mode is null || mode.OnExit == ExitBehavior.AutoReverse)
        {
            var logs = await _stack.ExitOwnerAsync(ownerKey, ct);
            await _store.AppendAuditAsync(ownerKey, mode?.Name ?? ownerKey, "mode_exit",
                logs.Count > 0 ? string.Join("; ", logs) : "Exited mode", true, ct);
        }
    }

    private async Task ExecuteRoutineAsync(RoutineDefinition routine, bool isManualRun, CancellationToken ct)
    {
        _inFlightRoutines[routine.Id] = true;
        try
        {
            var vars = new Dictionary<string, object?>(_currentSensors, StringComparer.OrdinalIgnoreCase);
            _lastTriggeredAt[routine.Id] = DateTimeOffset.UtcNow;

            if (!string.IsNullOrWhiteSpace(routine.ModeId))
            {
                await ActivateModeInternalAsync(routine.ModeId, manual: false, ct);
            }

            if (routine.TriggerKind != TriggerKind.Event)
                _activeRoutines.Add(routine.Id);

            foreach (var step in routine.Actions)
            {
                if (!EvaluateInlineIf(step.ConditionExpression, vars))
                    continue;

                var effectiveTier = (TrustTier)Math.Max((int)routine.EffectiveTrustTier, step.TrustTierOverride ?? 1);
                if (effectiveTier == TrustTier.ApprovalRequired && !await _store.IsAlwaysAllowedAsync(routine.Id, ct))
                {
                    var decision = await _approvalGate.RequestApprovalAsync(new PendingApproval(
                        Guid.NewGuid().ToString("N"),
                        routine.Id,
                        routine.Name,
                        step.Action,
                        $"Routine '{routine.Name}' wants to run '{step.Action}' on your behalf",
                        DateTimeOffset.UtcNow,
                        DateTimeOffset.UtcNow.AddMinutes(5)), ct);

                    if (decision == ApprovalDecision.Denied)
                    {
                        await _store.AppendAuditAsync(routine.Id, routine.Name, "denied",
                            $"User declined Tier-3 step '{step.Action}'", false, ct);
                        continue;
                    }
                    if (decision == ApprovalDecision.ApprovedAlways)
                    {
                        await _store.SetAlwaysAllowedAsync(routine.Id, true, ct);
                    }
                }

                if (step.DelayMs > 0)
                    await Task.Delay(step.DelayMs, ct);

                var resolved = ResolveStepParams(step, vars);
                ActionExecutionResult result;
                if (resolved.Reversible && routine.TriggerKind != TriggerKind.Event)
                {
                    result = await _stack.ApplyReversibleStepAsync($"routine:{routine.Id}", routine.Priority, resolved, vars, ct);
                }
                else
                {
                    var exec = _executors.FirstOrDefault(e => e.CanHandle(resolved.Action));
                    result = exec is not null
                        ? await exec.ExecuteAsync(resolved, vars, ct)
                        : new ActionExecutionResult(false, $"No executor for {resolved.Action}");
                }

                if (result.OutputVariable is not null && !string.IsNullOrWhiteSpace(resolved.SaveAs))
                    vars[resolved.SaveAs!] = result.OutputVariable;

                await _store.AppendAuditAsync(routine.Id, routine.Name,
                    isManualRun ? "manual_step" : "step",
                    $"{resolved.Action}: {result.Summary}", result.Success, ct);
            }
        }
        finally
        {
            _inFlightRoutines.TryRemove(routine.Id, out _);
        }
    }

    private async Task ExitRoutineAsync(RoutineDefinition routine, CancellationToken ct)
    {
        var logs = await _stack.ExitOwnerAsync($"routine:{routine.Id}", ct);
        await _store.AppendAuditAsync(routine.Id, routine.Name, "exit",
            logs.Count > 0 ? string.Join("; ", logs) : $"Exited '{routine.Name}'", true, ct);
    }

    private bool IsCooldownSatisfied(RoutineDefinition routine, DateTimeOffset now)
    {
        if (routine.CooldownSeconds <= 0) return true;
        if (!_lastTriggeredAt.TryGetValue(routine.Id, out var prev)) return true;
        return (now - prev).TotalSeconds >= routine.CooldownSeconds;
    }

    private static bool EvaluateInlineIf(string? expr, IReadOnlyDictionary<string, object?> vars)
    {
        if (string.IsNullOrWhiteSpace(expr)) return true;
        var parts = expr.Split("!=", 2, StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && parts[1].Equals("null", StringComparison.OrdinalIgnoreCase))
            return vars.TryGetValue(parts[0], out var val) && val is not null;
        return vars.TryGetValue(expr.Trim(), out var b) && b is true;
    }

    private static ActionStep ResolveStepParams(ActionStep step, IReadOnlyDictionary<string, object?> vars)
    {
        var resolvedParams = new Dictionary<string, JsonElement>();
        foreach (var kv in step.Params)
        {
            if (kv.Value.ValueKind == JsonValueKind.String)
            {
                var raw = kv.Value.GetString() ?? string.Empty;
                var replaced = Regex.Replace(raw, @"\{\{([a-zA-Z0-9_.]+)\}\}", m =>
                {
                    var key = m.Groups[1].Value;
                    return vars.TryGetValue(key, out var val) && val is not null ? val.ToString() ?? "" : "";
                });
                resolvedParams[kv.Key] = JsonSerializer.SerializeToElement(replaced);
            }
            else
            {
                resolvedParams[kv.Key] = kv.Value;
            }
        }

        return new ActionStep
        {
            Id = step.Id,
            Action = step.Action,
            Params = resolvedParams,
            Reversible = step.Reversible,
            ResourceKey = step.ResourceKey,
            TrustTierOverride = step.TrustTierOverride,
            DelayMs = step.DelayMs,
            SaveAs = step.SaveAs,
            ConditionExpression = step.ConditionExpression
        };
    }
}
