using System.Text.Json;
using Routines.Core.Engine;
using Routines.Core.Models;
using Xunit;

namespace Routines.Core.Tests;

public sealed class ConditionEvaluatorTests
{
    private readonly ConditionEvaluator _evaluator = new();

    private static TriggerGroup ParseGroup(string json) =>
        JsonSerializer.Deserialize<TriggerGroup>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    [Fact]
    public void EvaluatesOvernightTimeWindowsCorrectly()
    {
        var group = ParseGroup("""
        {
          "logic": "ALL",
          "conditions": [
            { "sensor": "time.hhmm", "op": "between", "value": ["23:00", "07:00"] }
          ]
        }
        """);

        Assert.True(_evaluator.EvaluateGroup(group, new Dictionary<string, object?> { ["time.hhmm"] = "23:30" }));
        Assert.True(_evaluator.EvaluateGroup(group, new Dictionary<string, object?> { ["time.hhmm"] = "02:15" }));
        Assert.False(_evaluator.EvaluateGroup(group, new Dictionary<string, object?> { ["time.hhmm"] = "14:00" }));
    }

    [Fact]
    public void EvaluatesNestedAllAnyWithNegateAndIn()
    {
        var group = ParseGroup("""
        {
          "logic": "ALL",
          "conditions": [
            { "sensor": "power.ac_connected", "op": "eq", "value": false },
            {
              "logic": "ANY",
              "conditions": [
                { "sensor": "power.battery_percent", "op": "lte", "value": 30 },
                { "sensor": "app.foreground_process", "op": "in", "value": ["cs2", "valorant"] }
              ]
            },
            { "sensor": "power.session_locked", "op": "eq", "value": true, "negate": true }
          ]
        }
        """);

        var sensors = new Dictionary<string, object?>
        {
            ["power.ac_connected"] = false,
            ["power.battery_percent"] = 25,
            ["app.foreground_process"] = "code",
            ["power.session_locked"] = false
        };

        Assert.True(_evaluator.EvaluateGroup(group, sensors));

        sensors["power.session_locked"] = true;
        Assert.False(_evaluator.EvaluateGroup(group, sensors));
    }

    [Fact]
    public void EvaluatesChangedOperatorUsingPreviousSnapshot()
    {
        var group = ParseGroup("""
        {
          "logic": "ALL",
          "conditions": [
            { "sensor": "files.downloads_new_ext", "op": "changed" }
          ]
        }
        """);

        var prev = new Dictionary<string, object?> { ["files.downloads_new_ext"] = ".txt" };
        var currSame = new Dictionary<string, object?> { ["files.downloads_new_ext"] = ".txt" };
        var currDiff = new Dictionary<string, object?> { ["files.downloads_new_ext"] = ".pdf" };

        Assert.False(_evaluator.EvaluateGroup(group, currSame, prev));
        Assert.True(_evaluator.EvaluateGroup(group, currDiff, prev));
    }
}
