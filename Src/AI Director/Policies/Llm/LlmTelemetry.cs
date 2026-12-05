using System;
using System.IO;
using System.Text.Json;

public sealed class LlmSessionSummary
{
    public string SessionId { get; init; } = "";

    public int Calls { get; init; }

    public int Failures { get; init; }

    /// <summary>Decisions that produced an action id; the denominator of the proposal rate.</summary>
    public int Proposals { get; init; }

    /// <summary>Proposals that passed validation; arm C can execute a legal action after a rejection.</summary>
    public int ProposalLegal { get; init; }

    /// <summary>Decisions that executed an action, including a fallback after a rejected proposal.</summary>
    public int Executed { get; init; }

    public int ExecutedLegal { get; init; }

    public int DeadlineMisses { get; init; }

    public long PromptTokens { get; init; }

    public long CompletionTokens { get; init; }

    public double CostUsd { get; init; }

    public double? ProposalLegalRate => Proposals > 0 ? (double)ProposalLegal / Proposals : null;

    public double? ExecutedLegalRate => Executed > 0 ? (double)ExecutedLegal / Executed : null;

    public double FailureRate => Calls > 0 ? (double)Failures / Calls : 0.0;

    public bool IsFlagged { get; init; }
}

/// <summary>One decision: what the model proposed, what was executed and whether it was legal.</summary>
public readonly record struct LlmDecision(
    string Arm,
    double GameTime,
    string StateName,
    string? ProposedAction,
    bool ProposalLegal,
    string? ExecutedAction,
    bool ExecutedLegal,
    bool Fallback,
    LlmRejectionReason Reason,
    double LatencyMs,
    bool DeadlineMiss,
    int PromptTokens,
    int CompletionTokens,
    int Retries,
    bool Failed,
    string Prompt = "",
    string? RawResponse = null);

/// <summary>
/// JSONL telemetry for one arm of one session: every decision (latency, tokens, cost, legality,
/// deadline miss, retries) and a bounded sample of canonical states for the offline agreement
/// measurement. Writes are serialised, so a decision can be consumed on the main thread safely.
/// </summary>
public sealed class LlmTelemetry
{
    /// <summary>Upper bound for the recorded prompt, so a growing catalog cannot bloat the log.</summary>
    public const int MaxPromptChars = 2000;

    /// <summary>Upper bound for the recorded raw response; the token cap already bounds the model.</summary>
    public const int MaxResponseChars = 512;

    private readonly object _gate = new();
    private readonly LlmPolicyOptions _options;
    private readonly string _sessionId;
    private readonly string? _path;

    private int _calls;
    private int _failures;
    private int _proposals;
    private int _proposalLegal;
    private int _executed;
    private int _executedLegal;
    private int _deadlineMisses;
    private int _samples;
    private long _promptTokens;
    private long _completionTokens;
    private double _costUsd;

    public LlmTelemetry(LlmPolicyOptions options, string sessionId)
    {
        _options = options;
        _sessionId = sessionId;
        _path = options.TelemetryPath;
    }

    public string SessionId => _sessionId;

