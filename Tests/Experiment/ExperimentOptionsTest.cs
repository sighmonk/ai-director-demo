using GdUnit4;
using static GdUnit4.Assertions;
using System;
using System.IO;

namespace ProjectKitchen.Tests.Experiment;

/// <summary>
/// One experiment process receives the config path and one arm/bot/seed triple.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class ExperimentOptionsTest
{
    private string _directory = "";
    private string _configPath = "";
    private string _outputPath = "";

    [BeforeTest]
    public void Setup()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"experiment-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _configPath = Path.Combine(_directory, "experiment.json");
        _outputPath = Path.Combine(_directory, "session.jsonl");
        File.WriteAllText(_configPath, """
            {
              "schemaVersion": 1,
              "sessionSeconds": 600,
              "analysisWarmupSeconds": 3,
              "stepHz": 60,
              "perturbation": { "seconds": 300, "healthLossFraction": 0.4, "hordeSize": 10 },
              "arms": ["S", "A", "B", "C"],
              "bots": ["novice", "average", "expert", "sandbagger"],
              "seeds": [1, 2, 3],
              "llm": {
                "model": "deepseek-flash",
                "modelVersion": "DeepSeek-V4.1-Flash-1017",
                "temperature": 0,
                "maxOutputTokens": 1024,
                "decisionCadenceSeconds": 4,
                "decisionDeadlineSeconds": 0.5,
                "maxRetries": 2,
                "failedCallFlagRate": 0.05,
                "inputCostPerMillionTokensUsd": 0.3,
                "outputCostPerMillionTokensUsd": 1.2
              }
            }
            """);
    }

    [AfterTest]
    public void Teardown()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    private string[] Arguments(string arm = "A", string bot = "novice", int seed = 1)
    {
        return new[]
        {
            $"--experiment-config={_configPath}",
            $"--experiment-arm={arm}",
            $"--experiment-bot={bot}",
            $"--experiment-seed={seed}",
            $"--experiment-out={_outputPath}"
        };
    }

    [TestCase]
    public void Parse_WithoutExperimentArguments_ReturnsNull()
    {
        AssertObject(ExperimentOptions.Parse(null)).IsNull();
        AssertObject(ExperimentOptions.Parse(new[] { "--headless" })).IsNull();
    }

    [TestCase]
    public void Parse_ReadsTheSessionTriple()
    {
        ExperimentOptions? options = ExperimentOptions.Parse(Arguments(arm: "A", bot: "Expert", seed: 2));

        AssertObject(options).IsNotNull();
        AssertInt((int)options!.Arm).IsEqual((int)ExperimentArm.A);
        AssertString(options.BotName).IsEqual("expert");
        AssertInt(options.Seed).IsEqual(2);
        AssertInt(options.SessionSeconds).IsEqual(600);
        AssertString(options.OutputPath).IsEqual(_outputPath);
        AssertString(options.SessionId).IsEqual("A-expert-2");
        AssertBool(options.StaticArm).IsFalse();
        AssertInt(options.ConfigSha256.Length).IsEqual(64);
    }

    [TestCase]
    public void Parse_StaticArmIsRecognised()
    {
        ExperimentOptions? options = ExperimentOptions.Parse(Arguments(arm: "S"));

        AssertObject(options).IsNotNull();
        AssertBool(options!.StaticArm).IsTrue();
        AssertBool(options.Arm.IsLlm()).IsFalse();
    }

    [TestCase]
    public void Parse_SecondsOverrideWins()
    {
        string[] arguments = Arguments();
        Array.Resize(ref arguments, arguments.Length + 1);
        arguments[^1] = "--experiment-seconds=120";

        ExperimentOptions? options = ExperimentOptions.Parse(arguments);

        AssertObject(options).IsNotNull();
        AssertInt(options!.SessionSeconds).IsEqual(120);
    }

    [TestCase]
    public void Parse_ArmOutsideTheConfig_ReturnsNull()
    {
        string json = File.ReadAllText(_configPath)
            .Replace("[\"S\", \"A\", \"B\", \"C\"]", "[\"S\"]");
        File.WriteAllText(_configPath, json);

        AssertObject(ExperimentOptions.Parse(Arguments(arm: "A"))).IsNull();
    }

    [TestCase]
    public void Parse_SeedOutsideTheConfig_ReturnsNull()
    {
        AssertObject(ExperimentOptions.Parse(Arguments(seed: 99))).IsNull();
    }

    [TestCase]
    public void Parse_UnknownArm_ReturnsNull()
    {
        AssertObject(ExperimentOptions.Parse(Arguments(arm: "X"))).IsNull();
    }

    [TestCase]
    public void Parse_MissingConfig_ReturnsNull()
    {
        AssertObject(ExperimentOptions.Parse(new[] { "--experiment-arm=A" })).IsNull();
    }

    [TestCase]
    public void BuildLlmOptions_CopiesPinnedSettingsAndOutput()
    {
        ExperimentOptions? options = ExperimentOptions.Parse(Arguments(arm: "B"));

        LlmPolicyOptions llm = options!.BuildLlmOptions();

        AssertString(llm.Model).IsEqual("deepseek-flash");
        AssertFloat((float)llm.Temperature).IsEqual(0f);
        AssertInt(llm.MaxOutputTokens).IsEqual(1024);
        AssertFloat((float)llm.DecisionCadenceSeconds).IsEqual(4f);
        AssertFloat((float)llm.DecisionDeadlineSeconds).IsEqual(0.5f);
        AssertInt(llm.MaxRetries).IsEqual(2);
        AssertFloat((float)llm.FailedCallFlagRate).IsEqual(0.05f);
        AssertString(llm.TelemetryPath).IsEqual(_outputPath);
    }
}
