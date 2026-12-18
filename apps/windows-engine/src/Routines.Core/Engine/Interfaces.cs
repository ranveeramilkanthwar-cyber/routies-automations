using System.Text.Json;
using Routines.Core.Models;

namespace Routines.Core.Engine;

public interface IStateStore
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<ResourceBaseline?> GetBaselineAsync(string resourceKey, CancellationToken ct = default);
    Task SaveBaselineIfMissingAsync(ResourceBaseline baseline, CancellationToken ct = default);
    Task DeleteBaselineAsync(string resourceKey, CancellationToken ct = default);

    Task<IReadOnlyList<StateLayer>> GetAllLayersAsync(CancellationToken ct = default);
    Task<IReadOnlyList<StateLayer>> GetLayersForResourceAsync(string resourceKey, CancellationToken ct = default);
    Task<IReadOnlyList<StateLayer>> GetLayersForOwnerAsync(string ownerId, CancellationToken ct = default);
    Task UpsertLayerAsync(StateLayer layer, CancellationToken ct = default);
    Task MarkResourceUserOverriddenAsync(string resourceKey, CancellationToken ct = default);
    Task DeleteLayerAsync(string ownerId, string resourceKey, CancellationToken ct = default);

    Task<bool> IsAlwaysAllowedAsync(string routineId, CancellationToken ct = default);
    Task SetAlwaysAllowedAsync(string routineId, bool allowed, CancellationToken ct = default);

    Task AppendAuditAsync(string ownerId, string ownerName, string eventType, string summary, bool success = true, CancellationToken ct = default);
    Task<IReadOnlyList<AuditEntry>> GetRecentAuditAsync(int limit = 100, CancellationToken ct = default);
}

public interface IActionExecutor
{
    bool CanHandle(string actionName);
    Task<JsonElement?> ReadCurrentStateAsync(string resourceKey, string actionName, CancellationToken ct = default);
    Task<ActionExecutionResult> ExecuteAsync(
        ActionStep step,
        IReadOnlyDictionary<string, object?> variables,
        CancellationToken ct = default);
    Task<bool> RevertAsync(string resourceKey, string actionName, JsonElement targetValue, CancellationToken ct = default);
}

public sealed record ActionExecutionResult(
    bool Success,
    string Summary,
    JsonElement? AppliedValue = null,
    object? OutputVariable = null);

public interface IApprovalGate
{
    Task<ApprovalDecision> RequestApprovalAsync(PendingApproval request, CancellationToken ct = default);
}

public enum ApprovalDecision
{
    ApprovedOnce,
    ApprovedAlways,
    Denied
}
