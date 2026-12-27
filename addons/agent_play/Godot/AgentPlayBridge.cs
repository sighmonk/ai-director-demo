using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AgentPlay.Core;
using Godot;

namespace AgentPlay.Godot;

/// <summary>
/// Headless stdin/stdout protocol adapter for the local MCP server. Reads one JSON command per
/// stdin line and writes one marker-prefixed JSON response per stdout line
/// (<c>@agent-play {...}</c>); unrelated stdout lines are game logs ignored by the client. Commands:
/// <c>manifest</c>, <c>scenarios</c>, <c>reset</c>, <c>observe</c>, <c>step</c>, <c>run_until</c>,
/// <c>replay</c> and <c>replay_verify</c>.
/// </summary>
/// <remarks>
/// Add the game adapter as a direct child node implementing <see cref="IAgentPlayAdapter"/> (or call
/// <see cref="Configure"/> before the bridge enters the tree). The bridge validates the adapter
/// manifest, starts the harness, reparents the adapter node under the harness so harness processing
/// runs before gameplay, and announces readiness on stdout. No game rules live here.
/// </remarks>
public partial class AgentPlayBridge : Node
{
    private static readonly object WriteLock = new();

    private readonly ConcurrentQueue<string?> _pendingLines = new();
    private readonly List<string> _appliedInputs = new();
    private IAgentPlayAdapter? _adapter;
    private AgentPlayManifest? _manifest;
    private AgentPlayHarness? _harness;
    private bool _busy;
    private bool _shuttingDown;

    [Export] private NodePath _adapterPath = new();

