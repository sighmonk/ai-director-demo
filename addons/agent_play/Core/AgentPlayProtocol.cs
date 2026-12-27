namespace AgentPlay.Core;

/// <summary>Shared protocol limits and version constants for the agent play tooling.</summary>
public static class AgentPlayProtocol
{
    public const int CurrentVersion = 1;
    public const string LinePrefix = "@agent-play ";
    public const int MaxStepTicks = 1200;
    public const int DefaultRunUntilTimeoutMs = 10000;
    public const int MinRunUntilTimeoutMs = 100;
    public const int MaxRunUntilTimeoutMs = 60000;
    public const int MaxReplayTicks = 7200;
}
