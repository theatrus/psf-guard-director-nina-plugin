namespace PsfGuard.Director.Runtime;

public enum RuntimeState { Stopped, Starting, Ready, Stopping, Faulted }
public sealed record RuntimeStatus(RuntimeState State, string Message, string? RigId = null, Exception? Error = null);

public sealed class RuntimeController : IAsyncDisposable
{
    private readonly string pluginDirectory;
    private readonly string? storageDirectory;
    private readonly string? recoveryDirectory;
    private readonly TimeProvider? recoveryClock;
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private readonly object cancellationLock = new();
    private readonly TimeSpan heartbeatInterval;
    private CancellationTokenSource? runCancellation;
    private Task? run;
    private RuntimeSession? activeSession;
    private RuntimeStatus status = new(RuntimeState.Stopped, "Stopped");
    private bool disposed;
    public RuntimeStatus Status => Volatile.Read(ref status);
    public event EventHandler? StateChanged;

    /// <summary>Instantaneous liveness check, not equipment authority. A restart never revives an earlier Ready status.</summary>
    public bool IsCurrentReadySession(RuntimeStatus expected)
    {
        lock (cancellationLock)
            return expected.State == RuntimeState.Ready && ReferenceEquals(Status, expected)
                && activeSession is { IsReady: true } && runCancellation is { IsCancellationRequested: false };
    }

    public RuntimeController(string pluginDirectory) : this(pluginDirectory, TimeSpan.FromSeconds(5)) { }
    public RuntimeController(string pluginDirectory, string storageDirectory) : this(pluginDirectory, TimeSpan.FromSeconds(5), storageDirectory) { }
    /// <summary>Supply the recovery-event clock when planning uses a different clock.</summary>
    public RuntimeController(string pluginDirectory, string storageDirectory, string recoveryDirectory, TimeProvider? recoveryClock = null)
        : this(pluginDirectory, TimeSpan.FromSeconds(5), storageDirectory, recoveryDirectory, recoveryClock) { }
    internal RuntimeController(string pluginDirectory, TimeSpan heartbeatInterval, string? storageDirectory = null,
        string? recoveryDirectory = null, TimeProvider? recoveryClock = null)
    {
        this.pluginDirectory = pluginDirectory;
        this.heartbeatInterval = heartbeatInterval;
        this.storageDirectory = RuntimeSession.NormalizeStorageDirectory(storageDirectory);
        this.recoveryDirectory = RuntimeSession.NormalizeStorageDirectory(recoveryDirectory);
        this.recoveryClock = recoveryClock;
    }

