namespace AgentPlay.Core;

/// <summary>
/// Game-owned boundary for the generic headless agent play harness. The adapter starts and stops a
/// seeded run, maps normalized action JSON to gameplay input for one fixed tick, captures canonical
/// observation JSON with condition metrics, and resolves host policies. It owns all game rules;
/// the harness, bridge, condition parser and replay format stay generic.
/// </summary>
public interface IAgentPlayAdapter
{
    AgentPlayManifest Manifest { get; }

    bool IsRunActive { get; }

    /// <summary>True while the run accepts gameplay ticks (for example state <c>Running</c>).</summary>
    bool IsRunRunning { get; }

    void StartRun(ulong seed);

    void StopRun();

    /// <summary>Release injected input actions between steps and on stop; must be idempotent.</summary>
    void ReleaseInputs();

    /// <summary>
    /// Validate and canonicalize one action JSON object. Throws <see cref="FormatException"/> or
    /// <see cref="ArgumentException"/> with a user-facing message when the action is invalid.
    /// </summary>
    string NormalizeAction(string actionJson);

    /// <summary>Apply one normalized action for the current fixed simulation tick.</summary>
    void ApplyAction(string normalizedActionJson);

    /// <summary>Capture the current state as canonical observation JSON plus condition metrics.</summary>
    AgentPlayObservation Observe(long tick);

    /// <summary>Create a named policy with optional raw JSON options (an object, or null).</summary>
    IAgentPlayPolicy CreatePolicy(string name, string? optionsJson);
}

/// <summary>Deterministic policy mapping the latest observation to the next action JSON object.</summary>
public interface IAgentPlayPolicy
{
    string Decide(AgentPlayObservation observation);
}
