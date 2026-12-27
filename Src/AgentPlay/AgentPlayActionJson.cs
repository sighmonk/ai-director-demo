using System;
using System.Buffers;
using System.Text;
using System.Text.Json;

/// <summary>
/// One agent action for a physics tick: movement stick, aim direction and a shoot request.
/// Aim values of zero keep the previous aim direction.
/// </summary>
public readonly record struct AgentPlayAction(double MoveX, double MoveY, double AimX, double AimY, bool Shoot);

/// <summary>Validation and canonical JSON formatting for agent actions (pure, no Godot types).</summary>
public static class AgentPlayActionJson
{
    public const string IdleJson = "{\"moveX\":0,\"moveY\":0,\"aimX\":0,\"aimY\":0,\"shoot\":false}";

    public static string Normalize(string actionJson)
    {
        if (string.IsNullOrWhiteSpace(actionJson))
        {
            throw new FormatException("Action must be a JSON object.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(actionJson);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Action is not valid JSON: " + exception.Message, exception);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Action must be a JSON object.");
            }

            double moveX = 0;
            double moveY = 0;
            double aimX = 0;
            double aimY = 0;
            bool shoot = false;
            bool sawMoveX = false;
            bool sawMoveY = false;
            bool sawAimX = false;
            bool sawAimY = false;
            bool sawShoot = false;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "moveX":
                        if (sawMoveX) throw new FormatException("Duplicate action field 'moveX'.");
                        sawMoveX = true;
                        moveX = ReadBoundedNumber(property.Value, "moveX");
                        break;
                    case "moveY":
                        if (sawMoveY) throw new FormatException("Duplicate action field 'moveY'.");
                        sawMoveY = true;
                        moveY = ReadBoundedNumber(property.Value, "moveY");
                        break;
                    case "aimX":
                        if (sawAimX) throw new FormatException("Duplicate action field 'aimX'.");
                        sawAimX = true;
                        aimX = ReadBoundedNumber(property.Value, "aimX");
                        break;
                    case "aimY":
                        if (sawAimY) throw new FormatException("Duplicate action field 'aimY'.");
                        sawAimY = true;
                        aimY = ReadBoundedNumber(property.Value, "aimY");
                        break;
                    case "shoot":
                        if (sawShoot) throw new FormatException("Duplicate action field 'shoot'.");
                        sawShoot = true;
                        shoot = ReadBoolean(property.Value, "shoot");
                        break;
                    default:
                        throw new FormatException($"Unknown action field '{property.Name}'.");
                }
            }

            return Format(new AgentPlayAction(moveX, moveY, aimX, aimY, shoot));
        }
    }

    public static AgentPlayAction Parse(string normalizedActionJson)
    {
        using JsonDocument document = JsonDocument.Parse(normalizedActionJson);
        JsonElement root = document.RootElement;
        return new AgentPlayAction(
            root.GetProperty("moveX").GetDouble(),
            root.GetProperty("moveY").GetDouble(),
            root.GetProperty("aimX").GetDouble(),
            root.GetProperty("aimY").GetDouble(),
            root.GetProperty("shoot").GetBoolean());
    }

    public static string Format(AgentPlayAction action)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("moveX", NormalizeNumber(action.MoveX));
            writer.WriteNumber("moveY", NormalizeNumber(action.MoveY));
            writer.WriteNumber("aimX", NormalizeNumber(action.AimX));
            writer.WriteNumber("aimY", NormalizeNumber(action.AimY));
            writer.WriteBoolean("shoot", action.Shoot);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static double ReadBoundedNumber(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out double number)
            || !double.IsFinite(number))
        {
            throw new FormatException($"Action field '{name}' must be a finite number.");
        }

        if (number < -1.0 || number > 1.0)
        {
            throw new FormatException($"Action field '{name}' must be between -1 and 1.");
        }

        return number;
    }

    private static bool ReadBoolean(JsonElement value, string name)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new FormatException($"Action field '{name}' must be a boolean."),
        };
    }

    private static double NormalizeNumber(double value)
    {
        double rounded = Math.Round(value, 6);
        return rounded == 0.0 ? 0.0 : rounded;
    }
}
