using GdUnit4;
using static GdUnit4.Assertions;

namespace ProjectKitchen.Tests.Experiment;

/// <summary>
/// Window analytics: warmup exclusion, flow share, MAE, state switches, action entropy, waste and
/// the perturbation recovery time.
/// </summary>
[TestSuite]
public partial class ExperimentMetricsTest
{
    [TestCase]
    public void Compute_IgnoresWarmupWindowsAndActions()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.AddWindow(1.0, 0.1f, "Reduce");
        metrics.AddWindow(2.0, 0.1f, "Reduce");
        metrics.AddWindow(3.0, 1.0f, "Maintain");
        metrics.AddAction(2.0, "SpawnHorde");
        metrics.AddAction(4.0, "SpawnHealthPack");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertInt(result.AnalyzedWindows).IsEqual(1);
        AssertInt(result.RatioWindows).IsEqual(1);
        AssertInt(result.Actions["SpawnHealthPack"]).IsEqual(1);
        AssertBool(result.Actions.ContainsKey("SpawnHorde")).IsFalse();
    }

    [TestCase]
    public void Compute_FlowShareAndMaeUsePostWarmupRatios()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.AddWindow(3.0, 0.9f, "Maintain");
        metrics.AddWindow(4.0, 1.0f, "Maintain");
        metrics.AddWindow(5.0, 1.4f, "Intensify");
        metrics.AddWindow(6.0, 1.1f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertFloat((float)result.UFlow!.Value).IsEqual(0.75f);
        AssertFloat((float)result.MaeR!.Value).IsBetween(0.149f, 0.151f);
    }

    [TestCase]
    public void Compute_StateSwitchesAreNormalisedPerMinute()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.AddWindow(3.0, 1.0f, "Maintain");
        metrics.AddWindow(4.0, 1.0f, "Maintain");
        metrics.AddWindow(5.0, 1.0f, "Intensify");
        metrics.AddWindow(6.0, 1.0f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        // Two changes over a three-second window span.
        AssertFloat((float)result.SwitchPerMinute!.Value).IsBetween(39.9f, 40.1f);
    }

    [TestCase]
    public void Compute_ActionEntropyUsesExecutedActionCounts()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddAction(1.0, "A");
        metrics.AddAction(2.0, "A");
        metrics.AddAction(3.0, "B");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        // -(2/3 log2 2/3 + 1/3 log2 1/3) = 0.9183
        AssertFloat((float)result.HAct).IsBetween(0.918f, 0.919f);
    }

    [TestCase]
    public void Compute_WithoutActionsOrGeneratedPoints_UsesZeroAndNull()
    {
        var metrics = new ExperimentMetrics(0.0);

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertFloat((float)result.HAct).IsEqual(0f);
        AssertObject(result.Waste).IsNull();
        AssertObject(result.UFlow).IsNull();
        AssertObject(result.SwitchPerMinute).IsNull();
    }

    [TestCase]
    public void Compute_UnspentRateKeepsTheOldDiagnostic()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddWindow(1.0, 1.0f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 10f, 4f);

        AssertFloat((float)result.UnspentRate!.Value).IsEqual(0.6f);
        AssertObject(result.Waste).IsNull();
    }

    [TestCase]
    public void Compute_WasteIsZeroWhenEverySpendablePointIsSpent()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddWindow(1.0, 1.0f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 10f, 10f, 10f, 10f);

        AssertFloat((float)result.Waste!.Value).IsEqual(0f);
    }

    [TestCase]
    public void Compute_WasteIsOneWhenEverySpendablePointIsCooldownBlocked()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddWindow(1.0, 1.0f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 10f, 0f, 10f, 10f);

        AssertFloat((float)result.Waste!.Value).IsEqual(1f);
    }

    [TestCase]
    public void Compute_WasteCapsBlockedPointsByWhatStayedUnspent()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddWindow(1.0, 1.0f, "Maintain");

        // Half the spendable points were spent later, so only half of them can count as waste.
        ExperimentMetricsResult result = metrics.Compute(10.0, 10f, 5f, 10f, 10f);

        AssertFloat((float)result.Waste!.Value).IsEqual(0.5f);
    }

    [TestCase]
    public void Compute_WasteIsNullWithoutSpendablePoints()
    {
        var metrics = new ExperimentMetrics(0.0);
        metrics.AddWindow(1.0, 1.0f, "Maintain");

        // Generated points below the cheapest action cost are never spendable, so S and early
        // sessions report null rather than a misleading zero.
        ExperimentMetricsResult result = metrics.Compute(10.0, 4f, 0f, 0f, 0f);

        AssertObject(result.Waste).IsNull();
        AssertFloat((float)result.UnspentRate!.Value).IsEqual(1f);
    }

    [TestCase]
    public void Compute_RecoveryTimeStartsAtThePerturbation()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.MarkPerturbation(5.0);
        metrics.AddWindow(4.0, 0.9f, "Maintain");
        metrics.AddWindow(5.0, 0.4f, "Reduce");
        metrics.AddWindow(6.0, 0.6f, "Reduce");
        metrics.AddWindow(7.0, 0.9f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertFloat((float)result.TRec!.Value).IsEqual(2f);
        AssertBool(result.TRecCensored).IsFalse();
    }

    [TestCase]
    public void Compute_NoRecovery_IsCensoredAtSessionEnd()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.MarkPerturbation(5.0);
        metrics.AddWindow(5.0, 0.4f, "Reduce");
        metrics.AddWindow(6.0, 0.6f, "Reduce");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertFloat((float)result.TRec!.Value).IsEqual(5f);
        AssertBool(result.TRecCensored).IsTrue();
    }

    [TestCase]
    public void Compute_FlowAtThePerturbationWindow_DoesNotCountAsRecovery()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.MarkPerturbation(5.0);
        metrics.AddWindow(5.0, 1.0f, "Maintain");
        metrics.AddWindow(6.0, 0.4f, "Reduce");
        metrics.AddWindow(7.0, 1.0f, "Maintain");

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertFloat((float)result.TRec!.Value).IsEqual(2f);
        AssertBool(result.TRecCensored).IsFalse();
    }

    [TestCase]
    public void Compute_StaticArmWithoutRatioSamples_HasNoRecoveryTime()
    {
        var metrics = new ExperimentMetrics(3.0);
        metrics.MarkPerturbation(5.0);
        metrics.AddWindow(5.0, null, null);
        metrics.AddWindow(6.0, null, null);

        ExperimentMetricsResult result = metrics.Compute(10.0, 0f, 0f);

        AssertObject(result.TRec).IsNull();
        AssertBool(result.TRecCensored).IsFalse();
    }
}
