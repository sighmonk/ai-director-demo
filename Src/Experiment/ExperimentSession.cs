using Godot;
using System;

/// <summary>
/// Runs one arm/bot/seed session: binds the simulated player, configures the arm's action policy,
/// applies the single perturbation at the configured game time, samples one-second windows and
/// writes the JSONL event log plus the session summary before quitting the process.
/// </summary>
public partial class ExperimentSession : Node
{
    private ExperimentOptions? _options;
    private ExperimentTelemetry? _telemetry;
    private ExperimentMetrics? _metrics;
    private LlmTelemetry? _llmTelemetry;
    private Director? _director;
    private HealthComponent? _health;
    private SimulationBot? _bot;

    private double _nextWindowTime = 1.0;
    private string? _lastState;
    private bool _started;
    private bool _finished;
    private bool _perturbed;
    private bool _baselineSet;
    private float _generatedBaseline;
    private float _spentBaseline;
    private float _spendableBaseline;
    private float _cooldownBlockedBaseline;

    private readonly System.Diagnostics.Stopwatch _paceClock = System.Diagnostics.Stopwatch.StartNew();
    private bool _pacing;
    private double _paceStartMs;
    private long _pacedFrames;

    public bool IsActive => _options != null;

    /// <summary>Version of the JSONL contract in <c>Experiments/experiment.schema.json</c>.</summary>
    public const int JsonlSchemaVersion = 1;

    /// <summary>
    /// Milliseconds to sleep so <paramref name="frame"/> starts on its real-time slot at
    /// <paramref name="stepHz"/>. Returns 0 when the frame is already late or the step is invalid.
    /// </summary>
    public static double PaceDelayMs(long frame, double elapsedMs, int stepHz)
    {
        if (stepHz <= 0 || frame < 0) return 0;

        double delay = (frame * 1000.0 / stepHz) - elapsedMs;
        return delay > 0 ? delay : 0;
    }

    public void Configure(ExperimentOptions options, Director director)
    {
        if (_options != null) return;

        _options = options;
        _director = director;
        _telemetry = new ExperimentTelemetry(options.OutputPath);
        _telemetry.Reset();
        _metrics = new ExperimentMetrics(options.WarmupSeconds);
        _nextWindowTime = 1.0;
        _lastState = director.StateMachine?.CurrentState.ToString() ?? "Maintain";

        ConnectSignals();
        ConfigurePolicy(director, options);
    }

    public void AttachPlayer(Player player)
    {
        if (_options == null || _started) return;

        _health = player.GetNodeOrNull<HealthComponent>("HealthComponent");
        if (_health != null) _health.Died += OnPlayerDied;

        BotSkillProfile? profile = BotSkillProfile.FromName(_options.BotName);
        if (profile == null)
        {
            Fail($"Unknown bot profile '{_options.BotName}'.");
            return;
        }

        _bot = new SimulationBot { Name = "SimulationBot" };
        AddChild(_bot);
        _bot.Bind(player, profile, (ulong)_options.Seed);

        _started = true;
        WriteSessionStart();
    }

    public override void _Process(double delta)
    {
        if (_options == null || _telemetry == null || _metrics == null) return;
        if (_finished) return;

        PaceToRealTime();

        double time = GameTime;

        if (!_perturbed && time >= _options.Config.Perturbation.Seconds)
        {
            _perturbed = true;
            ApplyPerturbation(time);
            if (_finished) return;
        }

        if (_started)
        {
            while (time + 1e-9 >= _nextWindowTime)
            {
                WriteWindow(_nextWindowTime);
                _nextWindowTime += 1.0;
            }
        }

        if (time >= _options.SessionSeconds)
        {
            Finish(censored: true);
        }
    }

    /// <summary>
    /// <c>--fixed-fps</c> disables real-time synchronisation, so a 600 s LLM session would finish in
    /// about 30 s and every provider call would answer a state hundreds of game seconds old. Hold the
    /// wall clock at the fixed step for the LLM arms only; S and A stay fast-forward.
    /// </summary>
    private void PaceToRealTime()
    {
        if (_options == null || !_options.Arm.IsLlm()) return;

        double now = _paceClock.Elapsed.TotalMilliseconds;
        if (!_pacing)
        {
            _pacing = true;
            _paceStartMs = now;
            return;
        }

        double delay = PaceDelayMs(_pacedFrames, now - _paceStartMs, _options.StepHz);
        _pacedFrames++;
        if (delay >= 1.0) OS.DelayMsec((int)Math.Round(delay));
    }

