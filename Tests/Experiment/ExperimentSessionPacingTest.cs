using GdUnit4;
using static GdUnit4.Assertions;

namespace ProjectKitchen.Tests.Experiment;

/// <summary>
/// Frame pacing maths: with <c>--fixed-fps</c> the engine advances a fixed game step as fast as it
/// can, so the LLM arms sleep the rest of each wall-clock slot to run in real time.
/// </summary>
[TestSuite]
public partial class ExperimentSessionPacingTest
{
    [TestCase]
    public void FirstFrame_IsNeverDelayed()
    {
        AssertFloat(ExperimentSession.PaceDelayMs(0, 0.0, 60)).IsEqual(0f);
    }

    [TestCase]
    public void OnTimeFrame_WaitsForTheRestOfTheSlot()
    {
        // Frame 60 starts at 1000 ms; it arrived after 900 ms, so 100 ms remain.
        AssertBool(System.Math.Abs(ExperimentSession.PaceDelayMs(60, 900.0, 60) - 100.0) < 0.001).IsTrue();
    }

    [TestCase]
    public void LateFrame_IsNotDelayed()
    {
        AssertFloat(ExperimentSession.PaceDelayMs(60, 1000.0, 60)).IsEqual(0f);
        AssertFloat(ExperimentSession.PaceDelayMs(60, 1250.0, 60)).IsEqual(0f);
    }

    [TestCase]
    public void SlotFollowsTheConfiguredStepRate()
    {
        // Frame 10 at 30 Hz is due at 333.33 ms; arrived at 0 ms.
        AssertBool(System.Math.Abs(ExperimentSession.PaceDelayMs(10, 0.0, 30) - 333.333) < 0.001).IsTrue();
    }

    [TestCase]
    public void InvalidStepRate_DisablesPacing()
    {
        AssertFloat(ExperimentSession.PaceDelayMs(5, 0.0, 0)).IsEqual(0f);
        AssertFloat(ExperimentSession.PaceDelayMs(5, 0.0, -60)).IsEqual(0f);
    }
}
