using System;
using System.Collections.Generic;
using System.Text.Json;

namespace AgentPlay.Core;

/// <summary>Validates an adapter manifest before the bridge announces readiness.</summary>
public static class AgentPlayManifestValidator
{
    public static void Validate(AgentPlayManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (manifest.ProtocolVersion != AgentPlayProtocol.CurrentVersion)
        {
            throw new FormatException(
                $"Unsupported protocolVersion {manifest.ProtocolVersion}; expected {AgentPlayProtocol.CurrentVersion}.");
        }

        if (manifest.ObservationSchemaVersion <= 0)
        {
            throw new FormatException("observationSchemaVersion must be positive.");
        }

        RequireText(manifest.Name, "Manifest name");
        RequireText(manifest.Description, "Manifest description");
        ValidateJsonObject("actionSchema", manifest.ActionSchemaJson);
        ValidateJsonObject("observationSchema", manifest.ObservationSchemaJson);

        if (manifest.Metrics == null || manifest.Policies == null || manifest.Scenarios == null)
        {
            throw new FormatException("Manifest metrics, policies and scenarios are required.");
        }

        var metricNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentPlayMetricDescriptor? metric in manifest.Metrics)
        {
            if (metric == null)
            {
                throw new FormatException("Manifest metrics must not contain null entries.");
            }

            if (string.IsNullOrWhiteSpace(metric.Name) || !IsIdentifier(metric.Name))
            {
                throw new FormatException(
                    $"Metric name '{metric.Name}' must be a non-empty identifier (letters, digits, underscore).");
            }

            if (string.Equals(metric.Name, "and", StringComparison.OrdinalIgnoreCase)
                || string.Equals(metric.Name, "or", StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException($"Metric name '{metric.Name}' is a reserved condition keyword.");
            }

            if (!metricNames.Add(metric.Name))
            {
                throw new FormatException($"Duplicate metric '{metric.Name}'.");
            }

            if (!Enum.IsDefined(metric.Kind))
            {
                throw new FormatException($"Metric '{metric.Name}' has an unknown kind.");
            }

            RequireText(metric.Description, $"Metric '{metric.Name}' description");
        }

        var policyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentPlayPolicyDescriptor? policy in manifest.Policies)
        {
            if (policy == null)
            {
                throw new FormatException("Manifest policies must not contain null entries.");
            }

            RequireText(policy.Name, "Policy name");
            RequireText(policy.Description, $"Policy '{policy.Name}' description");
            if (!policyNames.Add(policy.Name))
            {
                throw new FormatException($"Duplicate policy '{policy.Name}'.");
            }

            if (!string.IsNullOrWhiteSpace(policy.OptionsSchemaJson))
            {
                ValidateJsonObject($"policy '{policy.Name}' optionsSchema", policy.OptionsSchemaJson);
            }
        }

        if (!string.IsNullOrWhiteSpace(manifest.DefaultPolicy) && !policyNames.Contains(manifest.DefaultPolicy))
        {
            throw new FormatException(
                $"Default policy '{manifest.DefaultPolicy}' is not declared in manifest policies.");
        }

        var scenarioIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (AgentPlayScenario? scenario in manifest.Scenarios)
        {
            if (scenario == null)
            {
                throw new FormatException("Manifest scenarios must not contain null entries.");
            }

            RequireText(scenario.Id, "Scenario id");
            RequireText(scenario.Description, $"Scenario '{scenario.Id}' description");
            RequireText(scenario.Policy, $"Scenario '{scenario.Id}' policy");
            if (!scenarioIds.Add(scenario.Id))
            {
                throw new FormatException($"Duplicate scenario id '{scenario.Id}'.");
            }

            if (!policyNames.Contains(scenario.Policy))
            {
                throw new FormatException(
                    $"Scenario '{scenario.Id}' references unknown policy '{scenario.Policy}'.");
            }

            if (scenario.TimeoutMs < AgentPlayProtocol.MinRunUntilTimeoutMs
                || scenario.TimeoutMs > AgentPlayProtocol.MaxRunUntilTimeoutMs)
            {
                throw new FormatException(
                    $"Scenario '{scenario.Id}' timeoutMs must be between "
                    + $"{AgentPlayProtocol.MinRunUntilTimeoutMs} and {AgentPlayProtocol.MaxRunUntilTimeoutMs}.");
            }

            try
            {
                AgentPlayCondition.Parse(scenario.Condition, manifest.Metrics);
            }
            catch (FormatException exception)
            {
                throw new FormatException(
                    $"Scenario '{scenario.Id}' has an invalid condition: {exception.Message}",
                    exception);
            }

            if (scenario.OptionsJson != null)
            {
                ValidateJsonObject($"scenario '{scenario.Id}' options", scenario.OptionsJson);
            }
        }
    }

    private static void RequireText(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new FormatException($"{label} must be a non-empty string.");
        }
    }

    private static void ValidateJsonObject(string label, string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new FormatException($"{label} must be a JSON object.");
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException($"{label} must be a JSON object.");
            }
        }
        catch (JsonException exception)
        {
            throw new FormatException($"{label} is not valid JSON: {exception.Message}", exception);
        }
    }

    private static bool IsIdentifier(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_'))
        {
            return false;
        }

        for (int i = 1; i < name.Length; i++)
        {
            if (!(char.IsLetterOrDigit(name[i]) || name[i] == '_'))
            {
                return false;
            }
        }

        return true;
    }
}
