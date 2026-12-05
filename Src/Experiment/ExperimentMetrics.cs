using System;
using System.Collections.Generic;
using System.Linq;

public readonly record struct ExperimentWindow(double Time, float? Ratio, string? State);

public sealed class ExperimentMetricsResult
{
    public double? UFlow { get; init; }

    public double? MaeR { get; init; }

    public double? SwitchPerMinute { get; init; }

    public double HAct { get; init; }

    public double? Waste { get; init; }

    /// <summary>Old diagnostic: the unspent share of all generated points.</summary>
    public double? UnspentRate { get; init; }

    public float SpendablePoints { get; init; }

    public float CooldownBlockedPoints { get; init; }

    public double? TRec { get; init; }

    public bool TRecCensored { get; init; }

    public int AnalyzedWindows { get; init; }

    public int RatioWindows { get; init; }

    public IReadOnlyDictionary<string, int> Actions { get; init; } = new Dictionary<string, int>();
}

/// <summary>
/// Pure metric accumulator for one experiment session. Windows and actions before the warmup are
/// ignored, so JIT and scene initialization do not leak into the regulator metrics.
/// </summary>
public sealed class ExperimentMetrics
{
    public const float FlowLowerBound = 0.8f;
    public const float FlowUpperBound = 1.2f;

    private readonly double _warmupSeconds;
    private readonly List<ExperimentWindow> _windows = new();
    private readonly Dictionary<string, int> _actionCounts = new(StringComparer.Ordinal);
    private double? _perturbationTime;

    public ExperimentMetrics(double warmupSeconds)
    {
        _warmupSeconds = Math.Max(0.0, warmupSeconds);
    }

    public void AddWindow(double time, float? ratio, string? state)
    {
        if (time + 1e-9 < _warmupSeconds) return;
        _windows.Add(new ExperimentWindow(time, ratio, state));
    }

    public void AddAction(double time, string name)
    {
        if (time + 1e-9 < _warmupSeconds) return;
        if (string.IsNullOrWhiteSpace(name)) return;

        _actionCounts[name] = _actionCounts.TryGetValue(name, out int count) ? count + 1 : 1;
    }

    public void MarkPerturbation(double time) => _perturbationTime ??= time;

    public ExperimentMetricsResult Compute(
        double endTime,
        float generatedPoints,
        float spentPoints,
        float spendablePoints = 0f,
        float cooldownBlockedPoints = 0f)
    {
        float[] ratios = _windows
            .Where(window => window.Ratio.HasValue)
            .Select(window => window.Ratio!.Value)
            .ToArray();

        double? uFlow = ratios.Length > 0
            ? ratios.Count(ratio => ratio >= FlowLowerBound && ratio <= FlowUpperBound) / (double)ratios.Length
            : null;

        double? maeR = ratios.Length > 0
            ? ratios.Average(ratio => Math.Abs(ratio - 1.0))
            : null;

        int switches = 0;
        string? previousState = null;
        foreach (ExperimentWindow window in _windows)
        {
            if (window.State == null) continue;
            if (previousState != null && window.State != previousState) switches++;
            previousState = window.State;
        }

        double? switchPerMinute = null;
        if (previousState != null)
        {
            double span = _windows.Count >= 2 ? _windows[^1].Time - _windows[0].Time : 0.0;
            switchPerMinute = span > 0 ? switches / (span / 60.0) : 0.0;
        }

        // Cooldown waste: spendable points that never got spent while every affordable action was on
        // cooldown. Points that were blocked and later spent are not waste, hence the cap by the
        // unspent spendable total. The old unspent share stays as a diagnostic.
        double? unspentRate = generatedPoints > 0f
            ? Math.Clamp((generatedPoints - spentPoints) / generatedPoints, 0.0, 1.0)
            : null;

        double? waste = null;
        if (spendablePoints > 0f)
        {
            float unspentSpendable = Math.Max(0f, spendablePoints - spentPoints);
            waste = Math.Clamp(
                Math.Min(cooldownBlockedPoints, unspentSpendable) / spendablePoints,
                0.0, 1.0);
        }

        double? tRec = null;
        bool tRecCensored = false;
        if (_perturbationTime is double perturbation && ratios.Length > 0)
        {
            ExperimentWindow? recovery = null;
            foreach (ExperimentWindow window in _windows)
            {
                if (window.Time <= perturbation) continue;
                if (window.Ratio is not float ratio) continue;
                if (ratio < FlowLowerBound || ratio > FlowUpperBound) continue;

                recovery = window;
                break;
            }

            if (recovery.HasValue)
            {
                tRec = Math.Max(0.0, recovery.Value.Time - perturbation);
            }
            else
            {
                tRec = Math.Max(0.0, endTime - perturbation);
                tRecCensored = true;
            }
        }

        return new ExperimentMetricsResult
        {
            UFlow = uFlow,
            MaeR = maeR,
            SwitchPerMinute = switchPerMinute,
            HAct = Entropy(_actionCounts.Values),
            Waste = waste,
            UnspentRate = unspentRate,
            SpendablePoints = spendablePoints,
            CooldownBlockedPoints = cooldownBlockedPoints,
            TRec = tRec,
            TRecCensored = tRecCensored,
            AnalyzedWindows = _windows.Count,
            RatioWindows = ratios.Length,
            Actions = new Dictionary<string, int>(_actionCounts, StringComparer.Ordinal)
        };
    }

    private static double Entropy(IEnumerable<int> counts)
    {
        double[] values = counts.Where(count => count > 0).Select(count => (double)count).ToArray();
        double total = values.Sum();
        if (total <= 0) return 0.0;

        double entropy = 0.0;
        foreach (double value in values)
        {
            double probability = value / total;
            entropy -= probability * Math.Log2(probability);
        }

        return entropy;
    }
}