    public void RecordDecision(LlmDecision decision)
    {
        double cost = ((decision.PromptTokens / 1_000_000.0) * _options.InputCostPerMillionTokensUsd)
                    + ((decision.CompletionTokens / 1_000_000.0) * _options.OutputCostPerMillionTokensUsd);

        lock (_gate)
        {
            _calls++;
            if (decision.Failed) _failures++;
            if (decision.ProposedAction != null)
            {
                _proposals++;
                if (decision.ProposalLegal) _proposalLegal++;
            }

            if (decision.ExecutedAction != null)
            {
                _executed++;
                if (decision.ExecutedLegal) _executedLegal++;
            }

            if (decision.DeadlineMiss) _deadlineMisses++;
            _promptTokens += decision.PromptTokens;
            _completionTokens += decision.CompletionTokens;
            _costUsd += cost;

            Append(new
            {
                type = "decision",
                session = _sessionId,
                arm = decision.Arm,
                game_time = Math.Round(decision.GameTime, 3),
                state = decision.StateName,
                proposed = decision.ProposedAction,
                proposal_legal = decision.ProposalLegal,
                executed = decision.ExecutedAction,
                executed_legal = decision.ExecutedLegal,
                fallback = decision.Fallback,
                rejection = decision.Reason == LlmRejectionReason.None ? null : decision.Reason.ToString().ToLowerInvariant(),
                latency_ms = Math.Round(decision.LatencyMs, 1),
                deadline_miss = decision.DeadlineMiss,
                prompt_hash = PromptHash(decision.Prompt),
                prompt = Bound(decision.Prompt, MaxPromptChars),
                raw_response = Bound(decision.RawResponse, MaxResponseChars),
                prompt_tokens = decision.PromptTokens,
                completion_tokens = decision.CompletionTokens,
                retries = decision.Retries,
                failed = decision.Failed,
                cost_usd = Math.Round(cost, 6)
            });
        }
    }

    /// <summary>Stores up to 50 canonical prompts for the offline agreement measurement.</summary>
    public void RecordSample(string arm, double gameTime, string prompt, string stateJson)
    {
        lock (_gate)
        {
            if (_samples >= 50) return;
            _samples++;

            Append(new
            {
                type = "state_sample",
                session = _sessionId,
                arm,
                game_time = Math.Round(gameTime, 3),
                prompt_hash = PromptHash(prompt),
                prompt,
                state = stateJson
            });
        }
    }

    public LlmSessionSummary GetSummary()
    {
        lock (_gate)
        {
            return new LlmSessionSummary
            {
                SessionId = _sessionId,
                Calls = _calls,
                Failures = _failures,
                Proposals = _proposals,
                ProposalLegal = _proposalLegal,
                Executed = _executed,
                ExecutedLegal = _executedLegal,
                DeadlineMisses = _deadlineMisses,
                PromptTokens = _promptTokens,
                CompletionTokens = _completionTokens,
                CostUsd = _costUsd,
                IsFlagged = _calls > 0 && (double)_failures / _calls > _options.FailedCallFlagRate
            };
        }
    }

    public void WriteSummary(string arm)
    {
        LlmSessionSummary summary = GetSummary();
        lock (_gate)
        {
            Append(new
            {
                type = "session_summary",
                session = _sessionId,
                arm,
                calls = summary.Calls,
                failures = summary.Failures,
                proposals = summary.Proposals,
                proposal_legal = summary.ProposalLegal,
                proposal_legal_rate = RoundRate(summary.ProposalLegalRate),
                executed = summary.Executed,
                executed_legal = summary.ExecutedLegal,
                executed_legal_rate = RoundRate(summary.ExecutedLegalRate),
                failure_rate = Math.Round(summary.FailureRate, 4),
                deadline_misses = summary.DeadlineMisses,
                prompt_tokens = summary.PromptTokens,
                completion_tokens = summary.CompletionTokens,
                cost_usd = Math.Round(summary.CostUsd, 6),
                flagged = summary.IsFlagged
            });
        }
    }

    private static double? RoundRate(double? value) => value is double rate ? Math.Round(rate, 4) : null;

    /// <summary>
    /// Stable prompt fingerprint. <see cref="string.GetHashCode()"/> is randomised per process, so it
    /// cannot be used to compare prompts across sessions.
    /// </summary>
    public static string PromptHash(string prompt)
    {
        byte[] hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(prompt ?? ""));
        return System.Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>Truncates a field to its log bound; null stays null.</summary>
    public static string? Bound(string? value, int maxChars)
    {
        if (value == null) return null;
        return value.Length <= maxChars ? value : value[..maxChars];
    }

    private void Append(object record)
    {
        if (string.IsNullOrWhiteSpace(_path)) return;

        string path = _path!;
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        File.AppendAllText(path, JsonSerializer.Serialize(record) + "\n");
    }
}
