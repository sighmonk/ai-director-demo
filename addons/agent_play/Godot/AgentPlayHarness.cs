using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AgentPlay.Core;
using Godot;

namespace AgentPlay.Godot;

/// <summary>
/// Fixed-tick headless harness: starts seeded runs through an adapter, applies one normalized
/// action per physics tick, captures canonical observations and freezes the scene tree while idle so
/// results depend only on the seed and per-tick actions.
/// </summary>
/// <remarks>
/// A simulation tick is one Godot physics tick at the project's fixed rate. The harness processes
/// before its adapter node and gameplay descendants in tree order (the harness parent is processed
/// first) and unpauses the tree while the adapter reports a running state. The adapter and its
/// gameplay descendants must be pausable (or explicitly <c>ProcessMode.Pausable</c>) so waiting
/// between steps never advances the simulation. Use <c>Configure</c> before <c>Start</c>; when the
/// adapter is a <see cref="Node"/> it is parented under the harness so ticking order is stable.
/// </remarks>
public partial class AgentPlayHarness : Node
{
    private readonly List<AgentPlayObservation> _trace = new();
    private readonly Queue<StepRequest> _requests = new();
    private readonly List<TaskCompletionSource<AgentPlayObservation>> _scheduledCompletions = new();
    private IAgentPlayAdapter? _adapter;
    private StepRequest? _currentRequest;
    private TaskCompletionSource<AgentPlayObservation>? _pendingCompletion;
    private bool _tickInFlight;
    private bool _treePauseCaptured;
    private bool _treePausedBeforeStart;
    private int _generation;

    /// <summary>Duration of one simulated tick: the project's fixed physics step.</summary>
    public static double FixedTickSeconds => 1.0 / Engine.PhysicsTicksPerSecond;

    public bool IsRunning => _adapter?.IsRunActive ?? false;

    public ulong Seed { get; private set; }

    /// <summary>Number of simulated ticks completed since <see cref="Start"/>.</summary>
    public long Tick { get; private set; }

    public AgentPlayObservation? LatestObservation { get; private set; }

    /// <summary>Recorded observations (tick 0 plus one per completed tick) while enabled.</summary>
    public IReadOnlyList<AgentPlayObservation> Trace => _trace;

    public bool RecordTrace { get; set; } = true;

    public override void _Ready()
    {
        ProcessMode = ProcessModeEnum.Always;
        SetPhysicsProcess(true);
    }

    /// <summary>
    /// Binds the adapter (a <see cref="Node"/> adapter is moved under this harness so the harness
    /// processes before it) and prepares the harness for <see cref="Start"/>.
    /// </summary>
    public void Configure(IAgentPlayAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (IsRunning)
        {
            throw new InvalidOperationException("Stop the agent play harness before configuring another adapter.");
        }

        if (adapter is Node node && node.GetParent() != this)
        {
            if (node.GetParent() != null)
            {
                node.Reparent(this);
            }
            else
            {
                AddChild(node);
            }
        }

        _adapter = adapter;
    }

    public override void _ExitTree()
    {
        _generation++;
        _adapter?.ReleaseInputs();
        CancelPendingSteps();
        RestoreTreePause();
    }

    /// <summary>
    /// Starts a fresh run with <paramref name="seed"/> through the adapter. The harness must be in
    /// the tree, configured with an adapter and not already running.
    /// </summary>
    public void Start(ulong seed)
    {
        if (!IsInsideTree())
        {
            throw new InvalidOperationException("Add AgentPlayHarness to the scene tree before starting a run.");
        }

        IAgentPlayAdapter adapter = _adapter
            ?? throw new InvalidOperationException("Configure AgentPlayHarness with an adapter before starting a run.");
        if (adapter.IsRunActive)
        {
            throw new InvalidOperationException("Stop the agent play harness before starting another run.");
        }

        _generation++;
        _treePausedBeforeStart = GetTree().Paused;
        _treePauseCaptured = true;
        ClearRunState();
        Seed = seed;
        Tick = 0;
        adapter.StartRun(seed);
        if (!adapter.IsRunActive)
        {
            RestoreTreePause();
            throw new InvalidOperationException("The adapter did not start an active run.");
        }

        GetTree().Paused = true;
        LatestObservation = adapter.Observe(0);
        if (RecordTrace)
        {
            _trace.Add(LatestObservation);
        }
    }

    /// <summary>
    /// Stops the active run through the adapter, releases injected inputs, cancels pending steps and
    /// restores the scene tree pause state that was active before <see cref="Start"/>.
    /// </summary>
    public void Stop()
    {
        _generation++;
        _adapter?.ReleaseInputs();
        CancelPendingSteps();
        IAgentPlayAdapter? adapter = _adapter;
        if (adapter != null && adapter.IsRunActive)
        {
            adapter.StopRun();
        }

        ClearRunState();
        RestoreTreePause();
    }

    /// <summary>Returns the latest captured observation without advancing the simulation.</summary>
    public AgentPlayObservation Observe()
    {
        return LatestObservation
            ?? throw new InvalidOperationException("Start the agent play harness before calling Observe.");
    }

