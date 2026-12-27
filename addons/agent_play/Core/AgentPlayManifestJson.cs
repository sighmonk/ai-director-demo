using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace AgentPlay.Core;

/// <summary>Canonical manifest JSON for the bridge handshake and MCP tool schemas.</summary>
public static class AgentPlayManifestJson
{
    public static string Serialize(AgentPlayManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("protocolVersion", manifest.ProtocolVersion);
            writer.WriteString("name", manifest.Name);
            writer.WriteString("description", manifest.Description);
            writer.WriteNumber("observationSchemaVersion", manifest.ObservationSchemaVersion);
            if (string.IsNullOrWhiteSpace(manifest.DefaultPolicy))
            {
                writer.WriteNull("defaultPolicy");
            }
            else
            {
                writer.WriteString("defaultPolicy", manifest.DefaultPolicy);
            }

            WriteRawProperty(writer, "actionSchema", manifest.ActionSchemaJson);
            WriteRawProperty(writer, "observationSchema", manifest.ObservationSchemaJson);
            writer.WriteStartArray("metrics");
            for (int i = 0; i < manifest.Metrics.Count; i++)
            {
                AgentPlayMetricDescriptor metric = manifest.Metrics[i];
                writer.WriteStartObject();
                writer.WriteString("name", metric.Name);
                writer.WriteString("kind", metric.Kind == AgentPlayMetricKind.Text ? "text" : "number");
                writer.WriteString("description", metric.Description);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartArray("policies");
            for (int i = 0; i < manifest.Policies.Count; i++)
            {
                AgentPlayPolicyDescriptor policy = manifest.Policies[i];
                writer.WriteStartObject();
                writer.WriteString("name", policy.Name);
                writer.WriteString("description", policy.Description);
                if (!string.IsNullOrWhiteSpace(policy.OptionsSchemaJson))
                {
                    WriteRawProperty(writer, "optionsSchema", policy.OptionsSchemaJson);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WritePropertyName("scenarios");
            WriteScenariosArray(writer, manifest.Scenarios);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static string SerializeScenarios(IReadOnlyList<AgentPlayScenario> scenarios)
    {
        ArgumentNullException.ThrowIfNull(scenarios);
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            WriteScenariosArray(writer, scenarios);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteScenariosArray(Utf8JsonWriter writer, IReadOnlyList<AgentPlayScenario> scenarios)
    {
        writer.WriteStartArray();
        for (int i = 0; i < scenarios.Count; i++)
        {
            AgentPlayScenario scenario = scenarios[i];
            writer.WriteStartObject();
            writer.WriteString("id", scenario.Id);
            writer.WriteString("description", scenario.Description);
            writer.WriteNumber("seed", scenario.Seed);
            writer.WriteString("policy", scenario.Policy);
            writer.WriteString("condition", scenario.Condition);
            writer.WriteNumber("timeoutMs", scenario.TimeoutMs);
            if (scenario.OptionsJson != null)
            {
                WriteRawProperty(writer, "options", scenario.OptionsJson);
            }

            writer.WriteEndObject();
        }

        writer.WriteEndArray();
    }

    private static void WriteRawProperty(Utf8JsonWriter writer, string name, string json)
    {
        writer.WritePropertyName(name);
        using JsonDocument document = JsonDocument.Parse(json);
        document.RootElement.WriteTo(writer);
    }
}