    public override void _ExitTree()
    {
        if (SignalManager.Instance == null) return;
        SignalManager.Instance.DifficultyStateChanged -= OnStateChanged;
        SignalManager.Instance.DirectorActionExecuted -= OnActionExecuted;
        if (_health != null) _health.Died -= OnPlayerDied;
    }

    private void ConfigurePolicy(Director director, ExperimentOptions options)
    {
        if (!options.Arm.IsLlm())
        {
            if (options.StaticArm) director.Enabled = false;
            return;
        }

        try
        {
            LlmPolicyOptions llmOptions = options.BuildLlmOptions();
            _llmTelemetry = new LlmTelemetry(llmOptions, options.SessionId);
            DeepSeekLlmClient client = DeepSeekLlmClient.FromEnvironment(sessionId: options.SessionId);
            var catalog = new LlmActionCatalog(director.Actions);

            if (options.Arm == ExperimentArm.B)
            {
                director.Policy = new LlmFreePolicy(client, llmOptions, catalog, _llmTelemetry);
            }
            else
            {
                var fallbackRng = new RandomNumberGenerator { Seed = (ulong)options.Seed };
                var fallback = new RulePolicy(() => fallbackRng.Randf());
                director.Policy = new LlmBoundedPolicy(client, llmOptions, catalog, _llmTelemetry, null, fallback);
            }
        }
        catch (Exception exception)
        {
            Fail($"Cannot configure arm {options.Arm}: {exception.Message}");
        }
    }

    private void ConnectSignals()
    {
        SignalManager.Instance.DifficultyStateChanged += OnStateChanged;
        SignalManager.Instance.DirectorActionExecuted += OnActionExecuted;
    }

    private void OnStateChanged(string newStateName)
    {
        if (_options == null || _telemetry == null || _metrics == null) return;
        if (!_started || _finished) return;
        if (string.Equals(newStateName, _lastState, StringComparison.Ordinal)) return;

        double time = GameTime;
        _telemetry.Append(new
        {
            type = "state_change",
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            t = Math.Round(time, 3),
            from = _lastState,
            to = newStateName
        });

        _lastState = newStateName;
    }

    private void OnActionExecuted(string actionName, float cost)
    {
        if (_options == null || _telemetry == null || _metrics == null) return;
        if (!_started || _finished) return;

        double time = GameTime;
        _metrics.AddAction(time, actionName);
        _telemetry.Append(new
        {
            type = "action",
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            t = Math.Round(time, 3),
            name = actionName,
            cost = Math.Round(cost, 2),
            benefit_points = _director != null ? Math.Round(_director.BenefitActionPoints, 3) : 0.0,
            negative_points = _director != null ? Math.Round(_director.NegativeActionPoints, 3) : 0.0
        });
    }

    private void ApplyPerturbation(double time)
    {
        if (_options == null || _telemetry == null || _metrics == null) return;

        ExperimentPerturbationConfig perturbation = _options.Config.Perturbation;
        _metrics.MarkPerturbation(time);

        double healthBefore = HealthRatio() ?? 0.0;
        int spawned = 0;
        if (perturbation.HordeSize > 0)
        {
            ulong hordeSeed = unchecked((ulong)_options.Seed * 0x9E3779B97F4A7C15UL + 0x484F5244UL);
            spawned = EnemyManager.Instance.SpawnFixedHorde(perturbation.HordeSize, hordeSeed);
        }

        float damage = _health != null ? _health.MaxHealth * (float)perturbation.HealthLossFraction : 0f;
        double healthAfter = Math.Max(0.0, healthBefore - perturbation.HealthLossFraction);

        // The record goes first: perturbation damage may kill the player synchronously and the
        // death handler writes the summary before returning to this method.
        _telemetry.Append(new
        {
            type = "perturbation",
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            t = Math.Round(time, 3),
            health_loss_fraction = perturbation.HealthLossFraction,
            damage = Math.Round(damage, 2),
            hp_before = Math.Round(healthBefore, 4),
            hp_after = Math.Round(healthAfter, 4),
            horde_requested = perturbation.HordeSize,
            horde_spawned = spawned
        });

        if (_health != null && damage > 0f)
        {
            _health.TakeDamage(damage, ignoreInvincibility: true);
        }
    }

