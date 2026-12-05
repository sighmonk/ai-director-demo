using GdUnit4;
using static GdUnit4.Assertions;
using System;
using System.IO;

namespace ProjectKitchen.Tests.Experiment;

/// <summary>
/// The experiment log is truncated per session and every record is one JSONL line.
/// </summary>
[TestSuite]
public partial class ExperimentTelemetryTest
{
    private string _path = "";

    [BeforeTest]
    public void Setup()
    {
        _path = Path.Combine(Path.GetTempPath(), $"experiment-{Guid.NewGuid():N}.jsonl");
    }

    [AfterTest]
    public void Teardown()
    {
        if (File.Exists(_path)) File.Delete(_path);
    }

    [TestCase]
    public void Reset_CreatesAnEmptyFile()
    {
        var telemetry = new ExperimentTelemetry(_path);
        telemetry.Reset();
        telemetry.Append(new { type = "session_start", seed = 1 });

        AssertInt(File.ReadAllLines(_path).Length).IsEqual(1);

        telemetry.Reset();

        AssertInt(File.ReadAllLines(_path).Length).IsEqual(0);
    }

    [TestCase]
    public void Append_WritesOneSerializedRecordPerLine()
    {
        var telemetry = new ExperimentTelemetry(_path);
        telemetry.Reset();
        telemetry.Append(new { type = "window", t = 1.0 });
        telemetry.Append(new { type = "session_summary", censored = false });

        string[] lines = File.ReadAllLines(_path);

        AssertInt(lines.Length).IsEqual(2);
        AssertBool(lines[0].Contains("\"type\":\"window\"")).IsTrue();
        AssertBool(lines[1].Contains("\"type\":\"session_summary\"")).IsTrue();
        AssertBool(lines[1].Contains("\"censored\":false")).IsTrue();
    }
}
