using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

public sealed class LlmCallResult
{
    public LlmResponse? Response { get; init; }

    public bool Failed { get; init; }

    public string? Error { get; init; }

    public int Retries { get; init; }

    public double LatencyMs { get; init; }
}

/// <summary>
/// Shared behaviour of the two LLM arms: one asynchronous call per decision cadence, retries, the
/// deadline metric and JSONL telemetry. The arms differ only in what happens to a rejected proposal.
/// </summary>
public abstract class LlmPolicyBase : IActionPolicy
{
    private readonly ILlmClient _client;
    private readonly LlmPolicyOptions _options;
    private readonly LlmActionValidator _validator;
    private readonly Func<DateTimeOffset> _clock;

    private Task<LlmCallResult>? _pending;
    private double _lastCallTime = double.NegativeInfinity;
    private string _pendingPrompt = string.Empty;

    protected LlmPolicyBase(
        ILlmClient client,
        LlmPolicyOptions options,
        LlmActionCatalog catalog,
        LlmTelemetry telemetry,
        Func<DateTimeOffset>? clock = null)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        Catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        Telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _validator = new LlmActionValidator(Catalog);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public abstract string Name { get; }

    public LlmActionCatalog Catalog { get; }

    public LlmTelemetry Telemetry { get; }

    public DirectorAction? SelectAction(ActionSelectionContext context)
    {
        if (context == null) return null;

        if (TryConsumePending(context, out DirectorAction? completed)) return completed;
        if (_pending != null) return null;

        // The Director does not ask for an action in Maintain, but the cadence guard documents the
        // contract for callers that drive the policy directly.
        if (string.Equals(context.StateName, "Maintain", StringComparison.Ordinal)) return null;
        if (context.CurrentTime - _lastCallTime < _options.DecisionCadenceSeconds) return null;

        _lastCallTime = context.CurrentTime;
        _pendingPrompt = BuildPrompt(context);
        _pending = RunWithRetriesAsync(_pendingPrompt);
        Telemetry.RecordSample(Name, context.CurrentTime, _pendingPrompt, BuildStateJson(context));
        return null;
    }

    /// <summary>Bounded arm falls back to the rule policy; free arm does nothing.</summary>
    protected abstract DirectorAction? OnInvalidProposal(ActionSelectionContext context, LlmValidationResult result);

    protected abstract DirectorAction? OnFailedCall(ActionSelectionContext context);

    protected static string BuildStateJson(ActionSelectionContext context)
    {
        DirectorGameState? state = context.GameState;
        return JsonSerializer.Serialize(new
        {
            state = context.StateName,
            action_type = context.ActionType == ActionType.Benefit ? "benefit" : "negative",
            available_points = Math.Round(context.AvailablePoints, 2),
            session_time = Math.Round(context.CurrentTime, 2),
            ratio = state != null ? Math.Round(state.Ratio, 3) : 1.0,
            hp_ratio = state != null ? Math.Round(state.HealthRatio, 3) : 1.0,
            kill_rate = state != null ? Math.Round(state.KillRate, 2) : 0.0,
            damage_rate = state != null ? Math.Round(state.DamageRate, 2) : 0.0,
            living_enemies = state?.LivingEnemies ?? 0
        });
    }

    private string BuildPrompt(ActionSelectionContext context)
    {
        // Static catalog first, dynamic state last: the prefix is provider-cache friendly.
        return Catalog.BuildStaticPrefix()
            + "\nCurrent state:\n"
            + BuildStateJson(context)
            + "\nAnswer with one JSON object: {\"action\":\"<id>\"}.\n";
    }

