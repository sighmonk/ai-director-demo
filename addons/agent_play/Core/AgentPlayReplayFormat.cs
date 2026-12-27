using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace AgentPlay.Core;

/// <summary>
/// Parsed deterministic replay: the run seed, canonical per-tick action JSON objects and the
/// canonical observation JSON objects recorded for ticks 0 through <c>Inputs.Count</c>.
/// </summary>
public sealed record AgentPlayReplay(
    ulong Seed,
    IReadOnlyList<string> Inputs,
    IReadOnlyList<string> Observations)
{
    public int Ticks => Inputs.Count;
}

/// <summary>
/// Canonical JSON replay format shared by the bridge and the MCP server. A replay stores the seed,
/// one normalized action JSON object per tick and the raw observation JSON objects for tick 0 plus
/// every tick, so replay verification can replay the actions and compare every observation
/// byte-for-byte.
/// </summary>
public static class AgentPlayReplayFormat
{
    public const int CurrentSchemaVersion = 1;
    public const int MaxTicks = AgentPlayProtocol.MaxReplayTicks;

    public static string Build(ulong seed, IReadOnlyList<string> inputs, IReadOnlyList<string> observations)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(observations);
        if (inputs.Count > MaxTicks)
        {
            throw new ArgumentOutOfRangeException(
                nameof(inputs),
                inputs.Count,
                $"A replay can contain at most {MaxTicks} ticks.");
        }

        if (observations.Count != inputs.Count + 1)
        {
            throw new ArgumentException(
                $"A replay requires one observation per tick plus tick 0 ({inputs.Count + 1}); "
                + $"got {observations.Count}.",
                nameof(observations));
        }

        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", CurrentSchemaVersion);
            writer.WriteNumber("seed", seed);
            writer.WriteNumber("ticks", inputs.Count);
            writer.WriteStartArray("inputs");
            for (int i = 0; i < inputs.Count; i++)
            {
                WriteObject(writer, inputs[i], $"Input {i}");
            }

            writer.WriteEndArray();
            writer.WriteStartArray("observations");
            for (int i = 0; i < observations.Count; i++)
            {
                WriteObject(writer, observations[i], $"Observation {i}");
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    public static AgentPlayReplay Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FormatException("Replay is empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Replay is not valid JSON: " + exception.Message, exception);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Replay must be a JSON object.");
            }

            int schemaVersion = RequireInt(root, "schemaVersion");
            if (schemaVersion != CurrentSchemaVersion)
            {
                throw new FormatException(
                    $"Unsupported replay schemaVersion {schemaVersion}; expected {CurrentSchemaVersion}.");
            }

            ulong seed = RequireSeed(root);
            JsonElement inputsElement = RequireArray(root, "inputs");
            JsonElement observationsElement = RequireArray(root, "observations");
            int inputCount = inputsElement.GetArrayLength();
            int observationCount = observationsElement.GetArrayLength();
            if (inputCount > MaxTicks)
            {
                throw new FormatException(
                    $"Replay has {inputCount} inputs; at most {MaxTicks} are supported.");
            }

            if (observationCount != inputCount + 1)
            {
                throw new FormatException(
                    $"Replay has {inputCount} inputs and {observationCount} observations; "
                    + $"expected {inputCount + 1} observations.");
            }

            int ticks = RequireInt(root, "ticks");
            if (ticks != inputCount)
            {
                throw new FormatException("Replay 'ticks' must equal the number of inputs.");
            }

            var inputs = new List<string>(inputCount);
            foreach (JsonElement item in inputsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("Replay inputs must be JSON objects.");
                }

                inputs.Add(item.GetRawText());
            }

            var observations = new List<string>(observationCount);
            foreach (JsonElement item in observationsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new FormatException("Replay observations must be JSON objects.");
                }

                observations.Add(item.GetRawText());
            }

            return new AgentPlayReplay(seed, inputs, observations);
        }
    }

    private static void WriteObject(Utf8JsonWriter writer, string json, string label)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException($"{label} must be a non-empty JSON object.", nameof(json));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new ArgumentException($"{label} is not valid JSON: {exception.Message}", nameof(json), exception);
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException($"{label} must be a JSON object.", nameof(json));
            }
        }

        writer.WriteRawValue(json, skipInputValidation: false);
    }

    private static int RequireInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetInt32(out int result))
        {
            throw new FormatException($"Replay requires an integer '{name}'.");
        }

        return result;
    }

    private static ulong RequireSeed(JsonElement root)
    {
        if (!root.TryGetProperty("seed", out JsonElement value)
            || value.ValueKind != JsonValueKind.Number
            || !value.TryGetUInt64(out ulong seed))
        {
            throw new FormatException("Replay requires a non-negative integer 'seed'.");
        }

        return seed;
    }

    private static JsonElement RequireArray(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Array)
        {
            throw new FormatException($"Replay requires a '{name}' array.");
        }

        return value;
    }
}
