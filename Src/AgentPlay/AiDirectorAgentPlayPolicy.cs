using System;
using System.Globalization;
using System.Text.Json;
using AgentPlay.Core;

/// <summary>Resolves the AI Director Demo policies declared in the agent play manifest.</summary>
public static class AiDirectorAgentPlayPolicy
{
    public const string ChaseShoot = "chase_shoot";
    public const string Idle = "idle";

    public static IAgentPlayPolicy Create(string name, string? optionsJson)
    {
        if (string.Equals(name, ChaseShoot, StringComparison.OrdinalIgnoreCase))
        {
            return ChaseShootPolicy.Parse(optionsJson);
        }

        if (string.Equals(name, Idle, StringComparison.OrdinalIgnoreCase))
        {
            ValidateNoOptions(Idle, optionsJson);
            return new IdlePolicy();
        }

        throw new ArgumentException($"Unknown policy '{name}'. Available policies: {ChaseShoot}, {Idle}.");
    }

    private static void ValidateNoOptions(string policy, string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(optionsJson))
        {
            return;
        }

        using JsonDocument document = ParseOptionsDocument(optionsJson);
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new FormatException("Policy options must be a JSON object.");
        }

        foreach (JsonProperty property in root.EnumerateObject())
        {
            throw new FormatException($"Unknown {policy} option '{property.Name}'.");
        }
    }

    private static JsonDocument ParseOptionsDocument(string optionsJson)
    {
        try
        {
            return JsonDocument.Parse(optionsJson);
        }
        catch (JsonException exception)
        {
            throw new FormatException("Policy options are not valid JSON: " + exception.Message, exception);
        }
    }

    private static double ReadNumber(JsonElement value, string option, double min, double max)
    {
        if (value.ValueKind != JsonValueKind.Number
            || !value.TryGetDouble(out double number)
            || !double.IsFinite(number))
        {
            throw new FormatException($"'{option}' must be a finite number.");
        }

        if (number < min || number > max)
        {
            throw new FormatException(
                $"'{option}' must be between {min.ToString(CultureInfo.InvariantCulture)} and "
                + $"{max.ToString(CultureInfo.InvariantCulture)}.");
        }

        return number;
    }

    private static int ReadInteger(JsonElement value, string option, int min, int max)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int number))
        {
            throw new FormatException($"'{option}' must be an integer.");
        }

        if (number < min || number > max)
        {
            throw new FormatException($"'{option}' must be between {min} and {max}.");
        }

        return number;
    }

    private sealed class IdlePolicy : IAgentPlayPolicy
    {
        public string Decide(AgentPlayObservation observation) => AgentPlayActionJson.IdleJson;
    }

    private sealed class ChaseShootPolicy : IAgentPlayPolicy
    {
        public const double DefaultStopDistance = 80.0;
        public const double DefaultShootRange = 350.0;
        public const int DefaultFireIntervalTicks = 12;
        public const double MaxStopDistance = 600.0;
        public const double MaxShootRange = 800.0;
        public const int MaxFireIntervalTicks = 120;

        private readonly double _stopDistance;
        private readonly double _shootRange;
        private readonly int _fireIntervalTicks;

        private ChaseShootPolicy(double stopDistance, double shootRange, int fireIntervalTicks)
        {
            _stopDistance = stopDistance;
            _shootRange = shootRange;
            _fireIntervalTicks = fireIntervalTicks;
        }

        public static ChaseShootPolicy Parse(string? optionsJson)
        {
            double stopDistance = DefaultStopDistance;
            double shootRange = DefaultShootRange;
            int fireIntervalTicks = DefaultFireIntervalTicks;
            if (string.IsNullOrWhiteSpace(optionsJson))
            {
                return new ChaseShootPolicy(stopDistance, shootRange, fireIntervalTicks);
            }

            using JsonDocument document = ParseOptionsDocument(optionsJson);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("Policy options must be a JSON object.");
            }

            bool sawStopDistance = false;
            bool sawShootRange = false;
            bool sawFireInterval = false;
            foreach (JsonProperty property in root.EnumerateObject())
            {
                switch (property.Name)
                {
                    case "stopDistance":
                        if (sawStopDistance) throw new FormatException("Duplicate chase_shoot option 'stopDistance'.");
                        sawStopDistance = true;
                        stopDistance = ReadNumber(property.Value, "stopDistance", 0.0, MaxStopDistance);
                        break;
                    case "shootRange":
                        if (sawShootRange) throw new FormatException("Duplicate chase_shoot option 'shootRange'.");
                        sawShootRange = true;
                        shootRange = ReadNumber(property.Value, "shootRange", 0.0, MaxShootRange);
                        break;
                    case "fireIntervalTicks":
                        if (sawFireInterval) throw new FormatException("Duplicate chase_shoot option 'fireIntervalTicks'.");
                        sawFireInterval = true;
                        fireIntervalTicks = ReadInteger(property.Value, "fireIntervalTicks", 1, MaxFireIntervalTicks);
                        break;
                    default:
                        throw new FormatException($"Unknown chase_shoot option '{property.Name}'.");
                }
            }

            return new ChaseShootPolicy(stopDistance, shootRange, fireIntervalTicks);
        }

        public string Decide(AgentPlayObservation observation)
        {
            using JsonDocument document = JsonDocument.Parse(observation.Json);
            JsonElement root = document.RootElement;
            long tick = root.GetProperty("tick").GetInt64();
            JsonElement player = root.GetProperty("player");
            double playerX = player.GetProperty("x").GetDouble();
            double playerY = player.GetProperty("y").GetDouble();

            bool found = false;
            double targetX = 0.0;
            double targetY = 0.0;
            double bestDistanceSquared = double.MaxValue;
            foreach (JsonElement enemy in root.GetProperty("enemies").EnumerateArray())
            {
                double x = enemy.GetProperty("x").GetDouble();
                double y = enemy.GetProperty("y").GetDouble();
                double dx = x - playerX;
                double dy = y - playerY;
                double distanceSquared = (dx * dx) + (dy * dy);
                if (distanceSquared >= bestDistanceSquared)
                {
                    continue;
                }

                bestDistanceSquared = distanceSquared;
                targetX = x;
                targetY = y;
                found = true;
            }

            if (!found)
            {
                return AgentPlayActionJson.IdleJson;
            }

            double distance = Math.Sqrt(bestDistanceSquared);
            if (distance <= 1e-6)
            {
                return AgentPlayActionJson.IdleJson;
            }

            double directionX = (targetX - playerX) / distance;
            double directionY = (targetY - playerY) / distance;
            double moveX = distance > _stopDistance ? directionX : 0.0;
            double moveY = distance > _stopDistance ? directionY : 0.0;
            bool shoot = distance <= _shootRange && (tick % _fireIntervalTicks) == 0;
            return AgentPlayActionJson.Format(new AgentPlayAction(moveX, moveY, directionX, directionY, shoot));
        }
    }
}
