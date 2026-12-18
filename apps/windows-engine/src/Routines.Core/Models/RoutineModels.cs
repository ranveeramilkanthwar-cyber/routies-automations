using System.Text.Json;
using System.Text.Json.Serialization;

namespace Routines.Core.Models;

public enum TrustTier
{
    SilentReversible = 1,
    AutonomousNotify = 2,
    ApprovalRequired = 3
}

public enum TriggerLogic
{
    ALL,
    ANY
}

public enum TriggerKind
{
    State,
    Event,
    Schedule
}

public enum ExitBehavior
{
    AutoReverse,
    Keep
}

public sealed class RoutineBundle
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "1.0";

    [JsonPropertyName("modes")]
    public List<ModeDefinition> Modes { get; set; } = new();

    [JsonPropertyName("routines")]
    public List<RoutineDefinition> Routines { get; set; } = new();
}

public sealed class ModeDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("icon")]
    public string? Icon { get; set; }

    [JsonPropertyName("color")]
    public string? Color { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 50;

    [JsonPropertyName("auto_trigger")]
    public TriggerGroup? AutoTrigger { get; set; }

    [JsonPropertyName("actions")]
    public List<ActionStep> Actions { get; set; } = new();

    [JsonPropertyName("on_exit")]
    [JsonConverter(typeof(ExitBehaviorConverter))]
    public ExitBehavior OnExit { get; set; } = ExitBehavior.AutoReverse;
}

public sealed class RoutineDefinition
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    [JsonPropertyName("category")]
    public string Category { get; set; } = "custom";

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    [JsonPropertyName("target")]
    public string Target { get; set; } = "local";

    [JsonPropertyName("mode_id")]
    public string? ModeId { get; set; }

    [JsonPropertyName("priority")]
    public int Priority { get; set; } = 20;

    [JsonPropertyName("trust_tier")]
    public int TrustTierValue { get; set; } = 1;

    [JsonIgnore]
    public TrustTier EffectiveTrustTier => (TrustTier)Math.Clamp(TrustTierValue, 1, 3);

    [JsonPropertyName("debounce_ms")]
    public int DebounceMs { get; set; } = 500;

    [JsonPropertyName("cooldown_seconds")]
    public int CooldownSeconds { get; set; } = 5;

    [JsonPropertyName("trigger_kind")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TriggerKind TriggerKind { get; set; } = TriggerKind.State;

    [JsonPropertyName("trigger")]
    public TriggerGroup Trigger { get; set; } = new();

    [JsonPropertyName("actions")]
    public List<ActionStep> Actions { get; set; } = new();

    [JsonPropertyName("on_exit")]
    [JsonConverter(typeof(ExitBehaviorConverter))]
    public ExitBehavior OnExit { get; set; } = ExitBehavior.AutoReverse;

    [JsonPropertyName("cloud_cron")]
    public string? CloudCron { get; set; }

    [JsonPropertyName("wake_ttl_seconds")]
    public int WakeTtlSeconds { get; set; } = 3600;
}

public sealed class TriggerGroup
{
    [JsonPropertyName("logic")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public TriggerLogic Logic { get; set; } = TriggerLogic.ALL;

    [JsonPropertyName("conditions")]
    public List<JsonElement> Conditions { get; set; } = new();
}

public sealed class Condition
{
    [JsonPropertyName("sensor")]
    public string Sensor { get; set; } = string.Empty;

    [JsonPropertyName("op")]
    public string Op { get; set; } = "eq";

    [JsonPropertyName("value")]
    public JsonElement? Value { get; set; }

    [JsonPropertyName("negate")]
    public bool Negate { get; set; }
}

public sealed class ActionStep
{
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    [JsonPropertyName("action")]
    public string Action { get; set; } = string.Empty;

    [JsonPropertyName("params")]
    public Dictionary<string, JsonElement> Params { get; set; } = new();

    [JsonPropertyName("reversible")]
    public bool Reversible { get; set; }

    [JsonPropertyName("resource_key")]
    public string? ResourceKey { get; set; }

    [JsonPropertyName("trust_tier")]
    public int? TrustTierOverride { get; set; }

    [JsonPropertyName("delay_ms")]
    public int DelayMs { get; set; }

    [JsonPropertyName("save_as")]
    public string? SaveAs { get; set; }

    [JsonPropertyName("if")]
    public string? ConditionExpression { get; set; }

    [JsonIgnore]
    public string EffectiveResourceKey => string.IsNullOrWhiteSpace(ResourceKey) ? Action : ResourceKey!;
}

public sealed record StateLayer(
    string OwnerId,
    string ResourceKey,
    string ActionName,
    int Priority,
    DateTimeOffset EnteredAtUtc,
    JsonElement DesiredValue,
    bool UserOverridden = false);

public sealed record ResourceBaseline(
    string ResourceKey,
    string ActionName,
    JsonElement BaselineValue,
    DateTimeOffset CapturedAtUtc);

public sealed record AuditEntry(
    long Id,
    DateTimeOffset TimestampUtc,
    string OwnerId,
    string OwnerName,
    string EventType,
    string Summary,
    bool Success = true);

public sealed record PendingApproval(
    string ApprovalId,
    string RoutineId,
    string RoutineName,
    string ActionName,
    string Summary,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc);

public sealed class ExitBehaviorConverter : JsonConverter<ExitBehavior>
{
    public override ExitBehavior Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var raw = reader.GetString()?.Trim().ToLowerInvariant();
        return raw switch
        {
            "keep" => ExitBehavior.Keep,
            _ => ExitBehavior.AutoReverse
        };
    }

    public override void Write(Utf8JsonWriter writer, ExitBehavior value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value == ExitBehavior.Keep ? "keep" : "auto_reverse");
    }
}
