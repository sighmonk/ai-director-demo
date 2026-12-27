using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using AgentPlay.Core;
using Godot;

namespace AgentPlay.Godot;

/// <summary>
/// Headless scripted-policy runner for CI and local checks. Resolves the adapter from a child node,
/// starts the harness with a seed (or a manifest scenario) and steps the policy for a bounded
/// number of ticks, printing each observation as a <c>OBS &lt;json&gt;</c> line and a final status
/// line. Exits with code 0 on success or 1 on failure (including an unreached condition).
/// </summary>
/// <remarks>
/// User arguments (after <c>--</c>): <c>--seed=&lt;uint64&gt;</c>, <c>--scenario=&lt;id&gt;</c>,
/// <c>--policy=&lt;name&gt;</c>, <c>--options=&lt;json&gt;</c>, <c>--until=&lt;condition&gt;</c>,
/// <c>--ticks=&lt;n&gt;</c>. Scenario values are used as defaults; explicit arguments override them.
/// </remarks>
public partial class AgentPlayRunner : Node
{
    private IAgentPlayAdapter? _adapter;
    private AgentPlayHarness? _harness;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        try
        {
            _adapter = ResolveAdapter();
            AgentPlayManifest manifest = _adapter.Manifest
                ?? throw new RunnerException("The adapter returned no manifest.");
            AgentPlayManifestValidator.Validate(manifest);
            var harness = new AgentPlayHarness { Name = "AgentPlayHarness", RecordTrace = false };
            AddChild(harness);
            harness.Configure(_adapter);
            _harness = harness;
        }
        catch (Exception exception)
        {
            Fail(exception.Message);
            return;
        }