    private void WriteSessionStart()
    {
        if (_options == null || _telemetry == null) return;

        ExperimentLlmConfig llm = _options.Config.Llm;
        _telemetry.Append(new
        {
            type = "session_start",
            schema_version = JsonlSchemaVersion,
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            session_seconds = _options.SessionSeconds,
            warmup_seconds = _options.WarmupSeconds,
            step_hz = _options.StepHz,
            config_sha256 = _options.ConfigSha256,
            perturbation = new
            {
                seconds = _options.Config.Perturbation.Seconds,
                health_loss_fraction = _options.Config.Perturbation.HealthLossFraction,
                horde_size = _options.Config.Perturbation.HordeSize
            },
            model = _options.Arm.IsLlm() ? llm.Model : null,
            model_version = _options.Arm.IsLlm() ? llm.ModelVersion : null,
            temperature = _options.Arm.IsLlm() ? llm.Temperature : (double?)null,
            started_at = DateTimeOffset.UtcNow.ToString("o")
        });
    }

    private void WriteWindow(double time)
    {
        if (_options == null || _telemetry == null || _metrics == null || _finished) return;

        bool observing = _director?.IsObserving == true;
        float? ratio = observing ? _director!.CurrentRatio : null;
        string? state = observing ? _director!.StateMachine?.CurrentState.ToString() : null;

        _metrics.AddWindow(time, ratio, state);

        if (!_baselineSet && time + 1e-9 >= _options.WarmupSeconds)
        {
            _baselineSet = true;
            _generatedBaseline = (_director?.GeneratedBenefitPoints ?? 0f) + (_director?.GeneratedNegativePoints ?? 0f);
            _spentBaseline = (_director?.SpentBenefitPoints ?? 0f) + (_director?.SpentNegativePoints ?? 0f);
            _spendableBaseline = (_director?.SpendableBenefitPoints ?? 0f) + (_director?.SpendableNegativePoints ?? 0f);
            _cooldownBlockedBaseline = (_director?.CooldownBlockedBenefitPoints ?? 0f) + (_director?.CooldownBlockedNegativePoints ?? 0f);
        }

        PerformanceData? performance = DataManager.Instance.DirectorData?.Performance;
        double? ratioRecord = ratio.HasValue ? Math.Round(ratio.Value, 4) : null;
        double? hpRecord = HealthRatio() is double hp ? Math.Round(hp, 4) : null;

        _telemetry.Append(new
        {
            type = "window",
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            t = Math.Round(time, 3),
            state,
            ratio = ratioRecord,
            hp = hpRecord,
            enemies = EnemyManager.Instance.ActiveEnemies.Count,
            benefit_points = _director != null ? Math.Round(_director.BenefitActionPoints, 3) : 0.0,
            negative_points = _director != null ? Math.Round(_director.NegativeActionPoints, 3) : 0.0,
            kills = performance?.TotalKills ?? 0,
            damage = Math.Round(performance?.TotalDamageTaken ?? 0f, 2)
        });
    }

    private void OnPlayerDied()
    {
        if (_options == null || _telemetry == null || _finished) return;

        _telemetry.Append(new
        {
            type = "death",
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            t = Math.Round(GameTime, 3)
        });

        Finish(censored: false);
    }

