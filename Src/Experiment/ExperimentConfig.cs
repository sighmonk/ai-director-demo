using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

/// <summary>
/// One of the four experiment arms: S static, A rule-based Director, B free LLM, C bounded LLM.
/// </summary>
public enum ExperimentArm
{
    S,
    A,
    B,
    C
}

public static class ExperimentArmExtensions
{
    public static bool IsLlm(this ExperimentArm arm) => arm is ExperimentArm.B or ExperimentArm.C;

    public static bool TryParse(string? value, out ExperimentArm arm)
    {
        arm = ExperimentArm.S;
        if (string.IsNullOrWhiteSpace(value)) return false;

        return Enum.TryParse(value.Trim(), ignoreCase: true, out arm)
            && Enum.IsDefined(typeof(ExperimentArm), arm);
    }
}

/// <summary>The single induced perturbation applied at a fixed game time.</summary>
public sealed class ExperimentPerturbationConfig
{
    public double Seconds { get; set; } = 300.0;

    /// <summary>Fraction of the player's maximum HP removed regardless of invincibility frames.</summary>
    public double HealthLossFraction { get; set; } = 0.4;

    public int HordeSize { get; set; } = 10;
}

/// <summary>LLM settings pinned for the whole experiment matrix.</summary>
public sealed class ExperimentLlmConfig
{
    public string Model { get; set; } = "deepseek-v4.1-flash";

    /// <summary>Provider-side model version, recorded with every session for reproducibility.</summary>
    public string ModelVersion { get; set; } = "";

    public double Temperature { get; set; }

    /// <summary>
    /// Completion budget. A reasoning model spends tokens on reasoning before the JSON answer, so a
    /// small budget returns empty content; 512 is the minimum accepted, 1024 leaves headroom.
    /// </summary>
    public int MaxOutputTokens { get; set; } = 1024;

    public double DecisionCadenceSeconds { get; set; } = 4.0;

    public double DecisionDeadlineSeconds { get; set; } = 0.5;

    /// <summary>Safety net for a hung provider; not one of the analysis metrics.</summary>
    public double RequestTimeoutSeconds { get; set; } = 30.0;

    public int MaxRetries { get; set; } = 2;

    public double FailedCallFlagRate { get; set; } = 0.05;

    public double InputCostPerMillionTokensUsd { get; set; }

    public double OutputCostPerMillionTokensUsd { get; set; }
}

/// <summary>
/// The tracked experiment definition: arms, bots, seeds, session length, perturbation and the
/// pinned LLM settings. It is the manifest for a run and the source of the per-session settings.
/// </summary>
public sealed class ExperimentConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public int SchemaVersion { get; set; } = 1;

    public int SessionSeconds { get; set; } = 600;

    public double AnalysisWarmupSeconds { get; set; } = 3.0;

    /// <summary>Fixed physics/process rate the runner must pass to Godot.</summary>
    public int StepHz { get; set; } = 60;

    public ExperimentPerturbationConfig Perturbation { get; set; } = new();

    public string[] Arms { get; set; } = Array.Empty<string>();

    public string[] Bots { get; set; } = Array.Empty<string>();

    public int[] Seeds { get; set; } = Array.Empty<int>();

    public ExperimentLlmConfig Llm { get; set; } = new();

    public static ExperimentConfig? Parse(string? json, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "the experiment config is empty";
            return null;
        }

        ExperimentConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<ExperimentConfig>(json, JsonOptions);
        }
        catch (JsonException exception)
        {
            error = $"invalid experiment config JSON: {exception.Message}";
            return null;
        }

        if (config == null)
        {
            error = "invalid experiment config JSON";
            return null;
        }

        config.Arms ??= Array.Empty<string>();
        config.Bots ??= Array.Empty<string>();
        config.Seeds ??= Array.Empty<int>();
        config.Perturbation ??= new ExperimentPerturbationConfig();
        config.Llm ??= new ExperimentLlmConfig();

        IReadOnlyList<string> errors = config.Validate();
        if (errors.Count > 0)
        {
            error = string.Join("; ", errors);
            return null;
        }

        return config;
    }

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();

        if (SchemaVersion != 1) errors.Add($"unsupported schemaVersion {SchemaVersion}");
        if (SessionSeconds <= 0) errors.Add("sessionSeconds must be positive");
        if (StepHz <= 0) errors.Add("stepHz must be positive");
        if (AnalysisWarmupSeconds < 0 || AnalysisWarmupSeconds >= SessionSeconds)
        {
            errors.Add("analysisWarmupSeconds must be in [0, sessionSeconds)");
        }

        if (Perturbation.Seconds <= 0 || Perturbation.Seconds >= SessionSeconds)
        {
            errors.Add("perturbation.seconds must be in (0, sessionSeconds)");
        }

        if (Perturbation.HealthLossFraction < 0 || Perturbation.HealthLossFraction > 1)
        {
            errors.Add("perturbation.healthLossFraction must be in [0, 1]");
        }

        if (Perturbation.HordeSize < 0) errors.Add("perturbation.hordeSize must not be negative");

        if (Arms.Length == 0) errors.Add("arms must list at least one arm");
        foreach (string arm in Arms)
        {
            if (!ExperimentArmExtensions.TryParse(arm, out _)) errors.Add($"unknown arm '{arm}'");
        }

        HashSet<string> distinctArms = Arms.Select(a => a?.Trim().ToUpperInvariant() ?? string.Empty).ToHashSet();
        if (distinctArms.Count != Arms.Length) errors.Add("arms must not contain duplicates");

        if (Bots.Length == 0) errors.Add("bots must list at least one bot profile");
        foreach (string bot in Bots)
        {
            if (BotSkillProfile.FromName(bot) == null) errors.Add($"unknown bot profile '{bot}'");
        }

        HashSet<string> distinctBots = Bots.Select(b => b?.Trim().ToLowerInvariant() ?? string.Empty).ToHashSet();
        if (distinctBots.Count != Bots.Length) errors.Add("bots must not contain duplicates");

        if (Seeds.Length == 0) errors.Add("seeds must list at least one seed");
        foreach (int seed in Seeds)
        {
            if (seed <= 0) errors.Add($"seed {seed} must be positive");
        }

        if (Seeds.Distinct().Count() != Seeds.Length) errors.Add("seeds must not contain duplicates");

        if (string.IsNullOrWhiteSpace(Llm.Model)) errors.Add("llm.model must be set");
        if (Llm.Temperature < 0) errors.Add("llm.temperature must not be negative");
        if (Llm.MaxOutputTokens <= 0) errors.Add("llm.maxOutputTokens must be positive");
        if (Llm.MaxOutputTokens < 512)
        {
            errors.Add("llm.maxOutputTokens must be at least 512: reasoning tokens are spent before the JSON answer");
        }
        if (Llm.DecisionCadenceSeconds <= 0) errors.Add("llm.decisionCadenceSeconds must be positive");
        if (Llm.DecisionDeadlineSeconds <= 0) errors.Add("llm.decisionDeadlineSeconds must be positive");
        if (Llm.RequestTimeoutSeconds <= 0) errors.Add("llm.requestTimeoutSeconds must be positive");
        if (Llm.MaxRetries < 0) errors.Add("llm.maxRetries must not be negative");
        if (Llm.FailedCallFlagRate < 0 || Llm.FailedCallFlagRate > 1)
        {
            errors.Add("llm.failedCallFlagRate must be in [0, 1]");
        }

        if (Llm.InputCostPerMillionTokensUsd < 0 || Llm.OutputCostPerMillionTokensUsd < 0)
        {
            errors.Add("llm token prices must not be negative");
        }

        return errors;
    }
}