        _ = RunAsync();
    }

    private async Task RunAsync()
    {
        IAgentPlayAdapter adapter = _adapter!;
        AgentPlayHarness harness = _harness!;
        AgentPlayManifest manifest = adapter.Manifest;
        try
        {
            var arguments = ParseArguments(OS.GetCmdlineUserArgs());
            AgentPlayScenario? scenario = null;
            string? scenarioId = Value(arguments, "scenario");
            if (!string.IsNullOrWhiteSpace(scenarioId))
            {
                for (int i = 0; i < manifest.Scenarios.Count; i++)
                {
                    if (string.Equals(manifest.Scenarios[i].Id, scenarioId, StringComparison.Ordinal))
                    {
                        scenario = manifest.Scenarios[i];
                        break;
                    }
                }

                if (scenario == null)
                {
                    var ids = new List<string>();
                    for (int i = 0; i < manifest.Scenarios.Count; i++)
                    {
                        ids.Add(manifest.Scenarios[i].Id);
                    }

                    throw new RunnerException(
                        $"Unknown scenario '{scenarioId}'. Available: {string.Join(", ", ids)}.");
                }
            }

            ulong seed = scenario?.Seed ?? 0;
            string? seedText = Value(arguments, "seed");
            if (seedText != null && !ulong.TryParse(seedText, NumberStyles.None, CultureInfo.InvariantCulture, out seed))
            {
                throw new RunnerException("'--seed' must be a non-negative integer.");
            }

            string? policyName = Value(arguments, "policy") ?? scenario?.Policy ?? manifest.DefaultPolicy;
            if (string.IsNullOrWhiteSpace(policyName))
            {
                throw new RunnerException("No policy specified and the manifest has no default policy.");
            }

            string? optionsJson = Value(arguments, "options") ?? scenario?.OptionsJson;
            string? conditionText = Value(arguments, "until") ?? scenario?.Condition;
            int defaultMaxTicks = scenario?.TimeoutMs is int timeoutMs
                ? (int)Math.Ceiling(timeoutMs / 1000d * Engine.PhysicsTicksPerSecond)
                : AgentPlayProtocol.MaxStepTicks;
            int maxTicks = defaultMaxTicks;
            string? ticksText = Value(arguments, "ticks");
            if (ticksText != null
                && (!int.TryParse(ticksText, NumberStyles.None, CultureInfo.InvariantCulture, out maxTicks)
                    || maxTicks < 1
                    || maxTicks > AgentPlayProtocol.MaxReplayTicks))
            {
                throw new RunnerException(
                    $"'--ticks' must be between 1 and {AgentPlayProtocol.MaxReplayTicks}.");
            }

            IAgentPlayPolicy policy = adapter.CreatePolicy(policyName, optionsJson);
            AgentPlayCondition? condition = conditionText == null
                ? null
                : AgentPlayCondition.Parse(conditionText, manifest.Metrics);
            harness.Start(seed);
            AgentPlayObservation observation = harness.Observe();
            PrintObservation(observation);
            int ticksRun = 0;
            bool reached = false;
            while (true)
            {
                if (condition != null && condition.Evaluate(observation))
                {
                    reached = true;
                    break;
                }

                if (!adapter.IsRunActive || !adapter.IsRunRunning)
                {
                    break;
                }

                if (ticksRun >= maxTicks)
                {
                    break;
                }

                string action = adapter.NormalizeAction(policy.Decide(observation));
                observation = await harness.StepAsync(action);
                ticksRun++;
                PrintObservation(observation);
            }

            if (harness.IsRunning)
            {
                harness.Stop();
            }

            if (condition != null && !reached)
            {
                GD.Print(
                    "FAIL condition not reached after " + ticksRun.ToString(CultureInfo.InvariantCulture)
                    + " ticks (seed " + seed.ToString(CultureInfo.InvariantCulture) + ", policy " + policyName + ")");
                GetTree().Quit(1);
                return;
            }

            GD.Print(
                "DONE seed=" + seed.ToString(CultureInfo.InvariantCulture)
                + " ticks=" + ticksRun.ToString(CultureInfo.InvariantCulture)
                + " policy=" + policyName
                + (condition == null ? " reached=n/a" : " reached=true"));
            GetTree().Quit(0);
        }
        catch (Exception exception) when (exception is RunnerException
            or FormatException
            or ArgumentException
            or InvalidOperationException)
        {
            if (IsInsideTree() && harness.IsRunning)
            {
                try
                {
                    harness.Stop();
                }
                catch (Exception)
                {
                    // Swallow cleanup errors while reporting the original failure.
                }
            }

            Fail(exception.Message);
        }
        catch (Exception exception)
        {
            GD.PushError(exception.ToString());
            if (IsInsideTree() && harness.IsRunning)
            {
                try
                {
                    harness.Stop();
                }
                catch (Exception)
                {
                    // Swallow cleanup errors while reporting the original failure.
                }
            }

            Fail("Internal error: " + exception.Message);
        }
    }

    private IAgentPlayAdapter ResolveAdapter()
    {
        for (int i = 0; i < GetChildCount(); i++)
        {
            if (GetChild(i) is IAgentPlayAdapter adapter)
            {
                return adapter;
            }
        }

        throw new RunnerException(
            "AgentPlayRunner has no adapter child node implementing IAgentPlayAdapter.");
    }

    private static Dictionary<string, string> ParseArguments(IEnumerable<string> args)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string arg in args)
        {
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                throw new RunnerException($"Unexpected argument '{arg}'.");
            }

            int separator = arg.IndexOf('=');
            if (separator < 0)
            {
                throw new RunnerException($"Argument '{arg}' must use --name=value.");
            }

            string name = arg.Substring(2, separator - 2);
            if (name.Length == 0)
            {
                throw new RunnerException($"Argument '{arg}' has no name.");
            }

            result[name] = arg.Substring(separator + 1);
        }

        foreach (string key in result.Keys)
        {
            if (key is not ("seed" or "scenario" or "policy" or "options" or "until" or "ticks"))
            {
                throw new RunnerException($"Unknown argument '--{key}'.");
            }
        }

        return result;
    }

    private static string? Value(Dictionary<string, string> arguments, string name)
    {
        return arguments.TryGetValue(name, out string? value) ? value : null;
    }

    private static void PrintObservation(AgentPlayObservation observation)
    {
        GD.Print("OBS " + observation.Json);
    }

    private void Fail(string message)
    {
        GD.Print("FAIL " + message);
        if (IsInsideTree())
        {
            GetTree().Quit(1);
        }
    }

    private sealed class RunnerException : Exception
    {
        public RunnerException(string message)
            : base(message)
        {
        }
    }
}
