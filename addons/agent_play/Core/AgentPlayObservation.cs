using System;
using System.Collections.Generic;

namespace AgentPlay.Core;

/// <summary>
/// One captured observation: canonical observation JSON plus the flattened numeric and text metrics
/// named in the adapter manifest, used to evaluate run conditions without parsing the observation.
/// </summary>
public sealed class AgentPlayObservation
{
    private static readonly IReadOnlyDictionary<string, double> EmptyNumbers =
        new Dictionary<string, double>();

    private static readonly IReadOnlyDictionary<string, string> EmptyTexts =
        new Dictionary<string, string>();

    public AgentPlayObservation(
        string json,
        IReadOnlyDictionary<string, double>? numbers = null,
        IReadOnlyDictionary<string, string>? texts = null)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new ArgumentException("Observation JSON must not be empty.", nameof(json));
        }

        Json = json;
        Numbers = numbers ?? EmptyNumbers;
        Texts = texts ?? EmptyTexts;
    }

    public string Json { get; }

    public IReadOnlyDictionary<string, double> Numbers { get; }

    public IReadOnlyDictionary<string, string> Texts { get; }
}
