using System.Collections.Generic;

namespace AgentPlay.Core;

public enum AgentPlayMetricKind
{
    Number,
    Text,
}

public sealed record AgentPlayMetricDescriptor(string Name, AgentPlayMetricKind Kind, string Description);

public sealed record AgentPlayPolicyDescriptor(
    string Name,
    string Description,
    string? OptionsSchemaJson = null);

public sealed record AgentPlayScenario(
    string Id,
    string Description,
    ulong Seed,
    string Policy,
    string Condition,
    int TimeoutMs,
    string? OptionsJson = null);

/// <summary>
/// Adapter-owned capability description consumed by the bridge, the MCP server and the condition
/// parser: action and observation schemas, condition metrics, policies and deterministic scenarios.
/// JSON schema and options fields hold raw JSON objects so they stay valid independent of any
/// <see cref="System.Text.Json.JsonDocument"/> lifetime.
/// </summary>
public sealed class AgentPlayManifest
{
    public AgentPlayManifest(
        string name,
        string description,
        string actionSchemaJson,
        IReadOnlyList<AgentPlayMetricDescriptor> metrics,
        IReadOnlyList<AgentPlayPolicyDescriptor> policies,
        IReadOnlyList<AgentPlayScenario> scenarios,
        string? defaultPolicy = null,
        string observationSchemaJson = "{}",
        int protocolVersion = AgentPlayProtocol.CurrentVersion,
        int observationSchemaVersion = 1)
    {
        Name = name;
        Description = description;
        ActionSchemaJson = actionSchemaJson;
        ObservationSchemaJson = observationSchemaJson;
        Metrics = metrics;
        Policies = policies;
        Scenarios = scenarios;
        DefaultPolicy = defaultPolicy;
        ProtocolVersion = protocolVersion;
        ObservationSchemaVersion = observationSchemaVersion;
    }

    public string Name { get; }

    public string Description { get; }

    public int ProtocolVersion { get; }

    public int ObservationSchemaVersion { get; }

    public string ActionSchemaJson { get; }

    public string ObservationSchemaJson { get; }

    public string? DefaultPolicy { get; }

    public IReadOnlyList<AgentPlayMetricDescriptor> Metrics { get; }

    public IReadOnlyList<AgentPlayPolicyDescriptor> Policies { get; }

    public IReadOnlyList<AgentPlayScenario> Scenarios { get; }
}
