using System.Text.Json;
using Routines.Core.Models;

namespace Routines.Core.Engine;

/// <summary>
/// Manages layered ownership of reversible settings so overlapping routines
/// resolve cleanly by priority and restore exact pre-routine baselines on exit.
/// </summary>
public sealed class ReversibleStateStack
{
    private readonly IStateStore _store;
    private readonly List<IActionExecutor> _executors;
    private readonly SemaphoreSlim _stackLock = new(1, 1);

    public ReversibleStateStack(IStateStore store, IEnumerable<IActionExecutor> executors)
    {
        _store = store;
        _executors = executors.ToList();
    }

    public void RegisterExecutor(IActionExecutor executor) => _executors.Add(executor);

    public async Task<IReadOnlyList<string>> RecoverStaleSessionsAsync(CancellationToken ct = default)
    {
        await _stackLock.WaitAsync(ct);
        try
        {
            var recovered = new List<string>();
            var allLayers = await _store.GetAllLayersAsync(ct);
            var staleOwners = allLayers.Select(l => l.OwnerId).Distinct().ToList();
            foreach (var ownerId in staleOwners)
            {
                var msgs = await ExitOwnerInternalAsync(ownerId, ct);
                recovered.AddRange(msgs);
            }
            if (recovered.Count > 0)
            {
                await _store.AppendAuditAsync("system", "Crash Recovery", "recovery",
                    $"Rolled back {staleOwners.Count} stale session(s) on startup", true, ct);
            }
            return recovered;
        }
        finally
        {
            _stackLock.Release();
        }
    }

    public async Task<ActionExecutionResult> ApplyReversibleStepAsync(
        string ownerId,
        int priority,
        ActionStep step,
        IReadOnlyDictionary<string, object?> variables,
        CancellationToken ct = default)
    {
        var executor = FindExecutor(step.Action);
        if (executor is null)
            return new ActionExecutionResult(false, $"No executor registered for '{step.Action}'");

        await _stackLock.WaitAsync(ct);
        try
        {
            var resourceKey = step.EffectiveResourceKey;
            var existingLayers = await _store.GetLayersForResourceAsync(resourceKey, ct);
            var baseline = await _store.GetBaselineAsync(resourceKey, ct);

            // Capture baseline ONLY before the first active owner modifies this resource.
            if (existingLayers.Count == 0 && baseline is null)
            {
                var current = await executor.ReadCurrentStateAsync(resourceKey, step.Action, ct);
                if (current is { } captured)
                {
                    await _store.SaveBaselineIfMissingAsync(
                        new ResourceBaseline(resourceKey, step.Action, captured.Clone(), DateTimeOffset.UtcNow), ct);
                }
            }

            var desired = JsonSerializer.SerializeToElement(step.Params);
            var newLayer = new StateLayer(
                ownerId,
                resourceKey,
                step.Action,
                priority,
                DateTimeOffset.UtcNow,
                desired,
                UserOverridden: false);

            await _store.UpsertLayerAsync(newLayer, ct);

            var updatedLayers = (await _store.GetLayersForResourceAsync(resourceKey, ct)).ToList();
            var winner = SelectTopOwner(updatedLayers);

            if (winner is not null && winner.OwnerId == ownerId && !winner.UserOverridden)
            {
                var res = await executor.ExecuteAsync(step, variables, ct);
                if (!res.Success)
                {
                    await _store.DeleteLayerAsync(ownerId, resourceKey, ct);
                }
                return res;
            }

            return new ActionExecutionResult(true, $"Queued layer for {resourceKey} under higher-priority owner '{winner?.OwnerId}'");
        }
        finally
        {
            _stackLock.Release();
        }
    }

    public async Task<IReadOnlyList<string>> ExitOwnerAsync(string ownerId, CancellationToken ct = default)
    {
        await _stackLock.WaitAsync(ct);
        try
        {
            return await ExitOwnerInternalAsync(ownerId, ct);
        }
        finally
        {
            _stackLock.Release();
        }
    }

    public async Task MarkManualOverrideAsync(string resourceKey, CancellationToken ct = default)
    {
        await _stackLock.WaitAsync(ct);
        try
        {
            var layers = await _store.GetLayersForResourceAsync(resourceKey, ct);
            if (layers.Count == 0) return;

            await _store.MarkResourceUserOverriddenAsync(resourceKey, ct);
            await _store.AppendAuditAsync("user", "Manual Override", "override",
                $"Detected manual user change on '{resourceKey}'; pausing routine control until exit", true, ct);
        }
        finally
        {
            _stackLock.Release();
        }
    }

    private async Task<IReadOnlyList<string>> ExitOwnerInternalAsync(string ownerId, CancellationToken ct)
    {
        var logs = new List<string>();
        var ownerLayers = await _store.GetLayersForOwnerAsync(ownerId, ct);
        foreach (var layer in ownerLayers)
        {
            var beforeLayers = await _store.GetLayersForResourceAsync(layer.ResourceKey, ct);
            var previousWinner = SelectTopOwner(beforeLayers);
            var wasOverridden = beforeLayers.Any(l => l.UserOverridden);

            await _store.DeleteLayerAsync(ownerId, layer.ResourceKey, ct);
            var remaining = await _store.GetLayersForResourceAsync(layer.ResourceKey, ct);

            if (remaining.Count == 0)
            {
                var baseline = await _store.GetBaselineAsync(layer.ResourceKey, ct);
                if (!wasOverridden && baseline is not null)
                {
                    var executor = FindExecutor(baseline.ActionName);
                    if (executor is not null)
                    {
                        var reverted = await executor.RevertAsync(layer.ResourceKey, baseline.ActionName, baseline.BaselineValue, ct);
                        logs.Add(reverted
                            ? $"Restored baseline for '{layer.ResourceKey}'"
                            : $"Failed restoring baseline for '{layer.ResourceKey}'");
                    }
                }
                else if (wasOverridden)
                {
                    logs.Add($"Kept user's manual override for '{layer.ResourceKey}' on exit");
                }

                await _store.DeleteBaselineAsync(layer.ResourceKey, ct);
            }
            else
            {
                var nextWinner = SelectTopOwner(remaining);
                if (nextWinner is not null && !nextWinner.UserOverridden && previousWinner?.OwnerId == ownerId)
                {
                    var executor = FindExecutor(nextWinner.ActionName);
                    if (executor is not null)
                    {
                        var reverted = await executor.RevertAsync(nextWinner.ResourceKey, nextWinner.ActionName, nextWinner.DesiredValue, ct);
                        logs.Add($"Handed '{nextWinner.ResourceKey}' back to '{nextWinner.OwnerId}' (ok={reverted})");
                    }
                }
            }
        }
        return logs;
    }

    private static StateLayer? SelectTopOwner(IReadOnlyList<StateLayer> layers) =>
        layers
            .OrderByDescending(l => l.Priority)
            .ThenByDescending(l => l.EnteredAtUtc)
            .FirstOrDefault();

    private IActionExecutor? FindExecutor(string actionName) =>
        _executors.FirstOrDefault(e => e.CanHandle(actionName));
}