    /// <summary>
    /// Advances the simulation by <paramref name="ticks"/> fixed ticks applying the same normalized
    /// action JSON on every tick; completes with the observation captured after the last tick.
    /// </summary>
    public Task<AgentPlayObservation> StepAsync(string actionJson, int ticks = 1)
    {
        RequireStartedAdapter();
        if (string.IsNullOrWhiteSpace(actionJson))
        {
            throw new ArgumentException("Action JSON must not be empty.", nameof(actionJson));
        }

        if (ticks <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(ticks), ticks, "Tick count must be positive.");
        }

        var completion = new TaskCompletionSource<AgentPlayObservation>();
        _requests.Enqueue(new StepRequest(actionJson, ticks, completion));
        return completion.Task;
    }

    /// <summary>
    /// Advances the simulation through a recorded per-tick action sequence (one normalized action
    /// JSON per fixed tick); completes with the observation captured after the last action.
    /// </summary>
    public Task<AgentPlayObservation> StepAsync(IReadOnlyList<string> actions)
    {
        RequireStartedAdapter();
        ArgumentNullException.ThrowIfNull(actions);
        if (actions.Count == 0)
        {
            throw new ArgumentException("At least one action is required.", nameof(actions));
        }

        var completion = new TaskCompletionSource<AgentPlayObservation>();
        for (int i = 0; i < actions.Count; i++)
        {
            string actionJson = actions[i];
            if (string.IsNullOrWhiteSpace(actionJson))
            {
                throw new ArgumentException($"Action {i} must not be empty.", nameof(actions));
            }

            bool isLast = i == actions.Count - 1;
            _requests.Enqueue(new StepRequest(actionJson, 1, isLast ? completion : null));
        }

        return completion.Task;
    }

    public override void _PhysicsProcess(double delta)
    {
        IAgentPlayAdapter? adapter = _adapter;
        if (adapter == null)
        {
            return;
        }

        int generation = _generation;
        if (_tickInFlight)
        {
            _tickInFlight = false;
            Tick++;
            AgentPlayObservation observation = adapter.Observe(Tick);
            LatestObservation = observation;
            if (RecordTrace)
            {
                _trace.Add(observation);
            }

            TaskCompletionSource<AgentPlayObservation>? completion = _pendingCompletion;
            _pendingCompletion = null;
            if (completion != null)
            {
                ScheduleCompletion(completion, observation);
            }

            if (adapter != _adapter || generation != _generation)
            {
                return;
            }
        }

        if (_currentRequest == null && _requests.Count > 0)
        {
            _currentRequest = _requests.Dequeue();
        }

        if (_currentRequest == null)
        {
            GetTree().Paused = true;
            adapter.ReleaseInputs();
            return;
        }

        StepRequest request = _currentRequest;
        request.RemainingTicks--;
        if (request.RemainingTicks == 0)
        {
            _pendingCompletion = request.Completion;
            _currentRequest = null;
        }

        ApplyInput(request.ActionJson);
        _tickInFlight = true;
    }

    private void ApplyInput(string actionJson)
    {
        IAgentPlayAdapter? adapter = _adapter;
        if (adapter == null)
        {
            return;
        }

        adapter.ApplyAction(actionJson);
        GetTree().Paused = !adapter.IsRunRunning;
    }

    private IAgentPlayAdapter RequireStartedAdapter()
    {
        IAgentPlayAdapter adapter = _adapter
            ?? throw new InvalidOperationException("Configure the agent play harness before stepping.");
        if (!adapter.IsRunActive)
        {
            throw new InvalidOperationException("Start the agent play harness before calling StepAsync.");
        }

        return adapter;
    }

    private void ScheduleCompletion(
        TaskCompletionSource<AgentPlayObservation> completion,
        AgentPlayObservation observation)
    {
        _scheduledCompletions.Add(completion);
        Callable.From(() => DeliverCompletion(completion, observation)).CallDeferred();
    }

    private void DeliverCompletion(
        TaskCompletionSource<AgentPlayObservation> completion,
        AgentPlayObservation observation)
    {
        if (!_scheduledCompletions.Remove(completion))
        {
            return;
        }

        completion.TrySetResult(observation);
    }

    private void CancelPendingSteps()
    {
        _requests.Clear();
        _currentRequest?.Completion?.TrySetCanceled();
        _currentRequest = null;
        _pendingCompletion?.TrySetCanceled();
        _pendingCompletion = null;
        for (int i = 0; i < _scheduledCompletions.Count; i++)
        {
            _scheduledCompletions[i].TrySetCanceled();
        }

        _scheduledCompletions.Clear();
    }

    private void ClearRunState()
    {
        _trace.Clear();
        LatestObservation = null;
        _currentRequest = null;
        _pendingCompletion = null;
        _tickInFlight = false;
    }

    private void RestoreTreePause()
    {
        if (!_treePauseCaptured)
        {
            return;
        }

        _treePauseCaptured = false;
        if (IsInsideTree())
        {
            GetTree().Paused = _treePausedBeforeStart;
        }
    }

    private sealed class StepRequest
    {
        public StepRequest(
            string actionJson,
            int remainingTicks,
            TaskCompletionSource<AgentPlayObservation>? completion)
        {
            ActionJson = actionJson;
            RemainingTicks = remainingTicks;
            Completion = completion;
        }

        public string ActionJson { get; }

        public int RemainingTicks { get; set; }

        public TaskCompletionSource<AgentPlayObservation>? Completion { get; }
    }
}