    private bool TryConsumePending(ActionSelectionContext context, out DirectorAction? action)
    {
        action = null;

        Task<LlmCallResult>? pending = _pending;
        if (pending == null || !pending.IsCompleted) return false;
        _pending = null;

        LlmCallResult result = pending.GetAwaiter().GetResult();
        bool deadlineMiss = result.LatencyMs > _options.DecisionDeadlineSeconds * 1000.0;

        if (result.Failed)
        {
            action = OnFailedCall(context);
            RecordDecision(context, null, false, action, action != null, LlmRejectionReason.Malformed,
                result, deadlineMiss, 0, 0, failed: true, rawResponse: null);
            return true;
        }

        int promptTokens = result.Response?.PromptTokens ?? 0;
        int completionTokens = result.Response?.CompletionTokens ?? 0;
        LlmValidationResult validation = _validator.Validate(result.Response?.Content, context);

        if (validation.IsValid)
        {
            DirectorAction? candidate = LlmActionValidator.FindCandidate(context, validation.ActionId!);
            if (candidate != null && candidate.CanExecute(context.AvailablePoints, context.CurrentTime))
            {
                RecordDecision(context, validation.ActionId, true, candidate, true, LlmRejectionReason.None,
                    result, deadlineMiss, promptTokens, completionTokens, failed: false,
                    rawResponse: result.Response?.Content);
                action = candidate;
                return true;
            }

            validation = LlmValidationResult.Invalid(
                LlmRejectionReason.NotEligible, "the action is no longer eligible", validation.ActionId);
        }

        action = OnInvalidProposal(context, validation);
        RecordDecision(context, validation.ActionId, false, action, IsLegal(action, context), validation.Reason,
            result, deadlineMiss, promptTokens, completionTokens, failed: false,
            rawResponse: result.Response?.Content);
        return true;
    }

    private void RecordDecision(
        ActionSelectionContext context,
        string? proposedAction,
        bool proposalLegal,
        DirectorAction? executedAction,
        bool executedLegal,
        LlmRejectionReason reason,
        LlmCallResult result,
        bool deadlineMiss,
        int promptTokens,
        int completionTokens,
        bool failed,
        string? rawResponse)
    {
        Telemetry.RecordDecision(new LlmDecision(
            Name,
            context.CurrentTime,
            context.StateName,
            proposedAction,
            proposalLegal,
            executedAction?.Name,
            executedLegal,
            Fallback: executedAction != null && !proposalLegal,
            reason,
            result.LatencyMs,
            deadlineMiss,
            promptTokens,
            completionTokens,
            result.Retries,
            failed,
            _pendingPrompt,
            rawResponse));
    }

    /// <summary>The executed action must be one the validator would accept, not assume it is.</summary>
    private static bool IsLegal(DirectorAction? action, ActionSelectionContext context)
        => action != null && context.Candidates.Contains(action);

    private async Task<LlmCallResult> RunWithRetriesAsync(string prompt)
    {
        DateTimeOffset started = _clock();
        int retries = 0;

        // One budget for the whole decision, so a hung provider cannot keep a decision pending and
        // the retry loop is bounded as well. This is a safety net; deadline_miss stays the metric.
        TimeSpan timeout = TimeSpan.FromSeconds(Math.Max(0.001, _options.RequestTimeoutSeconds));
        using var timeoutSource = new CancellationTokenSource(timeout);
        CancellationToken cancellationToken = timeoutSource.Token;

        while (true)
        {
            Task<LlmResponse>? call = null;
            try
            {
                call = _client.CompleteAsync(
                    new LlmRequest(_options.Model, prompt, _options.Temperature, _options.MaxOutputTokens),
                    cancellationToken);
                LlmResponse response = await call.WaitAsync(cancellationToken).ConfigureAwait(false);

                return new LlmCallResult
                {
                    Response = response,
                    Retries = retries,
                    LatencyMs = (_clock() - started).TotalMilliseconds
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                ObserveAbandonedCall(call);
                return TimedOut(started, retries);
            }
            catch (Exception exception)
            {
                if (retries >= _options.MaxRetries)
                {
                    return new LlmCallResult
                    {
                        Failed = true,
                        Error = exception.Message,
                        Retries = retries,
                        LatencyMs = (_clock() - started).TotalMilliseconds
                    };
                }

                retries++;
            }
        }
    }

    private LlmCallResult TimedOut(DateTimeOffset started, int retries)
    {
        return new LlmCallResult
        {
            Failed = true,
            Error = $"request timed out after {_options.RequestTimeoutSeconds:F1}s",
            Retries = retries,
            LatencyMs = (_clock() - started).TotalMilliseconds
        };
    }

    /// <summary>A request that ignores the cancellation token must not fault unobserved later.</summary>
    private static void ObserveAbandonedCall(Task? call)
    {
        call?.ContinueWith(
            task => _ = task.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
