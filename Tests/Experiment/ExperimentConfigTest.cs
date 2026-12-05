using GdUnit4;
using static GdUnit4.Assertions;

namespace ProjectKitchen.Tests.Experiment;

/// <summary>
/// The tracked experiment definition is validated before any session starts.
/// </summary>
[TestSuite]
public partial class ExperimentConfigTest
{
    private const string ValidConfig = """
        {
          "schemaVersion": 1,
          "sessionSeconds": 600,
          "analysisWarmupSeconds": 3,
          "stepHz": 60,
          "perturbation": { "seconds": 300, "healthLossFraction": 0.4, "hordeSize": 10 },
          "arms": ["S", "A", "B", "C"],
          "bots": ["novice", "expert"],
          "seeds": [1, 2, 3],
          "llm": {
            "model": "deepseek-flash",
            "modelVersion": "DeepSeek-V4.1-Flash-1017",
            "temperature": 0,
            "maxOutputTokens": 1024,
            "decisionCadenceSeconds": 4,
            "decisionDeadlineSeconds": 0.5,
            "requestTimeoutSeconds": 30,
            "maxRetries": 2,
            "failedCallFlagRate": 0.05,
            "inputCostPerMillionTokensUsd": 0.3,
            "outputCostPerMillionTokensUsd": 1.2
          }
        }
        """;

    [TestCase]
    public void Parse_ValidConfig_ReadsMatrixAndLlmSettings()
    {
        ExperimentConfig? config = ExperimentConfig.Parse(ValidConfig, out string? error);

        AssertObject(error).IsNull();
        AssertObject(config).IsNotNull();
        AssertInt(config!.SessionSeconds).IsEqual(600);
        AssertInt(config.StepHz).IsEqual(60);
        AssertInt(config.Seeds.Length).IsEqual(3);
        AssertString(config.Arms[0]).IsEqual("S");
        AssertString(config.Bots[1]).IsEqual("expert");
        AssertString(config.Llm.Model).IsEqual("deepseek-flash");
        AssertString(config.Llm.ModelVersion).IsEqual("DeepSeek-V4.1-Flash-1017");
        AssertFloat((float)config.Llm.RequestTimeoutSeconds).IsEqual(30f);
        AssertFloat((float)config.Perturbation.HealthLossFraction).IsEqual(0.4f);
    }

    [TestCase]
    public void Parse_OutputBudgetBelowTheReasoningFloor_ReturnsAnError()
    {
        string json = ValidConfig.Replace("\"maxOutputTokens\": 1024", "\"maxOutputTokens\": 64");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("llm.maxOutputTokens must be at least 512");
    }

    [TestCase]
    public void Parse_NonPositiveRequestTimeout_ReturnsAnError()
    {
        string json = ValidConfig.Replace("\"requestTimeoutSeconds\": 30", "\"requestTimeoutSeconds\": 0");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("llm.requestTimeoutSeconds");
    }

    [TestCase]
    public void Parse_UnknownArm_ReturnsAnError()
    {
        string json = ValidConfig.Replace("[\"S\", \"A\", \"B\", \"C\"]", "[\"S\", \"X\"]");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("unknown arm 'X'");
    }

    [TestCase]
    public void Parse_UnknownBot_ReturnsAnError()
    {
        string json = ValidConfig.Replace("[\"novice\", \"expert\"]", "[\"novice\", \"wizard\"]");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("unknown bot profile 'wizard'");
    }

    [TestCase]
    public void Parse_DuplicateSeeds_ReturnsAnError()
    {
        string json = ValidConfig.Replace("[1, 2, 3]", "[1, 1, 2]");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("seeds must not contain duplicates");
    }

    [TestCase]
    public void Parse_PerturbationOutsideSession_ReturnsAnError()
    {
        string json = ValidConfig.Replace("\"seconds\": 300", "\"seconds\": 600");

        ExperimentConfig? config = ExperimentConfig.Parse(json, out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("perturbation.seconds");
    }

    [TestCase]
    public void Parse_MalformedJson_ReturnsAnError()
    {
        ExperimentConfig? config = ExperimentConfig.Parse("{", out string? error);

        AssertObject(config).IsNull();
        AssertString(error).Contains("invalid experiment config JSON");
    }
}
