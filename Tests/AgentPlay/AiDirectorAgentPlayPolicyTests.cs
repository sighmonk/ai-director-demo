using AgentPlay.Core;
using GdUnit4;
using static GdUnit4.Assertions;
using System;
using System.Globalization;

namespace ProjectKitchen.Tests.AgentPlay;

/// <summary>
/// Adapter policies, option validation and manifest consistency for godot-agent-play.
/// </summary>
[TestSuite]
public partial class AiDirectorAgentPlayPolicyTests
{
    private static AgentPlayObservation Observation(long tick, double playerX, double playerY, params (double X, double Y)[] enemies)
    {
        string enemyJson = "";
        for (int i = 0; i < enemies.Length; i++)
        {
            if (i > 0)
            {
                enemyJson += ",";
            }

            enemyJson += string.Create(
                CultureInfo.InvariantCulture,
                $"{{\"x\":{enemies[i].X},\"y\":{enemies[i].Y},\"health\":100,\"maxHealth\":100}}");
        }

        string json = string.Create(
            CultureInfo.InvariantCulture,
            $"{{\"schemaVersion\":1,\"tick\":{tick},\"seed\":111111,\"state\":\"Running\",\"time\":1,\"sessionDuration\":120,\"kills\":0,\"damageTaken\":0,\"shotsFired\":0,\"shotsHit\":0,\"health\":100,\"maxHealth\":100,\"player\":{{\"x\":{playerX},\"y\":{playerY}}},\"aim\":{{\"x\":1,\"y\":0}},\"enemies\":[{enemyJson}],\"healthPacks\":0,\"director\":{{\"state\":\"Maintain\",\"ratio\":1,\"benefitPoints\":0,\"negativePoints\":0}}}}");
        return new AgentPlayObservation(json);
    }

    private static void AssertFormatError(string policy, string? optionsJson, string expectedFragment)
    {
        try
        {
            AiDirectorAgentPlayPolicy.Create(policy, optionsJson);
            AssertBool(false).IsTrue();
        }
        catch (FormatException exception)
        {
            AssertBool(exception.Message.Contains(expectedFragment)).IsTrue();
        }
    }

    [TestCase]
    public void IdlePolicy_ReturnsCanonicalIdleAction()
    {
        IAgentPlayPolicy policy = AiDirectorAgentPlayPolicy.Create("idle", null);
        AgentPlayObservation observation = Observation(12, 0, 0, (50, 0));
        AssertString(policy.Decide(observation)).IsEqual(AgentPlayActionJson.IdleJson);
        AssertString(AiDirectorAgentPlayPolicy.Create("idle", "{}").Decide(observation)).IsEqual(AgentPlayActionJson.IdleJson);
        AssertFormatError("idle", "{\"stopDistance\":10}", "Unknown idle option 'stopDistance'");
        AssertFormatError("idle", "[]", "Policy options must be a JSON object");
    }

    [TestCase]
    public void ChaseShoot_ChoosesNearestEnemyAimsAndFiresOnInterval()
    {
        IAgentPlayPolicy policy = AiDirectorAgentPlayPolicy.Create("chase_shoot", null);
        AgentPlayObservation near = Observation(12, 0, 0, (100, 0), (30, 40));
        AgentPlayAction action = AgentPlayActionJson.Parse(policy.Decide(near));
        AssertFloat((float)action.MoveX).IsEqual(0f);
        AssertFloat((float)action.MoveY).IsEqual(0f);
        AssertFloat((float)action.AimX).IsEqual(0.6f);
        AssertFloat((float)action.AimY).IsEqual(0.8f);
        AssertBool(action.Shoot).IsTrue();

        AgentPlayObservation far = Observation(11, 0, 0, (300, 400));
        AgentPlayAction farAction = AgentPlayActionJson.Parse(policy.Decide(far));
        AssertFloat((float)farAction.MoveX).IsEqual(0.6f);
        AssertFloat((float)farAction.MoveY).IsEqual(0.8f);
        AssertFloat((float)farAction.AimX).IsEqual(0.6f);
        AssertFloat((float)farAction.AimY).IsEqual(0.8f);
        AssertBool(farAction.Shoot).IsFalse();
    }

