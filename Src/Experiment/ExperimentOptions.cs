using Godot;
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

/// <summary>
/// Command line configuration for one experiment session. The runner passes the tracked config and
/// one arm/bot/seed triple after <c>--</c>:
/// <c>godot --headless --path . --fixed-fps 60 -- --experiment-config=Experiments/experiment.json
/// --experiment-arm=A --experiment-bot=novice --experiment-seed=1 --experiment-out=...</c>.
/// </summary>
public sealed class ExperimentOptions
{
    public const string ConfigArgument = "--experiment-config";
    public const string ArmArgument = "--experiment-arm";
    public const string BotArgument = "--experiment-bot";
    public const string SeedArgument = "--experiment-seed";
    public const string OutputArgument = "--experiment-out";
    public const string SecondsArgument = "--experiment-seconds";

    private ExperimentOptions(
        ExperimentConfig config,
        string configPath,
        string configHash,
        ExperimentArm arm,
        string botName,
        int seed,
        int sessionSeconds,
        string outputPath)
    {
        Config = config;
        ConfigPath = configPath;
        ConfigSha256 = configHash;
        Arm = arm;
        BotName = botName;
        Seed = seed;
        SessionSeconds = sessionSeconds;
        OutputPath = outputPath;
    }

    public ExperimentConfig Config { get; }

    public string ConfigPath { get; }

    public string ConfigSha256 { get; }

    public ExperimentArm Arm { get; }

    public string BotName { get; }

    public int Seed { get; }

    public int SessionSeconds { get; }

    public string OutputPath { get; }

    public double WarmupSeconds => Config.AnalysisWarmupSeconds;

    public int StepHz => Config.StepHz;

    public string SessionId => $"{Arm}-{BotName}-{Seed}";

    public bool StaticArm => Arm == ExperimentArm.S;

    /// <summary>Options for the current process, or null when this is not an experiment run.</summary>
    public static ExperimentOptions? Current { get; } = Parse(OS.GetCmdlineUserArgs());

    public LlmPolicyOptions BuildLlmOptions()
    {
        ExperimentLlmConfig llm = Config.Llm;
        return new LlmPolicyOptions
        {
            Model = llm.Model,
            Temperature = llm.Temperature,
            MaxOutputTokens = llm.MaxOutputTokens,
            DecisionCadenceSeconds = llm.DecisionCadenceSeconds,
            DecisionDeadlineSeconds = llm.DecisionDeadlineSeconds,
            RequestTimeoutSeconds = llm.RequestTimeoutSeconds,
            MaxRetries = llm.MaxRetries,
            FailedCallFlagRate = llm.FailedCallFlagRate,
            InputCostPerMillionTokensUsd = llm.InputCostPerMillionTokensUsd,
            OutputCostPerMillionTokensUsd = llm.OutputCostPerMillionTokensUsd,
            TelemetryPath = OutputPath
        };
    }

    public static ExperimentOptions? Parse(string[]? arguments)
    {
        if (arguments == null) return null;

        string? configValue = null;
        string? armValue = null;
        string? botValue = null;
        string? outputValue = null;
        int seed = 0;
        int secondsOverride = 0;
        bool hasExperimentArgument = false;

        foreach (string argument in arguments)
        {
            if (argument.StartsWith("--experiment", StringComparison.OrdinalIgnoreCase))
            {
                hasExperimentArgument = true;
            }

            if (TryReadValue(argument, ConfigArgument, out string parsedConfig)) configValue = parsedConfig;
            else if (TryReadValue(argument, ArmArgument, out string parsedArm)) armValue = parsedArm;
            else if (TryReadValue(argument, BotArgument, out string parsedBot)) botValue = parsedBot;
            else if (TryReadValue(argument, SeedArgument, out string parsedSeed) && int.TryParse(parsedSeed, out int parsedSeedValue)) seed = parsedSeedValue;
            else if (TryReadValue(argument, SecondsArgument, out string parsedSeconds) && int.TryParse(parsedSeconds, out int parsedSecondsValue)) secondsOverride = parsedSecondsValue;
            else if (TryReadValue(argument, OutputArgument, out string parsedOutput)) outputValue = parsedOutput;
        }

        if (!hasExperimentArgument) return null;

        if (string.IsNullOrWhiteSpace(configValue))
        {
            GD.PrintErr($"[Experiment] {ConfigArgument} is required.");
            return null;
        }

        string configPath = ResolvePath(configValue!);
        string json;
        try
        {
            json = File.ReadAllText(configPath);
        }
        catch (Exception exception)
        {
            GD.PrintErr($"[Experiment] Cannot read config '{configPath}': {exception.Message}");
            return null;
        }

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);
        if (config == null)
        {
            GD.PrintErr($"[Experiment] Invalid config '{configPath}': {error}");
            return null;
        }

        if (!ExperimentArmExtensions.TryParse(armValue, out ExperimentArm arm))
        {
            GD.PrintErr($"[Experiment] {ArmArgument} must be one of S, A, B, C.");
            return null;
        }

        string botName = (botValue ?? string.Empty).Trim().ToLowerInvariant();
        if (BotSkillProfile.FromName(botName) == null)
        {
            GD.PrintErr($"[Experiment] {BotArgument} must be a known bot profile.");
            return null;
        }

        if (!Array.Exists(config.Arms, value => string.Equals(value?.Trim(), arm.ToString(), StringComparison.OrdinalIgnoreCase)))
        {
            GD.PrintErr($"[Experiment] Arm {arm} is not listed in the config.");
            return null;
        }

        if (!Array.Exists(config.Bots, value => string.Equals(value?.Trim(), botName, StringComparison.OrdinalIgnoreCase)))
        {
            GD.PrintErr($"[Experiment] Bot '{botName}' is not listed in the config.");
            return null;
        }

        if (seed <= 0 || Array.IndexOf(config.Seeds, seed) < 0)
        {
            GD.PrintErr($"[Experiment] Seed {seed} is not listed in the config.");
            return null;
        }

        int sessionSeconds = secondsOverride > 0 ? secondsOverride : config.SessionSeconds;
        if (sessionSeconds <= config.AnalysisWarmupSeconds)
        {
            GD.PrintErr($"[Experiment] Session length {sessionSeconds}s must exceed the warmup of {config.AnalysisWarmupSeconds}s.");
            return null;
        }

        string outputPath = string.IsNullOrWhiteSpace(outputValue)
            ? ResolvePath($"res://TestResults/experiment/{arm}/{botName}/{seed}.jsonl")
            : ResolvePath(outputValue!);

        return new ExperimentOptions(
            config,
            configPath,
            Hash(json),
            arm,
            botName,
            seed,
            sessionSeconds,
            outputPath);
    }

    private static string ResolvePath(string path)
    {
        return Path.IsPathRooted(path) ? path : ProjectSettings.GlobalizePath(path);
    }

    private static string Hash(string json)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool TryReadValue(string argument, string name, out string value)
    {
        value = string.Empty;
        if (!argument.StartsWith(name, StringComparison.OrdinalIgnoreCase)) return false;

        int separator = argument.IndexOf('=');
        if (separator < 0 || separator == argument.Length - 1) return false;

        value = argument[(separator + 1)..];
        return value.Length > 0;
    }
}
