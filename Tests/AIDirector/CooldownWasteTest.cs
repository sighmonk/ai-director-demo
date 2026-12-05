using GdUnit4;
using static GdUnit4.Assertions;
using Godot;
using System.Collections.Generic;
using System.Reflection;

namespace ProjectKitchen.Tests.AIDirector;

/// <summary>
/// Cooldown waste instrumentation: points above the cheapest action cost are spendable, and the
/// share generated while every affordable action is on cooldown is attributed to cooldowns. The
/// instrumentation must not change selection or spending.
/// </summary>
[TestSuite]
[RequireGodotRuntime]
public partial class CooldownWasteTest
{
    private Director _director = null!;
    private OutcomeTestAction _action = null!;

    [BeforeTest]
    public void Setup()
    {
        _director = new Director();
        _action = new OutcomeTestAction { Cost = 10f, Cooldown = 5f, ActionType = ActionType.Benefit };
        SetActions(_director, new List<DirectorAction> { _action });
    }

    [AfterTest]
    public void Teardown()
    {
        _director?.Free();
        _director = null!;
        _action?.Free();
        _action = null!;
    }

    [TestCase]
    public void PointsBelowTheCheapestCostAreNotSpendable()
    {
        _director.AddBenefitPoints(5f);

        AssertFloat(_director.SpendableBenefitPoints).IsEqual(0f);
        AssertFloat(_director.CooldownBlockedBenefitPoints).IsEqual(0f);
    }

    [TestCase]
    public void ReadyActionCountsPointsAsSpendableNotBlocked()
    {
        _director.AddBenefitPoints(20f);

        AssertFloat(_director.SpendableBenefitPoints).IsEqual(10f);
        AssertFloat(_director.CooldownBlockedBenefitPoints).IsEqual(0f);
    }

    [TestCase]
    public void CooldownBlocksTheSpendableShare()
    {
        _director.AddBenefitPoints(20f);
        AssertBool(_action.TryExecute(0.0)).IsTrue();

        _director.AddBenefitPoints(10f);

        AssertFloat(_director.SpendableBenefitPoints).IsEqual(20f);
        AssertFloat(_director.CooldownBlockedBenefitPoints).IsEqual(10f);
    }

    [TestCase]
    public void OneReadyActionPreventsWaste()
    {
        var second = new OutcomeTestAction { Cost = 10f, Cooldown = 5f, ActionType = ActionType.Benefit };
        try
        {
            SetActions(_director, new List<DirectorAction> { _action, second });
            _director.AddBenefitPoints(20f);
            AssertBool(_action.TryExecute(0.0)).IsTrue();

            _director.AddBenefitPoints(10f);

            AssertFloat(_director.CooldownBlockedBenefitPoints).IsEqual(0f);
        }
        finally
        {
            second.Free();
        }
    }

    [TestCase]
    public void InstrumentationDoesNotChangeTheBalanceOrSpending()
    {
        _director.AddBenefitPoints(20f);

        AssertFloat(_director.BenefitActionPoints).IsEqual(20f);
        AssertFloat(_director.GeneratedBenefitPoints).IsEqual(20f);
        AssertFloat(_director.SpentBenefitPoints).IsEqual(0f);
    }

    private static void SetActions(Director director, List<DirectorAction> actions)
    {
        FieldInfo? field = typeof(Director).GetField("_actions", BindingFlags.NonPublic | BindingFlags.Instance);
        field?.SetValue(director, actions);
    }
}