    [TestCase]
    public void ChaseShoot_WithoutEnemiesStaysIdle()
    {
        IAgentPlayPolicy policy = AiDirectorAgentPlayPolicy.Create("chase_shoot", null);
        AssertString(policy.Decide(Observation(0, 10, 20))).IsEqual(AgentPlayActionJson.IdleJson);
    }

    [TestCase]
    public void ChaseShoot_RespectsConfiguredOptions()
    {
        IAgentPlayPolicy policy = AiDirectorAgentPlayPolicy.Create(
            "chase_shoot",
            "{\"stopDistance\":200,\"shootRange\":250,\"fireIntervalTicks\":5}");
        AgentPlayAction stopped = AgentPlayActionJson.Parse(policy.Decide(Observation(5, 0, 0, (100, 0))));
        AssertFloat((float)stopped.MoveX).IsEqual(0f);
        AssertFloat((float)stopped.AimX).IsEqual(1f);
        AssertBool(stopped.Shoot).IsTrue();

        AgentPlayAction outOfRange = AgentPlayActionJson.Parse(policy.Decide(Observation(5, 0, 0, (300, 0))));
        AssertFloat((float)outOfRange.MoveX).IsEqual(1f);
        AssertBool(outOfRange.Shoot).IsFalse();

        AgentPlayAction offInterval = AgentPlayActionJson.Parse(policy.Decide(Observation(4, 0, 0, (100, 0))));
        AssertBool(offInterval.Shoot).IsFalse();
    }

    [TestCase]
    public void ChaseShoot_RejectsInvalidOptions()
    {
        AssertFormatError("chase_shoot", "not json", "not valid JSON");
        AssertFormatError("chase_shoot", "[]", "Policy options must be a JSON object");
        AssertFormatError("chase_shoot", "{\"bogus\":1}", "Unknown chase_shoot option 'bogus'");
        AssertFormatError("chase_shoot", "{\"stopDistance\":-1}", "'stopDistance'");
        AssertFormatError("chase_shoot", "{\"stopDistance\":601}", "'stopDistance'");
        AssertFormatError("chase_shoot", "{\"shootRange\":801}", "'shootRange'");
        AssertFormatError("chase_shoot", "{\"fireIntervalTicks\":0}", "'fireIntervalTicks'");
        AssertFormatError("chase_shoot", "{\"fireIntervalTicks\":1.5}", "must be an integer");
        AssertFormatError("chase_shoot", "{\"stopDistance\":10,\"stopDistance\":20}", "Duplicate chase_shoot option 'stopDistance'");
    }

    [TestCase]
    public void Create_RejectsUnknownPolicy()
    {
        try
        {
            AiDirectorAgentPlayPolicy.Create("nope", null);
            AssertBool(false).IsTrue();
        }
        catch (ArgumentException exception)
        {
            AssertBool(exception.Message.Contains("Unknown policy 'nope'")).IsTrue();
        }
    }

    [TestCase]
    public void Manifest_IsValidAndScenariosUseDeclaredPoliciesAndMetrics()
    {
        AgentPlayManifest manifest = AiDirectorAgentPlayManifest.Current;
        AgentPlayManifestValidator.Validate(manifest);
        AssertString(manifest.Name).IsEqual("ai-director-demo");
        AssertString(manifest.DefaultPolicy).IsEqual("chase_shoot");

        foreach (AgentPlayPolicyDescriptor policy in manifest.Policies)
        {
            AssertObject(AiDirectorAgentPlayPolicy.Create(policy.Name, null)).IsNotNull();
        }

        foreach (AgentPlayScenario scenario in manifest.Scenarios)
        {
            AssertObject(AiDirectorAgentPlayPolicy.Create(scenario.Policy, scenario.OptionsJson)).IsNotNull();
            AssertObject(AgentPlayCondition.Parse(scenario.Condition, manifest.Metrics)).IsNotNull();
            AssertBool(scenario.Seed > 0).IsTrue();
            AssertBool(scenario.TimeoutMs > 0).IsTrue();
        }

        AssertInt(manifest.Metrics.Count).IsEqual(16);
    }
}
