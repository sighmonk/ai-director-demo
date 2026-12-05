using GdUnit4;
using static GdUnit4.Assertions;
using Godot;
using System.Collections.Generic;
using System.Reflection;

namespace ProjectKitchen.Tests.AIDirector;

/// <summary>
/// The static experiment arm must keep measuring (ratio, state, state changes) without regulating:
/// no points, no actions. Calibration must stay fully off. Normal play must be unchanged.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class ObservationModeTest
{
    private Director _director = null!;
    private DifficultyStateMachine _machine = null!;

    [BeforeTest]
    public void Setup()
    {
        _director = new Director();
        SetSmoothedRatio(_director, 2.0f);

        var maintain = new Maintain();
        var reduce = new Reduce();
        var intensify = new Intensify();

        _machine = new DifficultyStateMachine();
        _machine.AddChild(maintain);
        _machine.AddChild(reduce);
        _machine.AddChild(intensify);

        SetStateNodes(_machine, new DirectorState[] { maintain, reduce, intensify });
        _machine.Initialize(_director, new List<DirectorAction>());
        SetStateMachine(_director, _machine);
    }

    [AfterTest]
    public void Teardown()
    {
        _machine?.Free();
        _machine = null!;
        _director?.Free();
        _director = null!;
    }

    [TestCase]
    public void ResolveModes_NormalPlay_RegulatesAndDoesNotObserveOnly()
    {
        (bool enabled, bool evaluating) = Director.ResolveModes(
            experimentStaticArm: false,
            calibrationStaticArm: false);

        AssertBool(enabled).IsTrue();
        AssertBool(evaluating).IsFalse();
    }

    [TestCase]
    public void ResolveModes_ExperimentStaticArm_ObservesWithoutRegulating()
    {
        (bool enabled, bool evaluating) = Director.ResolveModes(
            experimentStaticArm: true,
            calibrationStaticArm: false);

        AssertBool(enabled).IsFalse();
        AssertBool(evaluating).IsTrue();
    }

    [TestCase]
    public void ResolveModes_Calibration_StaysFullyOff()
    {
        (bool enabled, bool evaluating) = Director.ResolveModes(
            experimentStaticArm: false,
            calibrationStaticArm: true);

        AssertBool(enabled).IsFalse();
        AssertBool(evaluating).IsFalse();
    }

    [TestCase]
    public void ResolveModes_CalibrationWinsOverExperiment()
    {
        (bool enabled, bool evaluating) = Director.ResolveModes(
            experimentStaticArm: true,
            calibrationStaticArm: true);

        AssertBool(enabled).IsFalse();
        AssertBool(evaluating).IsFalse();
    }

    [TestCase]
    public void IsObserving_CoversNormalPlayAndObservationOnly()
    {
        var director = new Director();
        try
        {
            AssertBool(director.IsObserving).IsTrue();

            director.Enabled = false;
            director.IsEvaluating = false;
            AssertBool(director.IsObserving).IsFalse();

            director.IsEvaluating = true;
            AssertBool(director.IsObserving).IsTrue();
        }
        finally
        {
            director.Free();
        }
    }

    [TestCase]
    public void Process_ObservationOnly_AddsNoPointsUntilEnabled()
    {
        _director.Enabled = false;
        _director.IsEvaluating = true;
        _machine.TransitionTo(DifficultyStateMachine.State.Intensify);

        _director._Process(1.0);

        AssertFloat(_director.GeneratedNegativePoints).IsEqual(0f);

        // The same state does spend points in normal play, so the gate above is the observation mode.
        _director.Enabled = true;
        _director._Process(1.0);

        AssertFloat(_director.GeneratedNegativePoints).IsGreater(0f);
    }

    [TestCase]
    public void Process_FullyDisabled_AddsNoPoints()
    {
        _director.Enabled = false;
        _director.IsEvaluating = false;
        _machine.TransitionTo(DifficultyStateMachine.State.Reduce);

        _director._Process(1.0);

        AssertFloat(_director.GeneratedBenefitPoints).IsEqual(0f);
    }

    private static void SetSmoothedRatio(Director director, float value)
    {
        FieldInfo? field = typeof(Director).GetField("_smoothedRatio", BindingFlags.NonPublic | BindingFlags.Instance);
        field?.SetValue(director, value);
    }

    private static void SetStateNodes(DifficultyStateMachine machine, DirectorState[] states)
    {
        FieldInfo? field = typeof(DifficultyStateMachine).GetField("_stateNodes", BindingFlags.NonPublic | BindingFlags.Instance);
        field?.SetValue(machine, states);
    }

    private static void SetStateMachine(Director director, DifficultyStateMachine machine)
    {
        PropertyInfo? property = typeof(Director).GetProperty(nameof(Director.StateMachine), BindingFlags.Public | BindingFlags.Instance);
        property?.SetValue(director, machine);
    }
}