    public void Configure(IAgentPlayAdapter adapter)
    {
        _adapter = adapter ?? throw new ArgumentNullException(nameof(adapter));
    }

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        try
        {
            IAgentPlayAdapter adapter = _adapter ?? ResolveAdapter();
            AgentPlayManifest manifest = adapter.Manifest
                ?? throw new InvalidOperationException("The adapter returned no manifest.");
            AgentPlayManifestValidator.Validate(manifest);
            _adapter = adapter;
            _manifest = manifest;
            var harness = new AgentPlayHarness { Name = "AgentPlayHarness", RecordTrace = true };
            AddChild(harness);
            harness.Configure(adapter);
            _harness = harness;
            var reader = new Thread(ReadLines) { IsBackground = true, Name = "AgentPlayBridgeStdin" };
            reader.Start();
            WriteLine(
                "{\"ready\":true,\"protocolVersion\":"
                + manifest.ProtocolVersion.ToString(CultureInfo.InvariantCulture)
                + "}");
        }
        catch (Exception exception)
        {
            WriteLine("{\"ready\":false,\"error\":" + JsonSerializer.Serialize(exception.Message) + "}");
            GetTree().Quit(1);
        }
    }

    public override void _Process(double delta)
    {
        if (_busy || _shuttingDown)
        {
            return;
        }

        if (!_pendingLines.TryDequeue(out string? line))
        {
            return;
        }

        if (line == null)
        {
            Shutdown();
            return;
        }

        _busy = true;
        _ = HandleLineAsync(line);
    }

    private IAgentPlayAdapter ResolveAdapter()
    {
        string configuredPath = _adapterPath.ToString();
        if (!string.IsNullOrEmpty(configuredPath))
        {
            Node? configured = GetNodeOrNull(configuredPath);
            if (configured is IAgentPlayAdapter configuredAdapter)
            {
                return configuredAdapter;
            }
        }

        for (int i = 0; i < GetChildCount(); i++)
        {
            if (GetChild(i) is IAgentPlayAdapter adapter)
            {
                return adapter;
            }
        }

        throw new InvalidOperationException(
            "AgentPlayBridge has no adapter: add a child node implementing IAgentPlayAdapter "
            + "or assign _adapterPath / call Configure before adding the bridge to the tree.");
    }

    private void ReadLines()
    {
        try
        {
            while (true)
            {
                string? line = Console.In.ReadLine();
                if (line == null)
                {
                    _pendingLines.Enqueue(null);
                    return;
                }

                _pendingLines.Enqueue(line);
            }
        }
        catch (Exception)
        {
            _pendingLines.Enqueue(null);
        }
    }

    private async Task HandleLineAsync(string line)
    {
        string idText = "null";
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new BridgeException("Request must be a JSON object.");
            }

            if (root.TryGetProperty("id", out JsonElement idElement))
            {
                idText = idElement.GetRawText();
            }

            string command = RequireString(root, "cmd");
            string payload = await ExecuteAsync(command, root);
            WriteLine("{\"id\":" + idText + ",\"ok\":true," + payload + "}");
        }
        catch (Exception exception) when (exception is BridgeException
            or FormatException
            or ArgumentException
            or InvalidOperationException
            or JsonException)
        {
            WriteLine(
                "{\"id\":" + idText + ",\"ok\":false,\"error\":"
                + JsonSerializer.Serialize(exception.Message) + "}");
        }
        catch (Exception exception)
        {
            GD.PushError(exception.ToString());
            WriteLine(
                "{\"id\":" + idText + ",\"ok\":false,\"error\":"
                + JsonSerializer.Serialize("Internal error: " + exception.Message) + "}");
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task<string> ExecuteAsync(string command, JsonElement request)
    {
        switch (command)
        {
            case "manifest":
                return "\"manifest\":" + AgentPlayManifestJson.Serialize(RequireManifest());
            case "scenarios":
                return "\"scenarios\":" + AgentPlayManifestJson.SerializeScenarios(RequireManifest().Scenarios);
            case "reset":
                return ExecuteReset(request);
            case "observe":
                return ExecuteObserve();
            case "step":
                return await ExecuteStepAsync(request);
            case "run_until":
                return await ExecuteRunUntilAsync(request);
            case "replay":
                return ExecuteReplay();
            case "replay_verify":
                return await ExecuteReplayVerifyAsync(request);
            default:
                throw new BridgeException($"Unknown command '{command}'.");
        }
    }

    private string ExecuteReset(JsonElement request)
    {
        JsonElement seedElement = RequireProperty(request, "seed");
        if (seedElement.ValueKind != JsonValueKind.Number || !seedElement.TryGetUInt64(out ulong seed))
        {
            throw new BridgeException("'seed' must be a non-negative integer.");
        }

        AgentPlayHarness harness = RequireHarness();
        if (harness.IsRunning)
        {
            harness.Stop();
        }

        _appliedInputs.Clear();
        harness.Start(seed);
        return "\"seed\":" + seed.ToString(CultureInfo.InvariantCulture)
            + ",\"tick\":0,\"observation\":" + harness.Observe().Json;
    }

    private string ExecuteObserve()
    {
        AgentPlayHarness harness = RequireRunning();
        return "\"seed\":" + harness.Seed.ToString(CultureInfo.InvariantCulture)
            + ",\"tick\":" + harness.Tick.ToString(CultureInfo.InvariantCulture)
            + ",\"observation\":" + harness.Observe().Json;
    }

    private async Task<string> ExecuteStepAsync(JsonElement request)
    {
        AgentPlayHarness harness = RequireRunning();
        IAgentPlayAdapter adapter = RequireAdapter();
        JsonElement actionsElement = RequireProperty(request, "actions");
        int? ticksParameter = OptionalInt(request, "ticks");
        bool includeTrace = OptionalBool(request, "trace", false);
        var inputs = new List<string>();
        if (actionsElement.ValueKind == JsonValueKind.Array)
        {
            int length = actionsElement.GetArrayLength();
            if (length == 0)
            {
                throw new BridgeException("'actions' must not be empty.");
            }

            if (length > AgentPlayProtocol.MaxStepTicks)
            {
                throw new BridgeException(
                    $"'actions' must contain at most {AgentPlayProtocol.MaxStepTicks} inputs per step call.");
            }

            int index = 0;
            foreach (JsonElement item in actionsElement.EnumerateArray())
            {
                inputs.Add(NormalizeAction(adapter, item, $"action at index {index}"));
                index++;
            }

            if (ticksParameter is int requested)
            {
                if (length == 1)
                {
                    if (requested < 1 || requested > AgentPlayProtocol.MaxStepTicks)
                    {
                        throw new BridgeException(
                            $"'ticks' must be between 1 and {AgentPlayProtocol.MaxStepTicks}.");
                    }

                    string repeated = inputs[0];
                    inputs.Clear();
                    for (int i = 0; i < requested; i++)
                    {
                        inputs.Add(repeated);
                    }
                }
                else if (requested != length)
                {
                    throw new BridgeException("'ticks' must be omitted or equal to the number of actions.");
                }
            }
        }
        else if (actionsElement.ValueKind == JsonValueKind.Object)
        {
            string normalized = NormalizeAction(adapter, actionsElement, "action");
            int ticks = ticksParameter ?? 1;
            if (ticks < 1 || ticks > AgentPlayProtocol.MaxStepTicks)
            {
                throw new BridgeException(
                    $"'ticks' must be between 1 and {AgentPlayProtocol.MaxStepTicks}.");
            }

            inputs.Capacity = ticks;
            for (int i = 0; i < ticks; i++)
            {
                inputs.Add(normalized);
            }
        }
        else
        {
            throw new BridgeException("'actions' must be an action object or an array of action objects.");
        }

        int traceStart = harness.Trace.Count;
        AgentPlayObservation observation = await harness.StepAsync(inputs);
        _appliedInputs.AddRange(inputs);

        var payload = new StringBuilder();
        payload.Append("\"seed\":").Append(harness.Seed.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"tick\":").Append(harness.Tick.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"ticks\":").Append(inputs.Count.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"observation\":").Append(observation.Json);
        if (includeTrace)
        {
            AppendObservations(payload, harness.Trace, traceStart);
        }

        return payload.ToString();
    }

    private async Task<string> ExecuteRunUntilAsync(JsonElement request)
    {
        AgentPlayHarness harness = RequireRunning();
        IAgentPlayAdapter adapter = RequireAdapter();
        AgentPlayManifest manifest = RequireManifest();
        string conditionText = RequireString(request, "condition").Trim();
        if (conditionText.Length == 0)
        {
            throw new BridgeException("'condition' must not be empty.");
        }

        AgentPlayCondition condition;
        try
        {
            condition = AgentPlayCondition.Parse(conditionText, manifest.Metrics);
        }
        catch (FormatException exception)
        {
            throw new BridgeException("Invalid condition: " + exception.Message);
        }

        string? policyName = OptionalString(request, "policy");
        if (string.IsNullOrWhiteSpace(policyName))
        {
            policyName = manifest.DefaultPolicy;
        }

        if (string.IsNullOrWhiteSpace(policyName))
        {
            throw new BridgeException(
                "Missing 'policy' and the adapter manifest declares no default policy.");
        }

        string? optionsJson = null;
        if (request.TryGetProperty("options", out JsonElement optionsElement)
            && optionsElement.ValueKind != JsonValueKind.Null)
        {
            if (optionsElement.ValueKind != JsonValueKind.Object)
            {
                throw new BridgeException("'options' must be a JSON object.");
            }

            optionsJson = optionsElement.GetRawText();
        }

        int timeoutMs = OptionalInt(request, "timeoutMs") ?? AgentPlayProtocol.DefaultRunUntilTimeoutMs;
        if (timeoutMs < AgentPlayProtocol.MinRunUntilTimeoutMs
            || timeoutMs > AgentPlayProtocol.MaxRunUntilTimeoutMs)
        {
            throw new BridgeException(
                $"'timeoutMs' must be between {AgentPlayProtocol.MinRunUntilTimeoutMs} "
                + $"and {AgentPlayProtocol.MaxRunUntilTimeoutMs}.");
        }

        bool includeTrace = OptionalBool(request, "trace", false);
        IAgentPlayPolicy policy;
        try
        {
            policy = adapter.CreatePolicy(policyName, optionsJson);
        }
        catch (Exception exception) when (exception is ArgumentException
            or FormatException
            or InvalidOperationException)
        {
            throw new BridgeException(exception.Message);
        }

        int traceStart = harness.Trace.Count;
        double ticksPerSecond = Engine.PhysicsTicksPerSecond;
        int tickLimit = (int)Math.Ceiling(timeoutMs / 1000d * ticksPerSecond) + 2;
        var stopwatch = Stopwatch.StartNew();
        AgentPlayObservation observation = harness.Observe();
        int ticksRun = 0;
        bool reached = false;
        string outcome;
        while (true)
        {
            bool conditionMet;
            try
            {
                conditionMet = condition.Evaluate(observation);
            }
            catch (InvalidOperationException exception)
            {
                throw new BridgeException("Condition evaluation failed: " + exception.Message);
            }

            if (conditionMet)
            {
                reached = true;
                outcome = "condition";
                break;
            }

            if (!adapter.IsRunRunning)
            {
                outcome = "halted";
                break;
            }

            if (ticksRun >= tickLimit || stopwatch.ElapsedMilliseconds >= timeoutMs)
            {
                outcome = "timeout";
                break;
            }

            string actionJson;
            try
            {
                actionJson = policy.Decide(observation);
                actionJson = adapter.NormalizeAction(actionJson);
            }
            catch (Exception exception) when (exception is ArgumentException
                or FormatException
                or InvalidOperationException)
            {
                throw new BridgeException("Policy returned an invalid action: " + exception.Message);
            }

            if (string.IsNullOrWhiteSpace(actionJson))
            {
                throw new BridgeException("Policy returned an empty action.");
            }

            observation = await harness.StepAsync(actionJson);
            _appliedInputs.Add(actionJson);
            ticksRun++;
        }

        stopwatch.Stop();
        var payload = new StringBuilder();
        payload.Append("\"reached\":").Append(reached ? "true" : "false");
        payload.Append(",\"outcome\":\"").Append(outcome).Append('"');
        payload.Append(",\"condition\":").Append(JsonSerializer.Serialize(conditionText));
        payload.Append(",\"policy\":").Append(JsonSerializer.Serialize(policyName.Trim()));
        payload.Append(",\"ticksRun\":").Append(ticksRun.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"tick\":").Append(harness.Tick.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"elapsedMs\":").Append(stopwatch.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"observation\":").Append(observation.Json);
        if (includeTrace)
        {
            AppendObservations(payload, harness.Trace, traceStart);
        }

        return payload.ToString();
    }

    private string ExecuteReplay()
    {
        AgentPlayHarness harness = RequireRunning();
        IReadOnlyList<AgentPlayObservation> trace = harness.Trace;
        var observations = new List<string>(trace.Count);
        for (int i = 0; i < trace.Count; i++)
        {
            observations.Add(trace[i].Json);
        }

        string replay = AgentPlayReplayFormat.Build(harness.Seed, _appliedInputs, observations);
        var payload = new StringBuilder();
        payload.Append("\"seed\":").Append(harness.Seed.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"ticks\":").Append(_appliedInputs.Count.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"replay\":").Append(JsonSerializer.Serialize(replay));
        return payload.ToString();
    }

    private async Task<string> ExecuteReplayVerifyAsync(JsonElement request)
    {
        string replayText = RequireString(request, "replay");
        AgentPlayReplay replay;
        try
        {
            replay = AgentPlayReplayFormat.Parse(replayText);
        }
        catch (FormatException exception)
        {
            throw new BridgeException("Invalid replay: " + exception.Message);
        }

        IAgentPlayAdapter adapter = RequireAdapter();
        var normalizedInputs = new List<string>(replay.Inputs.Count);
        for (int i = 0; i < replay.Inputs.Count; i++)
        {
            string input;
            try
            {
                input = adapter.NormalizeAction(replay.Inputs[i]);
            }
            catch (Exception exception) when (exception is ArgumentException
                or FormatException
                or InvalidOperationException)
            {
                throw new BridgeException($"Invalid replay input at tick {i}: {exception.Message}");
            }

            normalizedInputs.Add(input);
        }

        AgentPlayHarness harness = RequireHarness();
        if (harness.IsRunning)
        {
            harness.Stop();
        }

        _appliedInputs.Clear();
        harness.Start(replay.Seed);
        if (normalizedInputs.Count > 0)
        {
            await harness.StepAsync(normalizedInputs);
            _appliedInputs.AddRange(normalizedInputs);
        }

        IReadOnlyList<AgentPlayObservation> trace = harness.Trace;
        int comparisonCount = Math.Min(trace.Count, replay.Observations.Count);
        int firstDifference = -1;
        string expected = string.Empty;
        string actual = string.Empty;
        for (int i = 0; i < comparisonCount; i++)
        {
            string current = trace[i].Json;
            if (!string.Equals(current, replay.Observations[i], StringComparison.Ordinal))
            {
                firstDifference = i;
                expected = replay.Observations[i];
                actual = current;
                break;
            }
        }

        if (firstDifference < 0 && trace.Count != replay.Observations.Count)
        {
            firstDifference = comparisonCount;
            expected = comparisonCount < replay.Observations.Count
                ? replay.Observations[comparisonCount]
                : string.Empty;
            actual = comparisonCount < trace.Count ? trace[comparisonCount].Json : string.Empty;
        }

        bool matches = firstDifference < 0;
        var payload = new StringBuilder();
        payload.Append("\"matches\":").Append(matches ? "true" : "false");
        payload.Append(",\"seed\":").Append(replay.Seed.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"ticks\":").Append(replay.Inputs.Count.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"observations\":").Append(trace.Count.ToString(CultureInfo.InvariantCulture));
        payload.Append(",\"firstDifference\":");
        if (matches)
        {
            payload.Append("null");
        }
        else
        {
            payload.Append("{\"tick\":").Append(firstDifference.ToString(CultureInfo.InvariantCulture));
            payload.Append(",\"expected\":").Append(JsonSerializer.Serialize(expected));
            payload.Append(",\"actual\":").Append(JsonSerializer.Serialize(actual));
            payload.Append('}');
        }

        payload.Append(",\"observation\":").Append(harness.Observe().Json);
        return payload.ToString();
    }

    private static void AppendObservations(
        StringBuilder payload,
        IReadOnlyList<AgentPlayObservation> trace,
        int startIndex)
    {
        payload.Append(",\"observations\":[");
        for (int i = startIndex; i < trace.Count; i++)
        {
            if (i > startIndex)
            {
                payload.Append(',');
            }

            payload.Append(trace[i].Json);
        }

        payload.Append(']');
    }

    private static string NormalizeAction(IAgentPlayAdapter adapter, JsonElement element, string label)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new BridgeException($"{label} must be a JSON object.");
        }

        try
        {
            string normalized = adapter.NormalizeAction(element.GetRawText());
            if (string.IsNullOrWhiteSpace(normalized))
            {
                throw new BridgeException($"{label} normalized to empty JSON.");
            }

            return normalized;
        }
        catch (Exception exception) when (exception is FormatException
            or ArgumentException
            or InvalidOperationException)
        {
            throw new BridgeException($"Invalid {label}: {exception.Message}");
        }
    }

    private AgentPlayHarness RequireHarness()
    {
        AgentPlayHarness? harness = _harness;
        if (harness == null || !GodotObject.IsInstanceValid(harness))
        {
            throw new BridgeException("The agent play harness is not available.");
        }

        return harness;
    }

    private AgentPlayHarness RequireRunning()
    {
        AgentPlayHarness harness = RequireHarness();
        if (!harness.IsRunning)
        {
            throw new BridgeException("No active run; call reset first.");
        }

        return harness;
    }

    private IAgentPlayAdapter RequireAdapter()
    {
        IAgentPlayAdapter? adapter = _adapter;
        if (adapter == null)
        {
            throw new BridgeException("The agent play adapter is not available.");
        }

        return adapter;
    }

    private AgentPlayManifest RequireManifest()
    {
        return _manifest ?? throw new BridgeException("The agent play manifest is not available.");
    }

    private static JsonElement RequireProperty(JsonElement request, string name)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            throw new BridgeException($"Missing required '{name}'.");
        }

        return value;
    }

    private static string RequireString(JsonElement request, string name)
    {
        JsonElement value = RequireProperty(request, name);
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new BridgeException($"'{name}' must be a string.");
        }

        return value.GetString() ?? string.Empty;
    }

    private static string? OptionalString(JsonElement request, string name)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new BridgeException($"'{name}' must be a string.");
        }

        return value.GetString();
    }

    private static bool OptionalBool(JsonElement request, string name, bool fallback)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return fallback;
        }

        if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new BridgeException($"'{name}' must be a boolean.");
        }

        return value.GetBoolean();
    }

    private static int? OptionalInt(JsonElement request, string name)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int result))
        {
            throw new BridgeException($"'{name}' must be an integer.");
        }

        return result;
    }

    private void Shutdown()
    {
        _shuttingDown = true;
        AgentPlayHarness? harness = _harness;
        if (harness != null && GodotObject.IsInstanceValid(harness) && harness.IsRunning)
        {
            harness.Stop();
        }

        if (IsInsideTree())
        {
            GetTree().Quit(0);
        }
    }

    private static void WriteLine(string json)
    {
        lock (WriteLock)
        {
            Console.Out.WriteLine(AgentPlayProtocol.LinePrefix + json);
            Console.Out.Flush();
        }
    }

    private sealed class BridgeException : Exception
    {
        public BridgeException(string message)
            : base(message)
        {
        }
    }
}
