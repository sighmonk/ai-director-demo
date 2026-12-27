using GdUnit4;
using static GdUnit4.Assertions;
using System;

namespace ProjectKitchen.Tests.AgentPlay;

/// <summary>
/// Canonical action JSON for the agent play adapter: defaults, field order, rounding, idempotence
/// and validation errors.
/// </summary>
[TestSuite]
public partial class AgentPlayActionJsonTests
{
    private static void AssertFormatError(string json, string expectedFragment)
    {
        try
        {
            AgentPlayActionJson.Normalize(json);
            AssertBool(false).IsTrue();
        }
        catch (FormatException exception)
        {
            AssertBool(exception.Message.Contains(expectedFragment)).IsTrue();
        }
    }

    [TestCase]
    public void Normalize_FillsDefaultsInCanonicalOrder()
    {
        AssertString(AgentPlayActionJson.Normalize("{}")).IsEqual(AgentPlayActionJson.IdleJson);
        AssertString(AgentPlayActionJson.Normalize("{\"shoot\":true,\"moveX\":0.5}"))
            .IsEqual("{\"moveX\":0.5,\"moveY\":0,\"aimX\":0,\"aimY\":0,\"shoot\":true}");
    }

    [TestCase]
    public void Normalize_RoundsNumbersAndIsIdempotent()
    {
        string normalized = AgentPlayActionJson.Normalize(
            "{\"moveX\":0.1234567,\"moveY\":-0.0,\"aimX\":1,\"aimY\":-1,\"shoot\":false}");
        AssertString(normalized)
            .IsEqual("{\"moveX\":0.123457,\"moveY\":0,\"aimX\":1,\"aimY\":-1,\"shoot\":false}");
        AssertString(AgentPlayActionJson.Normalize(normalized)).IsEqual(normalized);
    }

    [TestCase]
    public void Parse_RoundTripsNormalizedAction()
    {
        string normalized = AgentPlayActionJson.Format(new AgentPlayAction(0.5, -0.25, 0.6, 0.8, true));
        AgentPlayAction action = AgentPlayActionJson.Parse(normalized);
        AssertFloat((float)action.MoveX).IsEqual(0.5f);
        AssertFloat((float)action.MoveY).IsEqual(-0.25f);
        AssertFloat((float)action.AimX).IsEqual(0.6f);
        AssertFloat((float)action.AimY).IsEqual(0.8f);
        AssertBool(action.Shoot).IsTrue();
    }

    [TestCase]
    public void Normalize_RejectsInvalidPayloads()
    {
        AssertFormatError("", "Action must be a JSON object");
        AssertFormatError("not json", "not valid JSON");
        AssertFormatError("[]", "Action must be a JSON object");
        AssertFormatError("{\"bogus\":1}", "Unknown action field 'bogus'");
        AssertFormatError("{\"moveX\":0,\"moveX\":1}", "Duplicate action field 'moveX'");
        AssertFormatError("{\"moveX\":2}", "between -1 and 1");
        AssertFormatError("{\"aimY\":\"up\"}", "must be a finite number");
        AssertFormatError("{\"shoot\":1}", "must be a boolean");
    }
}