    public async Task StartAsync(string rigId, CancellationToken token = default)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Status.State == RuntimeState.Ready && Status.RigId == rigId) return;
            await EndRunAsync().ConfigureAwait(false);
            CancellationTokenSource cancellation;
            lock (cancellationLock)
            {
                cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
                runCancellation = cancellation;
            }
            SetStatus(new(RuntimeState.Starting, "Starting runtime", rigId));
            try
            {
                var session = await RuntimeSession.StartAsync(pluginDirectory, rigId, cancellation.Token, storageDirectory, recoveryDirectory, recoveryClock).ConfigureAwait(false);
                activeSession = session;
                SetStatus(new(RuntimeState.Ready, "Ready", rigId));
                run = SuperviseAsync(session, rigId, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                SetStatus(new(RuntimeState.Stopped, "Stopped"));
                await EndRunAsync().ConfigureAwait(false);
            }
            catch (Exception error)
            {
                SetStatus(new(RuntimeState.Faulted, Describe(error), rigId, error));
                await EndRunAsync().ConfigureAwait(false);
            }
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync()
    {
        // Cancellation precedes the lifecycle gate so a starting child cannot
        // hold up a profile change for the entire handshake timeout.
        CancelRun();
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            SetStatus(new(RuntimeState.Stopping, "Stopping runtime", Status.RigId));
            await EndRunAsync().ConfigureAwait(false);
            SetStatus(new(RuntimeState.Stopped, "Stopped"));
        }
        finally { lifecycle.Release(); }
    }

    public Task<PlannerEvaluation> EvaluateAsync(PlannerRequest request, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.EvaluateAsync(request, linked), token);
    public Task<RecoveryResult<RecoveryOpened>> OpenRecoveryAsync(RecoveryIdentity identity, RecoveryPolicy policy, ulong nowMs, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.OpenRecoveryAsync(identity, policy, nowMs, linked), token);
    public Task<RecoveryResult<RecoveryCurrent>> ReadRecoveryAsync(CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReadRecoveryAsync(linked), token);
    public Task<LedgerResult<PlannerDispatchCheck>> CheckQualityProbeAsync(string goal, string attempt,
        ExposureRecipe recipe, DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.CheckQualityProbeAsync(goal, attempt, recipe, constraints, state, linked), token);
    public Task<RecoveryResult<QualityAssessment>> ClassifyQualityAsync(QualityPolicy policy, QualityReference reference,
        QualityFrame frame, QualityMoonlight? moonlight, ulong nowMs, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ClassifyQualityAsync(policy, reference, frame, moonlight, nowMs, linked), token);
    public Task<RecoveryResult<QualityReference>> BuildQualityReferenceAsync(QualityPolicy policy, string id,
        System.Collections.Immutable.ImmutableArray<QualityFrame> frames, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.BuildQualityReferenceAsync(policy, id, frames, linked), token);
    public Task<RecoveryResult<RestartReviewed>> ReviewRestartAsync(RestartReview input, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReviewRestartAsync(input, linked), token);
    public Task<RecoveryResult<RecoveryApplied>> ApplyRecoveryAsync(RecoveryRequest request, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ApplyRecoveryAsync(request, linked), token);
    public Task<RecoveryResult<RecoveryPage>> ReadRecoveryEventsAsync(string nightId, ulong after, int limit = 16, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReadRecoveryEventsAsync(nightId, after, limit, linked), token);
    public Task<LedgerResult<LedgerIdentity>> OpenLedgerAsync(PlannerRequest request, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.OpenLedgerAsync(request, linked), token);
    public Task<LedgerResult<LedgerReservation>> ReserveAsync(string captureId, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReserveAsync(captureId, state, linked), token);
    public Task<LedgerResult<LedgerAttempt>> RecordAsync(string captureId, LedgerEvidence evidence, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.RecordAsync(captureId, evidence, linked), token);
    public Task<LedgerResult<LedgerLookup>> FindAttemptAsync(string captureId, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.FindAttemptAsync(captureId, linked), token);
    public Task<LedgerResult<LedgerEventPage>> ReadEventsAsync(ulong after, int limit = 64, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReadEventsAsync(after, limit, linked), token);
    public Task<LedgerResult<PlannerDecision>> EvaluateLedgerAsync(PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.EvaluateLedgerAsync(state, linked), token);
    public Task<LedgerResult<LedgerLookup>> FindUnresolvedAttemptAsync(CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.FindUnresolvedAttemptAsync(linked), token);
    public Task<LedgerResult<PreparationStarted>> BeginPreparationAsync(string id, PreparationContext context,
        PreparationEstimates estimates, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.BeginPreparationAsync(id, context, estimates, state, linked), token);
    public Task<LedgerResult<PreparationNext>> AdvancePreparationAsync(string id, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.AdvancePreparationAsync(id, state, linked), token);
    public Task<LedgerResult<PreparationRecord>> CompletePreparationAsync(PreparationCompletion completion, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.CompletePreparationAsync(completion, linked), token);
    public Task<LedgerResult<PreparationLookup>> FindPreparationAsync(string id, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.FindPreparationAsync(id, linked), token);
    public Task<LedgerResult<PreparationLookup>> FindActivePreparationAsync(CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.FindActivePreparationAsync(linked), token);
    public Task<LedgerResult<PreparationRecord>> ClosePreparationAsync(string id, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ClosePreparationAsync(id, linked), token);
    public Task<LedgerResult<LedgerReservation>> ReservePreparedAsync(string id, string captureId, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReservePreparedAsync(id, captureId, state, linked), token);
    public Task<LedgerResult<PreparationEventPage>> ReadPreparationEventsAsync(ulong after, int limit = 32, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReadPreparationEventsAsync(after, limit, linked), token);

    public Task<LedgerResult<LedgerIdentity>> OpenProgramAsync(DirectorProgram program, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.OpenProgramAsync(program, state, linked), token);
    public Task<LedgerResult<PreparationStarted>> BeginProgramPreparationAsync(string id, string goalId, ProgramLocalState local,
        PreparationEstimates estimates, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.BeginProgramPreparationAsync(id, goalId, local, estimates, state, linked), token);
    public Task<LedgerResult<PreparationNext>> AdvanceProgramPreparationAsync(string id, DirectorConfiguration configuration, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.AdvanceProgramPreparationAsync(id, configuration, state, linked), token);
    public Task<LedgerResult<LedgerReservation>> ReserveProgramPreparedAsync(string id, string captureId, DirectorConfiguration configuration, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReserveProgramPreparedAsync(id, captureId, configuration, state, linked), token);
    public Task<LedgerResult<CaptureBindingLookup>> FindCaptureBindingAsync(string captureId, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.FindCaptureBindingAsync(captureId, linked), token);

    public Task<LedgerResult<LedgerIdentity>> OpenGeometryAsync(DirectorProgram program, DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.OpenGeometryAsync(program, constraints, state, linked), token);
    public Task<LedgerResult<PlannerDecision>> EvaluateGeometryAsync(DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.EvaluateGeometryAsync(constraints, state, linked), token);
    public Task<LedgerResult<MoonlightCosts>> ReadMoonlightCostsAsync(PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReadMoonlightCostsAsync(state, linked), token);
    public Task<LedgerResult<PreparationStarted>> BeginGeometryPreparationAsync(string id, string goalId, ProgramLocalState local,
        PreparationEstimates estimates, DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.BeginGeometryPreparationAsync(id, goalId, local, estimates, constraints, state, linked), token);
    public Task<LedgerResult<PreparationNext>> AdvanceGeometryPreparationAsync(string id, DirectorConfiguration configuration,
        DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.AdvanceGeometryPreparationAsync(id, configuration, constraints, state, linked), token);
    public Task<LedgerResult<LedgerReservation>> ReserveGeometryPreparedAsync(string id, string captureId, DirectorConfiguration configuration,
        DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.ReserveGeometryPreparedAsync(id, captureId, configuration, constraints, state, linked), token);

    /// <summary>Feasibility only. The original live-session one-shot command is still required.</summary>
    public Task<LedgerResult<PlannerDispatchCheck>> CheckGeometryPendingDispatchAsync(PreparationCommand command,
        DirectorConfiguration configuration, DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.CheckGeometryPendingDispatchAsync(command, configuration, constraints, state, linked), token);
    /// <summary>Feasibility only. Recovered attempts must never authorize another exposure.</summary>
    public Task<LedgerResult<PlannerDispatchCheck>> CheckGeometryCaptureDispatchAsync(string id, LedgerAttempt attempt,
        DirectorConfiguration configuration, DirectorConstraints constraints, PlannerState state, CancellationToken token = default) =>
        RunRequestAsync((session, linked) => session.CheckGeometryCaptureDispatchAsync(id, attempt, configuration, constraints, state, linked), token);

    private async Task<T> RunRequestAsync<T>(Func<RuntimeSession, CancellationToken, Task<T>> request, CancellationToken token)
    {
        await lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var session = activeSession;
            if (Status.State != RuntimeState.Ready || session is null || !session.IsReady)
                throw new IOException("Director runtime is not ready for requests.");
            CancellationToken runToken;
            lock (cancellationLock) runToken = runCancellation!.Token;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, runToken);
            try
            {
                var result = await request(session, linked.Token).ConfigureAwait(false);
                linked.Token.ThrowIfCancellationRequested();
                if (!session.IsReady || Status.State != RuntimeState.Ready)
                    throw new IOException("Director runtime ended during the request.");
                return result;
            }
            catch (Exception error)
            {
                if (!session.IsReady)
                {
                    SetStatus(new(RuntimeState.Faulted, Describe(error), Status.RigId, error));
                    CancelRun();
                }
                throw;
            }
        }
        finally { lifecycle.Release(); }
    }

    private async Task SuperviseAsync(RuntimeSession session, string rigId, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(heartbeatInterval);
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                await session.PingAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { SetStatus(new(RuntimeState.Faulted, Describe(error), rigId, error)); }
        finally
        {
            try
            {
                if (session.IsReady)
                    await session.ShutdownAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception error) { SetStatus(new(RuntimeState.Faulted, Describe(error), rigId, error)); }
            finally
            {
                try { await session.DisposeAsync().ConfigureAwait(false); }
                catch (Exception error)
                {
                    SetStatus(new(RuntimeState.Faulted, Describe(error), rigId, error));
                    // Cleanup failure must remain observable to Stop/Start;
                    // it must not be reported as a successfully stopped child.
                    throw;
                }
            }
            if (Status.State == RuntimeState.Ready)
                SetStatus(new(RuntimeState.Stopped, "Stopped"));
        }
    }

    private void CancelRun()
    {
        lock (cancellationLock) runCancellation?.Cancel();
    }

    private async Task EndRunAsync()
    {
        CancelRun();
        if (run is not null) await run.ConfigureAwait(false);
        run = null;
        activeSession = null;
        lock (cancellationLock)
        {
            runCancellation?.Dispose();
            runCancellation = null;
        }
    }

    private void SetStatus(RuntimeStatus value)
    {
        Volatile.Write(ref status, value);
        // A UI observer must not interrupt ownership/cleanup of the child.
        if (StateChanged is not { } observers) return;
        foreach (EventHandler observer in observers.GetInvocationList())
        {
            try { observer(this, EventArgs.Empty); }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceError("Director state observer failed: {0}", error.GetType().Name);
            }
        }
    }

    private static string Describe(Exception error) => error switch
    {
        FileNotFoundException or DirectoryNotFoundException => "Runtime missing. Reinstall the Director bundle.",
        InvalidDataException => "Runtime verification or protocol failed. Reinstall the matching Director bundle.",
        OperationCanceledException => "Runtime timed out. Stop and start it to retry.",
        _ => "Runtime connection failed. Stop and start it to retry."
    };

    public async ValueTask DisposeAsync()
    {
        CancelRun();
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            await EndRunAsync().ConfigureAwait(false);
            SetStatus(new(RuntimeState.Stopped, "Stopped"));
        }
        finally { lifecycle.Release(); }
    }
}
