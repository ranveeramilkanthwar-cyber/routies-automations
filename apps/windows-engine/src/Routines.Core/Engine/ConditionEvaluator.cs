using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Routines.Core.Models;

namespace Routines.Core.Engine;

/// <summary>
/// Evaluates nested ALL/ANY trigger trees against live and previous sensor snapshots.
/// </summary>
public sealed class ConditionEvaluator
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public bool EvaluateGroup(
        TriggerGroup? group,
        IReadOnlyDictionary<string, object?> currentSensors,
        IReadOnlyDictionary<string, object?>? previousSensors = null)
    {
        if (group is null || group.Conditions.Count == 0)
            return false;

        if (group.Logic == TriggerLogic.ALL)
        {
            foreach (var node in group.Conditions)
            {
                if (!EvaluateNode(node, currentSensors, previousSensors))
                    return false;
            }
            return true;
        }

        foreach (var node in group.Conditions)
        {
            if (EvaluateNode(node, currentSensors, previousSensors))
                return true;
        }
        return false;
    }

    private bool EvaluateNode(
        JsonElement node,
        IReadOnlyDictionary<string, object?> currentSensors,
        IReadOnlyDictionary<string, object?>? previousSensors)
    {
        if (node.ValueKind != JsonValueKind.Object)
            return false;

        if (node.TryGetProperty("logic", out _))
        {
            var nested = node.Deserialize<TriggerGroup>(JsonOpts);
            return EvaluateGroup(nested, currentSensors, previousSensors);
        }

        var cond = node.Deserialize<Condition>(JsonOpts);
        if (cond is null || string.IsNullOrWhiteSpace(cond.Sensor))
            return false;

        var matched = EvaluateSingle(cond, currentSensors, previousSensors);
        return cond.Negate ? !matched : matched;
    }

    private static bool EvaluateSingle(
        Condition cond,
        IReadOnlyDictionary<string, object?> currentSensors,
        IReadOnlyDictionary<string, object?>? previousSensors)
    {
        currentSensors.TryGetValue(cond.Sensor, out var currentRaw);
        object? prevRaw = null;
        previousSensors?.TryGetValue(cond.Sensor, out prevRaw);

        var op = cond.Op.Trim().ToLowerInvariant();
        if (op == "changed")
        {
            if (previousSensors is null) return false;
            var changed = !ValuesEqual(currentRaw, prevRaw);
            if (!changed || cond.Value is null || cond.Value.Value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                return changed;
            return ValuesEqual(currentRaw, ExtractPrimitive(cond.Value.Value));
        }

        if (currentRaw is null)
            return op == "neq" && cond.Value is { ValueKind: not JsonValueKind.Null };

        var expected = cond.Value is { } v ? ExtractPrimitive(v) : null;

        return op switch
        {
            "eq" => ValuesEqual(currentRaw, expected),
            "neq" => !ValuesEqual(currentRaw, expected),
            "gt" => CompareNumeric(currentRaw, expected) > 0,
            "gte" => CompareNumeric(currentRaw, expected) >= 0,
            "lt" => CompareNumeric(currentRaw, expected) < 0,
            "lte" => CompareNumeric(currentRaw, expected) <= 0,
            "contains" => ContainsCheck(currentRaw, expected),
            "matches" => RegexCheck(currentRaw, expected),
            "in" => InCheck(currentRaw, cond.Value),
            "between" => BetweenCheck(currentRaw, cond.Value),
            _ => false
        };
    }

    private static bool ContainsCheck(object current, object? expected)
    {
        if (expected is null) return false;
        if (current is IEnumerable<string> seq)
        {
            var needle = expected.ToString() ?? string.Empty;
            return seq.Any(item => item.Contains(needle, StringComparison.OrdinalIgnoreCase));
        }
        return (current.ToString() ?? string.Empty)
            .Contains(expected.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    private static bool RegexCheck(object current, object? expected)
    {
        var pattern = expected?.ToString();
        if (string.IsNullOrEmpty(pattern)) return false;
        return Regex.IsMatch(current.ToString() ?? string.Empty, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(150));
    }

    private static bool InCheck(object current, JsonElement? expectedJson)
    {
        if (expectedJson is not { ValueKind: JsonValueKind.Array } arr)
            return false;

        foreach (var item in arr.EnumerateArray())
        {
            if (ValuesEqual(current, ExtractPrimitive(item)))
                return true;
        }
        return false;
    }

    private static bool BetweenCheck(object current, JsonElement? expectedJson)
    {
        if (expectedJson is not { ValueKind: JsonValueKind.Array } arr || arr.GetArrayLength() != 2)
            return false;

        var first = ExtractPrimitive(arr[0]);
        var second = ExtractPrimitive(arr[1]);

        if (TryParseTime(current, out var curTime) && TryParseTime(first, out var start) && TryParseTime(second, out var end))
        {
            // Handle overnight windows like 23:00 -> 07:00
            return start <= end
                ? curTime >= start && curTime <= end
                : curTime >= start || curTime <= end;
        }

        if (TryToDouble(current, out var val) && TryToDouble(first, out var min) && TryToDouble(second, out var max))
            return val >= min && val <= max;

        return false;
    }

    private static bool TryParseTime(object? value, out TimeOnly time)
    {
        time = default;
        if (value is null) return false;
        return TimeOnly.TryParseExact(value.ToString()?.Trim(), new[] { "H:mm", "HH:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out time);
    }

    private static int CompareNumeric(object left, object? right)
    {
        if (!TryToDouble(left, out var l) || !TryToDouble(right, out var r))
            return int.MinValue;
        return l.CompareTo(r);
    }

    private static bool ValuesEqual(object? left, object? right)
    {
        if (left is null && right is null) return true;
        if (left is null || right is null) return false;

        if (TryToDouble(left, out var ld) && TryToDouble(right, out var rd))
            return Math.Abs(ld - rd) < 1e-6;

        if (left is bool lb && right is bool rb)
            return lb == rb;

        return string.Equals(left.ToString(), right.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryToDouble(object? val, out double number)
    {
        number = 0;
        if (val is null or bool) return false;
        return val switch
        {
            double d => (number = d) == d,
            float f => (number = f) == f,
            int i => (number = i) == i,
            long l => (number = l) == l,
            decimal m => (number = (double)m) == (double)m,
            _ => double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number)
        };
    }

    private static object? ExtractPrimitive(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.TryGetInt64(out var l) ? l : element.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Array => element.EnumerateArray().Select(e => e.ToString()).ToArray(),
            _ => null
        };
    }
}