    private void Finish(bool censored)
    {
        if (_options == null || _telemetry == null || _metrics == null || _finished) return;
        _finished = true;

        double survived = censored
            ? Math.Min(Math.Max(0.0, GameTime), _options.SessionSeconds)
            : Math.Max(0.0, GameTime);
        double analysisSeconds = Math.Max(0.0, survived - _options.WarmupSeconds);
        float generatedTotal = _baselineSet
            ? Math.Max(0f, (_director?.GeneratedBenefitPoints ?? 0f) + (_director?.GeneratedNegativePoints ?? 0f) - _generatedBaseline)
            : (_director?.GeneratedBenefitPoints ?? 0f) + (_director?.GeneratedNegativePoints ?? 0f);
        float spentTotal = _baselineSet
            ? Math.Max(0f, (_director?.SpentBenefitPoints ?? 0f) + (_director?.SpentNegativePoints ?? 0f) - _spentBaseline)
            : (_director?.SpentBenefitPoints ?? 0f) + (_director?.SpentNegativePoints ?? 0f);
        float spendableTotal = _baselineSet
            ? Math.Max(0f, (_director?.SpendableBenefitPoints ?? 0f) + (_director?.SpendableNegativePoints ?? 0f) - _spendableBaseline)
            : (_director?.SpendableBenefitPoints ?? 0f) + (_director?.SpendableNegativePoints ?? 0f);
        float cooldownBlockedTotal = _baselineSet
            ? Math.Max(0f, (_director?.CooldownBlockedBenefitPoints ?? 0f) + (_director?.CooldownBlockedNegativePoints ?? 0f) - _cooldownBlockedBaseline)
            : (_director?.CooldownBlockedBenefitPoints ?? 0f) + (_director?.CooldownBlockedNegativePoints ?? 0f);
        ExperimentMetricsResult metrics = _metrics.Compute(survived, generatedTotal, spentTotal, spendableTotal, cooldownBlockedTotal);

        PerformanceData? performance = DataManager.Instance.DirectorData?.Performance;
        LlmSessionSummary? summary = _llmTelemetry?.GetSummary();

        double? uFlow = metrics.UFlow is double u ? Math.Round(u, 4) : null;
        double? maeR = metrics.MaeR is double mae ? Math.Round(mae, 4) : null;
        double? switchMinute = metrics.SwitchPerMinute is double sw ? Math.Round(sw, 4) : null;
        double? waste = metrics.Waste is double w ? Math.Round(w, 4) : null;
        double? unspentRate = metrics.UnspentRate is double unspent ? Math.Round(unspent, 4) : null;
        double? tRec = metrics.TRec is double tr ? Math.Round(tr, 3) : null;

        object? llmRecord = summary == null ? null : new
        {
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
        };

        _telemetry.Append(new
        {
            type = "session_summary",
            schema_version = JsonlSchemaVersion,
            session = _options.SessionId,
            arm = _options.Arm.ToString(),
            bot = _options.BotName,
            seed = _options.Seed,
            survived_seconds = Math.Round(survived, 3),
            session_seconds = _options.SessionSeconds,
            censored,
            died = !censored,
            warmup_seconds = _options.WarmupSeconds,
            analysis_seconds = Math.Round(analysisSeconds, 3),
            kills = performance?.TotalKills ?? 0,
            damage_taken = Math.Round(performance?.TotalDamageTaken ?? 0f, 2),
            kills_per_minute = analysisSeconds > 0
                ? Math.Round((performance?.TotalKills ?? 0) / (analysisSeconds / 60.0), 3)
                : 0.0,
            damage_per_minute = analysisSeconds > 0
                ? Math.Round((performance?.TotalDamageTaken ?? 0f) / (analysisSeconds / 60.0), 2)
                : 0.0,
            shots_fired = performance?.ShotsFired ?? 0,
            shots_hit = performance?.ShotsHit ?? 0,
            u_flow = uFlow,
            mae_r = maeR,
            switch_min = switchMinute,
            h_act = Math.Round(metrics.HAct, 4),
            waste = waste,
            unspent_rate = unspentRate,
            spendable_points = Math.Round(metrics.SpendablePoints, 3),
            cooldown_blocked_points = Math.Round(metrics.CooldownBlockedPoints, 3),
            t_rec = tRec,
            t_rec_censored = metrics.TRecCensored,
            analyzed_windows = metrics.AnalyzedWindows,
            ratio_windows = metrics.RatioWindows,
            actions = metrics.Actions,
            llm = llmRecord,
            finished_at = DateTimeOffset.UtcNow.ToString("o")
        });

        GD.Print($"[Experiment] {_options.SessionId}: survived {survived:F1}s (censored: {censored}).");

        _bot?.SetPhysicsProcess(false);
        GetTree().Quit(0);
    }

    private static double? RoundRate(double? value) => value is double rate ? Math.Round(rate, 4) : null;

    private double? HealthRatio()
    {
        if (_health == null || _health.MaxHealth <= 0f) return null;
        return _health.CurrentHealth / _health.MaxHealth;
    }

    private double GameTime => GameManager.Instance?.SessionTime ?? 0.0;

    private void Fail(string message)
    {
        GD.PrintErr($"[Experiment] {message}");
        _finished = true;
        try
        {
            _telemetry?.Append(new
            {
                type = "error",
                session = _options?.SessionId,
                message,
                t = Math.Round(GameTime, 3)
            });
        }
        catch (Exception)
        {
            // The log is best effort when the process is already failing.
        }

        GetTree().Quit(2);
    }
}
