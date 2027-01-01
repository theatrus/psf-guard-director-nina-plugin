using System.Collections.Immutable;
using System.ComponentModel.Composition;
using System.IO;
using NINA.Astrometry;
using NINA.Astrometry.Interfaces;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Plugin.Interfaces;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.ViewModel;
using NINA.WPF.Base.Interfaces.Mediator;
using PsfGuard.Director.Plugin.Sequencer;
using PsfGuard.Director.Runtime;

namespace PsfGuard.Director.Plugin.Acquisition;

// Rust selects local work; native sequence slots own target preparation. The
// prepared-target mode remains available for existing single-target sessions.
[Export(typeof(DirectorAcquisition))]
public sealed partial class DirectorAcquisition
{
    /// <summary>
    /// How far a comet may move from the last center before Director centers on
    /// it again: the same 3 arcminutes the pointing check allows.
    /// </summary>
    internal const double CometReaimDegrees = 0.05;
    private readonly IProfileService profiles;
    private readonly ICameraMediator camera;
    private readonly ITelescopeMediator telescope;
    private readonly IFilterWheelMediator filters;
    private readonly ISafetyMonitorMediator safety;
    private readonly IDomeMediator dome;
    private readonly INinaActionFactory? sequenceFactory;
    private readonly IGuiderMediator? guider;
    private readonly IFocuserMediator? focuser;
    private readonly IRotatorMediator? rotator;
    private readonly IFlatDeviceMediator? flatDevice;
    private readonly IMessageBroker? messageBroker;
    private readonly IImagingMediator imaging;
    private readonly IImageSaveMediator saves;
    private readonly IImageHistoryVM history;
    private readonly INighttimeCalculator nighttime;
    private static readonly Guid PluginId = new("03a1d13e-67eb-4e24-a407-82bce7e576a5");
    internal static string StateRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PSFGuardDirector", "acquisition");
    internal string LocalStateRoot { get; init; } = StateRoot;
    internal string? LastRunDirectory { get; private set; }
    internal LedgerIdentity? LastLedger { get; private set; }
    internal DirectorSessionDefaults SessionDefaults => new(profiles);

    [ImportingConstructor]
    public DirectorAcquisition(IProfileService profiles, ICameraMediator camera, ITelescopeMediator telescope,
        IFilterWheelMediator filters, ISafetyMonitorMediator safety, IImagingMediator imaging,
        IImageSaveMediator saves, IImageHistoryVM history, INighttimeCalculator nighttime, IDomeMediator dome,
        INinaActionFactory? sequenceFactory = null, IGuiderMediator? guider = null,
        IFocuserMediator? focuser = null, IRotatorMediator? rotator = null,
        [Import(AllowDefault = true)] IFlatDeviceMediator? flatDevice = null,
        [Import(AllowDefault = true)] IMessageBroker? messageBroker = null)
    {
        this.profiles = profiles; this.camera = camera; this.telescope = telescope; this.filters = filters;
        this.safety = safety; this.imaging = imaging; this.saves = saves; this.history = history; this.nighttime = nighttime;
        this.dome = dome; this.flatDevice = flatDevice;
        this.messageBroker = messageBroker;
        this.sequenceFactory = sequenceFactory; this.guider = guider; this.focuser = focuser; this.rotator = rotator;
    }

    internal static IReadOnlyList<string> PolicyIssues(DirectorSessionOptions options, bool requireEnabled = true)
    {
        var issues = new List<string>();
        if (requireEnabled && !options.EnableAcquisition) issues.Add("Enable acquisition to run this session.");
        if (requireEnabled && options.Enclosure == DirectorEnclosurePolicy.Unconfigured)
            issues.Add("Select an enclosure clearance policy before acquisition.");
        if (requireEnabled && options.Safety == DirectorSafetyPolicy.Attended)
        {
            if (options.AllowSettledRestart) issues.Add("Settled-night restart requires the Require connected safety monitor policy.");
            if (options.Weather == DirectorWeatherPolicy.HoldAndResume) issues.Add("Weather and roof hold with automatic resume requires the Require connected safety monitor policy.");
        }
        if (options.Startup != DirectorOperationOwner.Director || options.Shutdown != DirectorOperationOwner.Director)
            issues.Add("Acquisition requires Director startup and shutdown (unpark/park).");
        return issues;
    }

    internal Task ReportEquipmentAsync(DirectorSessionContainer container, CancellationToken token) => ReportEquipmentCoreAsync(container, token);

    private async Task ReportEquipmentCoreAsync(DirectorSessionContainer container, CancellationToken token, AcquisitionLease? acquisitionOwner = null)
    {
        var options = container.Options.Clone();
        var issues = options.ValidateSettings().Concat(PolicyIssues(options, false)).ToArray();
        if (issues.Length != 0) throw new InvalidOperationException(string.Join(" ", issues));
        using var native = CreateNativeImaging(options);
        native?.CheckEquipment();
        using var owner = acquisitionOwner is null ? new AcquisitionLease(LocalStateRoot) : null;
        acquisitionOwner?.RequireIdle(LocalStateRoot);
        var profile = profiles.ActiveProfile.Id;
        var settings = new PluginOptionsAccessor(profiles, PluginId);
        using var connection = new DirectorConnection(() => profiles.ActiveProfile.Id, () => false,
            () => settings.GetValueString("CoordinatorUrl", ""), _ => { },
            readHttpConsent: () => settings.GetValueString("HttpConsentOrigin", ""));
        var endpoint = connection.ResolvedEndpoint ?? throw new InvalidOperationException("Configure and pair a Director coordinator first.");
        var pairing = connection.ReadPairing() ?? throw new InvalidOperationException("Pairing credentials are unavailable. Re-pair first.");
        ValueTask<string?> Credential(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var current = DirectorCredentialStore.Read(endpoint, profile);
            if (profiles.ActiveProfile.Id != profile || current?.ClientId != pairing.ClientId || current.Binding != pairing.Binding)
                throw new InvalidOperationException("Pairing or profile changed while reporting equipment.");
            return ValueTask.FromResult<string?>(current.Token);
        }
        using var constraints = new NinaConstraintSnapshot(profiles);
        var (constraintBinding, equipmentBinding, configuration) = ReadNativeEquipment(options, profile, pairing.Binding.RigId.ToString("D"), constraints);
        var reader = new NinaEquipmentSnapshot(profiles, camera, filters, telescope);
        var names = reader.ReadFilterNames(equipmentBinding, configuration);
        var defaults = reader.ReadCameraDefaults(equipmentBinding, configuration);
        var report = new DirectorEquipmentReport(endpoint, pairing.Binding, pairing.ClientId, Guid.NewGuid(), configuration, names, defaults,
            checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        container.UpdateDisplay(d => d with { Phase = "Sending equipment settings to PSF Guard", Operation = "" });
        var ack = await report.SubmitAsync(Credential, connection.AllowInsecureHttp, token);
        await Credential(token);
        if (constraints.Refresh(constraintBinding).Revision != equipmentBinding.ConstraintRevision || reader.Read(equipmentBinding).Id != configuration.Id
            || !System.Text.Json.JsonSerializer.Serialize(container.Options).Equals(System.Text.Json.JsonSerializer.Serialize(options), StringComparison.Ordinal))
            throw new InvalidOperationException("Equipment report was received, but local settings changed. Report the current setup again.");
        report.Remember(ack.AcceptedRevision);
        container.UpdateDisplay(d => d with
        {
            Phase = ack.AcceptedRevision is null ? "Equipment reported; waiting for server update" : "Equipment is up to date",
            Rig = pairing.Binding.RigId.ToString("D"),
            Operation = "",
            Connectivity = "Online"
        });
    }

    private (NinaConstraintBinding Constraints, NinaEquipmentBinding Equipment, DirectorConfiguration Configuration) ReadNativeEquipment(
        DirectorSessionOptions options, Guid profile, string rig, NinaConstraintSnapshot constraintsReader)
    {
        var horizon = options.Horizon == DirectorHorizonPolicy.NinaProfile ? profiles.ActiveProfile.AstrometrySettings.HorizonFilePath : null;
        var constraints = new NinaConstraintBinding(profile,
            options.Horizon == DirectorHorizonPolicy.NinaProfile ? NinaHorizonMode.RequiredFile : NinaHorizonMode.FixedMinimum,
            horizon, options.MinimumAltitude,
            options.MeridianExclusion());
        var native = constraintsReader.Refresh(constraints);
        var wheel = profiles.ActiveProfile.FilterWheelSettings.Id;
        var equipment = new NinaEquipmentBinding(profile, rig, native.Revision,
            profiles.ActiveProfile.CameraSettings.Id, wheel == "No_Device" ? null : wheel,
            wheel == "No_Device" ? [new("fixed-filter", null, null)] : profiles.ActiveProfile.FilterWheelSettings.FilterWheelFilters
                .Select(f => new NinaFilterBinding($"filter-{f.Position}", f.Position, f.Name)).ToImmutableArray(),
            options.SlewCenter == DirectorOperationOwner.Director,
            options.Dither == DirectorOperationOwner.Director ? checked((uint)options.DitherEveryExposures) : 0,
            profiles.ActiveProfile.TelescopeSettings.Id,
            NinaNativeImaging.Required(options) ? NinaNativeImaging.ScopeFor(profiles, options) : null);
        return (constraints, equipment, new NinaEquipmentSnapshot(profiles, camera, filters, telescope).Read(equipment));
    }

    internal async Task ExecuteAsync(DirectorSessionContainer container, IProgress<ApplicationStatus> progress, bool attended, CancellationToken token)
    {
        DirectorSessionObservation.Observe(profiles.ActiveProfile.Id, container);
        using var triggerActivity = new NinaTriggerActivity(container);
        using var sessionProgress = new DirectorSessionProgress(container, progress);
        progress = sessionProgress;
        var settingsIssues = container.Options.ValidateSettings().Concat(PolicyIssues(container.Options)).ToArray();
        if (settingsIssues.Length != 0) throw new InvalidOperationException(string.Join(" ", settingsIssues));
        var calibration = new NinaCalibrationSession(profiles, camera, telescope, filters, imaging, saves, history, flatDevice, nighttime, container, progress);
        var eventProfile = profiles.ActiveProfile;
        var eventSettings = new PluginOptionsAccessor(profiles, PluginId);
        await using var schedulerEvents = new DirectorSchedulerEvents(messageBroker,
            () => ReferenceEquals(profiles.ActiveProfile, eventProfile) && eventSettings.GetValueBoolean(DirectorSchedulerEvents.SettingKey, false));
        Exception? failure = null;
        try { await ExecuteSessionAsync(container, progress, attended, calibration, schedulerEvents, token); }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            if (calibration.CameraChanged || calibration.ClosePanelAtEnd)
            {
                try
                {
                    using var cleanup = new CancellationTokenSource(calibration.CleanupTimeout);
                    using var endingOwner = new AcquisitionLease(LocalStateRoot);
                    await calibration.RestoreCameraAsync(endingOwner.CheckClock, cleanup.Token);
                    if (calibration.ClosePanelAtEnd)
                        await calibration.Panel.CloseAsync(endingOwner.CheckClock, progress, cleanup.Token);
                }
                catch (Exception error) when (failure is not null)
                { Logger.Error(error); container.RecordAction("", "Calibration", $"Could not finish calibration cleanup: {error.Message}"); }
            }
        }
    }

    private async Task ExecuteSessionAsync(DirectorSessionContainer container, IProgress<ApplicationStatus> progress, bool attended,
        NinaCalibrationSession calibration, DirectorSchedulerEvents schedulerEvents, CancellationToken token)
    {
        var issues = container.Options.ValidateSettings().Concat(PolicyIssues(container.Options)).ToArray();
        if (issues.Length != 0) throw new InvalidOperationException(string.Join(" ", issues));
        var profileAtStart = profiles.ActiveProfile;
        var unmonitoredProfile = attended && profileAtStart.SafetyMonitorSettings.Id == "No_Device" ? profileAtStart : null;
        var night = Guid.NewGuid().ToString("D");
        var nightStart = checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var nightEnd = checked(nightStart + (ulong)(container.Options.MaximumHours * 3600000));
        var window = new NinaNightWindow(nightStart, nightEnd, TimeProvider.System);
        RecoveryIdentity? restartedNight = null;
        var restartRequested = container.ConsumeRestartRequest();
        var reconcile = true;
        var firstAllocation = true;
        do
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(profiles.ActiveProfile, profileAtStart))
                throw new InvalidOperationException("The N.I.N.A. profile changed. Start a new Director run.");
            using var owner = new AcquisitionLease(LocalStateRoot);
            try
            {
                if (restartRequested)
                {
                    var original = await ReviewRestartAsync(container, token);
                    restartedNight = original;
                    night = original.NightId;
                    window = new(original.StartsAtMs, original.EndsAtMs, TimeProvider.System);
                    restartRequested = false;
                }
                else if (reconcile)
                {
                    await PrepareFreshSessionAsync(container, owner, token);
                    // Fresh startup already delivered saved runs before retiring
                    // the old assignment. Only explicit resume needs the later replay.
                    firstAllocation = false;
                }
                var more = await ExecuteAllocationAsync(container, progress, owner, night, window, firstAllocation, restartedNight, attended, unmonitoredProfile, calibration, schedulerEvents, token);
                firstAllocation = false;
                reconcile = false;
                if (!more) break;
            }
            catch (Exception error) when (container.Options.AutomaticWorkloads && !restartRequested && !token.IsCancellationRequested
                && !window.Ended && container.Options.EnableAcquisition && container.Options.ValidateSettings().Count == 0
                && CanAutomaticallyRecover(error))
            {
                Logger.Error(error);
                var reason = DirectorSessionText.Failure(error);
                container.RecordAction("", "Session", $"{reason} Director will try again in 10 seconds.");
                container.UpdateDisplay(display => display with { Phase = $"{reason} Trying again in 10 seconds.", Operation = "", WaitReason = reason });
                reconcile = true;
                firstAllocation = true;
                restartedNight = null;
                night = Guid.NewGuid().ToString("D");
                await schedulerEvents.WaitingAsync(reason, window.Remaining(TimeSpan.FromSeconds(10)));
                await window.WaitAsync(TimeSpan.FromSeconds(10), token);
            }
        } while (container.Options.AutomaticWorkloads);
    }

    private async Task PrepareFreshSessionAsync(DirectorSessionContainer container, AcquisitionLease owner,
        CancellationToken token)
    {
        owner.RequireIdle(LocalStateRoot);
        var profile = profiles.ActiveProfile.Id;
        var options = container.Options.Clone();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.SaveTimeoutSeconds));
        await Stage("Waiting for the camera to finish", async () =>
        {
            while (camera.GetInfo().IsExposing)
            {
                deadline.Token.ThrowIfCancellationRequested();
                await Task.Delay(250, deadline.Token);
            }
            NinaCaptureAdapter.RequireQuiescent(profiles, camera, profile, profiles.ActiveProfile.CameraSettings.Id);
        });
        await Stage("Stopping mount motion and tracking", () => NinaMountShutdown.StopAndConfirmAsync(profiles, profile,
            telescope, profiles.ActiveProfile.TelescopeSettings.Id, deadline.Token));
        if (profiles.ActiveProfile.GuiderSettings.GuiderName != "No_Guider")
            await Stage("Stopping guiding", () => ConfirmGuiderStoppedAsync(deadline.Token));
        await Stage("Waiting for the focuser and rotator to stop", async () =>
        {
            while (focuser?.GetInfo() is { Connected: true, IsMoving: true }
                || rotator?.GetInfo() is { Connected: true, IsMoving: true })
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (profiles.ActiveProfile.Id != profile) throw new InvalidOperationException("The N.I.N.A. profile changed during session recovery.");
                await Task.Delay(250, deadline.Token);
            }
        });
        if (options.CheckInAtStart)
        {
            try { await Stage("Reporting previous captures to PSF Guard", () => DeliverSavedRunsAsync(container, owner, deadline.Token)); }
            catch (Exception error) when (HistoricalCheckInFailure(error))
            { Logger.Error(error); container.RecordAction("", "Previous captures", "Some saved image records could not be sent. Director will keep them and try again later."); }
        }
        await Stage("Reporting equipment to PSF Guard", () => ReportEquipmentCoreAsync(container, deadline.Token, owner));
        var settings = new PluginOptionsAccessor(profiles, PluginId);
        using var connection = new DirectorConnection(() => profiles.ActiveProfile.Id, () => false,
            () => settings.GetValueString("CoordinatorUrl", ""), _ => { },
            readHttpConsent: () => settings.GetValueString("HttpConsentOrigin", ""));
        var endpoint = connection.ResolvedEndpoint ?? throw new InvalidOperationException("Pair a Director coordinator first.");
        var pairing = connection.ReadPairing() ?? throw new InvalidOperationException("Pairing credentials are unavailable.");
        ValueTask<string?> Credential(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var current = DirectorCredentialStore.Read(endpoint, profile);
            if (profiles.ActiveProfile.Id != profile || current?.Binding != pairing.Binding || current.ClientId != pairing.ClientId)
                throw new InvalidOperationException("Pairing or profile changed during session recovery.");
            return ValueTask.FromResult<string?>(current.Token);
        }
        using var reader = new NinaConstraintSnapshot(profiles);
        var (_, _, configuration) = ReadNativeEquipment(options, profile, pairing.Binding.RigId.ToString("D"), reader);
        using var workloads = new CoordinatorWorkloadClient(LocalStateRoot, endpoint, pairing.Binding, pairing.ClientId,
            configuration, Credential, connection.AllowInsecureHttp, options.LocalTargetScheduling, NinaNativeImaging.Required(options));
        await Stage("Closing the previous assignment in PSF Guard", () => workloads.ReconcileSessionAsync(deadline.Token));
        await Credential(deadline.Token);
        owner.RequireIdle(LocalStateRoot);
        CoordinatorRecoveryHistory.Archive(LocalStateRoot, pairing.Binding.RigId);
        container.RecordAction("", "Session", "Ready to request new work using the latest image counts.");
        container.UpdateDisplay(display => display with { Phase = "Requesting fresh work from PSF Guard", Operation = "", WaitReason = "-" });

        async Task Stage(string action, Func<Task> run)
        {
            container.UpdateDisplay(d => d with { Phase = action, Operation = "", Target = "-", WaitReason = "-" });
            container.RecordAction("", action, "Started");
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var outcome = "Finished";
            try { await run(); }
            catch { outcome = "Failed or interrupted"; throw; }
            finally { container.RecordAction("", action, outcome, (ulong)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
        }
    }

    private Task<CoordinatorRunCheckInProgress> DeliverSavedRunsAsync(DirectorSessionContainer container, AcquisitionLease owner, CancellationToken token)
    {
        container.UpdateDisplay(d => d with { Phase = "Reporting previous captures to PSF Guard", Operation = "", Target = "-" });
        var updates = new InlineProgress<CoordinatorRunCheckInProgress>(p => container.UpdateDisplay(d => d with
        {
            Operation = DirectorCheckInService.DescribeProgress(p),
            QueueDepth = p.CaughtUp ? "0" : "Pending"
        }));
        return new DirectorCheckInService(profiles) { LocalStateRoot = LocalStateRoot }.RunBeforeAcquisitionAsync(owner, updates, token);
    }

    private async Task CheckInSavedRunsAsync(DirectorSessionContainer container, NinaNightWindow window, AcquisitionLease owner, CancellationToken token)
    {
        if (container.Options.CheckInAtStart)
        {
            using var checkInDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            checkInDeadline.CancelAfter(window.Remaining(TimeSpan.FromHours(24)));
            try
            {
                await DeliverSavedRunsAsync(container, owner, checkInDeadline.Token);
            }
            catch (CoordinatorIntakeException e) when (container.Options.AllowOffline && OfflineFailure(e.Failure))
            { Logger.Info("Director saved-run check-in offline; evidence retained."); }
            catch (Exception error) when (HistoricalCheckInFailure(error))
            {
                Logger.Error(error);
                container.RecordAction("", "Previous captures", "Some saved image records could not be sent. Director will keep them and request targets using the latest image counts.");
            }
            catch (OperationCanceledException) when (checkInDeadline.IsCancellationRequested && !token.IsCancellationRequested && window.Ended)
            { Logger.Info("Director night ended during saved-run check-in; undelivered evidence retained."); }
        }
    }

    internal static bool HistoricalCheckInFailure(Exception error) => CoordinatorRunCheckIn.HistoricalFailure(error);

    internal static bool CanAutomaticallyRecover(Exception error) => error is AggregateException aggregate
        ? aggregate.Flatten().InnerExceptions.All(CanAutomaticallyRecover)
        : error is not OperationCanceledException
            && error is not CoordinatorIntakeException
            {
                Failure: CoordinatorIntakeFailure.AuthenticationRequired or CoordinatorIntakeFailure.Forbidden
                    or CoordinatorIntakeFailure.CredentialUnavailable or CoordinatorIntakeFailure.MalformedResponse
                    or CoordinatorIntakeFailure.FutureProgramWindow
            }
            && !error.Data.Contains("DirectorPolicyStop");

    private static InvalidOperationException PolicyStop(string message)
    {
        var error = new InvalidOperationException(message);
        error.Data["DirectorPolicyStop"] = true;
        return error;
    }

    private async Task<bool> ExecuteAllocationAsync(DirectorSessionContainer container, IProgress<ApplicationStatus> progress, AcquisitionLease owner,
        string night, NinaNightWindow window, bool firstAllocation, RecoveryIdentity? restartedNight, bool attended, IProfile? unmonitoredProfile,
        NinaCalibrationSession calibration, DirectorSchedulerEvents schedulerEvents, CancellationToken token)
    {
        var options = container.Options.Clone();
        if (attended != (options.Safety == DirectorSafetyPolicy.Attended))
            throw new InvalidOperationException("The safety policy changed. Start a new Director run.");
        var weatherHolds = options.Weather == DirectorWeatherPolicy.HoldAndResume;
        var issues = options.ValidateSettings().Concat(PolicyIssues(options)).ToArray();
        if (issues.Length != 0) throw new InvalidOperationException(string.Join(" ", issues));
        using var native = CreateNativeImaging(options);
        native?.CheckEquipment();
        NinaNativeImaging.ValidateOwnership(container, options);
        var profile = profiles.ActiveProfile.Id;
        var settings = new PluginOptionsAccessor(profiles, PluginId);
        using var connection = new DirectorConnection(() => profiles.ActiveProfile.Id, () => false,
            () => settings.GetValueString("CoordinatorUrl", ""), _ => { },
            readHttpConsent: () => settings.GetValueString("HttpConsentOrigin", ""));
        var endpoint = connection.ResolvedEndpoint ?? throw new InvalidOperationException("Configure and pair a Director coordinator first.");
        var pairing = connection.ReadPairing() ?? throw new InvalidOperationException("Pairing credentials are unavailable. Re-pair before acquisition.");
        ValueTask<string?> Credential(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var current = DirectorCredentialStore.Read(endpoint, profile);
            if (current?.ClientId != pairing.ClientId || current.Binding != pairing.Binding)
                throw new InvalidOperationException("Pairing changed during acquisition.");
            return ValueTask.FromResult<string?>(current.Token);
        }
        var rig = pairing.Binding.RigId.ToString("D");
        DirectorTarget? target = null;
        // Where the mount was last centered for a comet, in ICRS degrees.
        (double RaDegrees, double DecDegrees)? cometAim = null;
        string? lastLoggedPhase = null;
        var launched = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var interlock = new NinaSafetyInterlock(profiles, safety, TimeProvider.System, unmonitoredProfile);
        using var enclosure = new NinaEnclosureInterlock(profiles, dome, options.Enclosure, TimeProvider.System);
        if (!weatherHolds)
        {
            var startupProfile = profiles.ActiveProfile;
            var monitorId = startupProfile.SafetyMonitorSettings.Id;
            var domeId = startupProfile.DomeSettings.Id;
            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                owner.CheckClock();
                if (window.Ended)
                {
                    Report("Session ended while waiting for safe conditions", null,
                        "The session reached its maximum duration.");
                    return false;
                }
                if (!ReferenceEquals(profiles.ActiveProfile, startupProfile) || startupProfile.Id != profile
                    || startupProfile.SafetyMonitorSettings.Id != monitorId || startupProfile.DomeSettings.Id != domeId
                    || !container.Options.EnableAcquisition || container.Options.Safety != options.Safety
                    || container.Options.Enclosure != options.Enclosure || container.Options.Weather != options.Weather)
                    throw PolicyStop("The N.I.N.A. profile or Director safety settings changed. Start a new session.");

                var monitor = interlock.Read();
                var roof = enclosure.Read();
                if (monitor.Safety == PlannerSafety.Safe && roof.Motion == RecoveryMotion.Permitted) break;
                var message = DirectorSessionText.StartupWait(monitor, roof);
                Report(message.Phase, null, message.Detail);
                await schedulerEvents.WaitingAsync(message.Phase, window.Remaining(TimeSpan.FromSeconds(30)));
                await window.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token);
            }

            interlock.Arm();
            enclosure.Arm();
            if (lastLoggedPhase is not null) Report("Safe to start", null, "-");
        }
        void Interrupt() { if (!weatherHolds) lifetime.Cancel(); }
        using var safetyCancellation = interlock.Interrupted.Register(Interrupt);
        using var enclosureCancellation = enclosure.Interrupted.Register(Interrupt);
        using var operations = new NinaOperationLifetime(lifetime.Token, interlock.Interrupted, enclosure.Interrupted);
        using var constraintsReader = new NinaConstraintSnapshot(profiles);
        var (constraintBinding, equipmentBinding, configuration) = ReadNativeEquipment(options, profile, rig, constraintsReader);
        if (restartedNight is not null && (restartedNight.RigId != rig || restartedNight.ConfigurationId != configuration.Id))
            throw new InvalidOperationException("The rig or configuration changed after restart review.");
        var admittedConstraints = constraintsReader.Refresh(constraintBinding);
        if (admittedConstraints.Revision != equipmentBinding.ConstraintRevision)
            throw new InvalidOperationException("Native constraints changed during admission.");
        var equipmentReader = new NinaEquipmentSnapshot(profiles, camera, filters, telescope);
        var runRoot = Path.Combine(LocalStateRoot, profile.ToString("N"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runRoot);
        var ledgerDirectory = Directory.CreateDirectory(Path.Combine(runRoot, "ledger")).FullName;
        var recoveryDirectory = Path.Combine(LocalStateRoot, "recovery", rig);
        // Once commissioned, a later checkbox change cannot bypass a stored stop.
        var recoveryRequired = options.AllowSettledRestart || weatherHolds || options.RetryFocusAndGuiding || options.Quality != DirectorQualityPolicy.Off || Directory.Exists(recoveryDirectory);
        if (recoveryRequired) Directory.CreateDirectory(recoveryDirectory);
        await using var runtime = recoveryRequired
            ? new RuntimeController(Path.GetDirectoryName(typeof(DirectorPlugin).Assembly.Location)!, ledgerDirectory, recoveryDirectory, TimeProvider.System)
            : new RuntimeController(Path.GetDirectoryName(typeof(DirectorPlugin).Assembly.Location)!, ledgerDirectory);
        runtime.StateChanged += (_, _) =>
        {
            if (runtime.Status is { State: RuntimeState.Faulted, Error: { } error }) Logger.Error(error);
        };
        // Keep recovery storage available during bounded shutdown after session
        // cancellation. Cancellation still aborts startup and every operation.
        using var runtimeLifetime = new CancellationTokenSource();
        using (lifetime.Token.Register(runtimeLifetime.Cancel))
            await runtime.StartAsync(rig, runtimeLifetime.Token);
        Action recoveryCheck = CheckIdleContext;
        NinaSessionRecovery? recovery = recoveryRequired
            ? new(runtime, options, () => new(interlock.ReadCurrent().Safety, enclosure.ReadCurrent().Motion),
                () => recoveryCheck(), message => Report(message, null), TimeProvider.System) : null;
        var mountShutdown = new NinaMountShutdown();
        CoordinatorNightCheckpoint? nightCheckpoint = null;
        var deferRecoveryAdmission = false;
        if (recoveryRequired)
        {
            var prior = (await runtime.ReadRecoveryAsync(lifetime.Token)).Value
                ?? throw new InvalidOperationException("Recovery history is unavailable.");
            if (prior.Record is { } recorded && recorded.Snapshot.Identity.NightId != night && Now() < recorded.Snapshot.Identity.EndsAtMs)
                throw new InvalidOperationException("The previous observing session is recorded; its maximum-duration window has not ended. Reconciliation is required before a new night.");
            // Before any work is available, ordinary setup failures must not
            // create a stopped night. Weather holds still record their budgets
            // immediately, and an existing night keeps every recorded latch.
            deferRecoveryAdmission = prior.Record is null && !weatherHolds;
        }
        using var intake = new CoordinatorAllocationClient(endpoint, Credential, connection.AllowInsecureHttp);
        using var workloads = new CoordinatorWorkloadClient(LocalStateRoot, endpoint, pairing.Binding, pairing.ClientId, configuration, Credential,
            connection.AllowInsecureHttp, options.LocalTargetScheduling, native is not null);
        using var previews = new CoordinatorProgramClient(endpoint, Credential, connection.AllowInsecureHttp);
        var flatCoverage = new DirectorFlatCoverage(LocalStateRoot, endpoint, pairing.Binding, connection.AllowInsecureHttp);
        calibration.AttachCoverage(flatCoverage, CalibrationRotation);
        using var calibrationClient = new CoordinatorCalibrationClient(endpoint, pairing.Binding, flatCoverage, Credential, connection.AllowInsecureHttp);
        DateTimeOffset nextCalibrationRefresh = DateTimeOffset.MinValue;
        CoordinatorAllocation? calibrationFoundWork = null;
        async Task RefreshCalibrationAsync(CancellationToken ct)
        {
            if (!calibration.Enabled || DateTimeOffset.UtcNow < nextCalibrationRefresh) return;
            nextCalibrationRefresh = DateTimeOffset.UtcNow.AddSeconds(30);
            try
            {
                var plan = await RefreshCalibrationPlanAsync(calibrationClient, configuration, ct);
                calibration.SetRecipes(plan.Recipes, configuration);
            }
            catch (CoordinatorIntakeException error) when (error.Failure is CoordinatorIntakeFailure.NotReady || OfflineFailure(error.Failure))
            { calibration.UpdateRecipes(null, configuration); }
        }
        if (window.Ended) return await FinishIdleNightAsync();
        CoordinatorAllocation allocation;
        try
        {
            if (!deferRecoveryAdmission) await AdmitRecoveryAsync();
            if (weatherHolds && !await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync();
            // Native interlocks own cancellation before any network wait. Batch
            // receipts are idempotent if weather interrupts this initial replay.
            if (firstAllocation)
                while (true)
                {
                    try { await CheckInSavedRunsAsync(container, window, owner, operations.Token); break; }
                    catch (OperationCanceledException) when (weatherHolds && operations.Token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                    { if (!await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync(); }
                }
            if (window.Ended) return await FinishIdleNightAsync();
            if (options.AutomaticWorkloads)
            {
                while (true)
                {
                    lifetime.Token.ThrowIfCancellationRequested(); owner.CheckClock();
                    CheckIdleContext();
                    if (window.Ended) return await FinishIdleNightAsync();
                    if (weatherHolds && !await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync();
                    try
                    {
                        Report("Requesting work from PSF Guard", "Online", "-");
                        var result = calibrationFoundWork is { } ready
                            ? new CoordinatorWorkloadResult(ready, 0) : await workloads.RequestAsync(operations.Token);
                        calibrationFoundWork = null;
                        if (result.Allocation is not null) { allocation = result.Allocation; break; }
                        Report("Waiting for PSF Guard to assign more images", "Online");
                        await WaitIdleAsync(TimeSpan.FromSeconds(result.RetryAfterSeconds));
                    }
                    catch (CoordinatorIntakeException e) when (options.AllowOffline && OfflineFailure(e.Failure))
                    {
                        Report("Offline; waiting for workload authority", "Offline");
                        await WaitIdleAsync(TimeSpan.FromSeconds(30));
                    }
                    catch (OperationCanceledException) when (weatherHolds && operations.Token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                    {
                        if (!await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync();
                    }
                }
            }
            else
            {
                Report("Reading issued allocation", "Online");
                while (true)
                {
                    try { allocation = await intake.ReadAsync(pairing.Binding, pairing.ClientId, configuration, operations.Token); break; }
                    catch (OperationCanceledException) when (weatherHolds && operations.Token.IsCancellationRequested && !lifetime.IsCancellationRequested)
                    { if (!await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync(); }
                }
            }
            // A slow coordinator response cannot start a grant after the night.
            // Leave that unstarted grant outstanding; never report it as completed.
            if (window.Ended) return await FinishIdleNightAsync();
            if (weatherHolds && !await AdmitIdleWeatherAsync()) return await FinishIdleNightAsync();
        }
        catch (Exception error)
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var errors = new List<Exception> { error };
            try { await StopIdleEquipmentAsync(cleanup.Token); }
            catch (Exception stopError) { errors.Add(stopError); }
            try { if (recovery?.Record is not null) await recovery.StopAsync(cleanup.Token); }
            catch (Exception recordError) { errors.Add(recordError); }
            if (errors.Count == 1 && options.OnAbort == DirectorAbortPolicy.ParkMount
                && enclosure.Read().Motion == RecoveryMotion.Permitted && mountShutdown.CanResumeWeather)
            {
                RecoveryIssued? permit = null;
                try
                {
                    permit = recovery is null ? null : await recovery.BeginParkAsync(cleanup.Token);
                    enclosure.Arm();
                    await mountShutdown.ParkAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!, enclosure.Read,
                        enclosure.Interrupted, progress, cleanup.Token);
                    if (permit is not null) await recovery!.FinishParkAsync(permit, RecoveryParkResult.Parked, cleanup.Token);
                }
                catch (Exception parkError)
                {
                    errors.Add(parkError);
                    if (permit is not null)
                        try { await recovery!.FinishParkAsync(permit, RecoveryParkResult.Uncertain, cleanup.Token); }
                        catch (Exception recordError) { errors.Add(recordError); }
                }
            }
            Report(error is OperationCanceledException && token.IsCancellationRequested && errors.Count == 1
                ? "Session stopped" : $"Could not start the assigned work. {DirectorSessionText.Failure(error)}", null);
            if (errors.Count > 1) throw new AggregateException("Workload admission and shutdown failed.", errors);
            throw;
        }

        async Task AdmitRecoveryAsync()
        {
            if (recovery is null) return;
            await recovery.AdmitAsync(rig, configuration.Id, night, window.Start, window.End, lifetime.Token);
            if (options.AllowSettledRestart)
            {
                nightCheckpoint = new(recoveryDirectory, recovery.Record!.Snapshot.Identity,
                    RestartScope(pairing.Binding, pairing.ClientId, endpoint, configuration.Id, options));
                if (recovery.NewlyAdmitted) nightCheckpoint.Begin();
                else nightCheckpoint.RequireIdle();
            }
        }

        void CheckIdleContext()
        {
            lifetime.Token.ThrowIfCancellationRequested(); owner.CheckClock();
            if (profiles.ActiveProfile.Id != profile || runtime.Status.State != RuntimeState.Ready
                || equipmentReader.Read(equipmentBinding).Id != configuration.Id
                || constraintsReader.Refresh(constraintBinding).Revision != equipmentBinding.ConstraintRevision
                || !System.Text.Json.JsonSerializer.Serialize(container.Options).Equals(System.Text.Json.JsonSerializer.Serialize(options), StringComparison.Ordinal))
                throw new InvalidOperationException("Workload request context changed.");
        }
        async Task WaitIdleAsync(TimeSpan duration)
        {
            var end = DateTimeOffset.UtcNow + duration;
            await schedulerEvents.WaitingAsync(container.CurrentDisplay.Phase, window.Remaining(duration));
            var pollAt = DateTimeOffset.UtcNow.AddSeconds(30);
            while (!window.Ended && DateTimeOffset.UtcNow < end)
            {
                CheckIdleContext();
                if (weatherHolds && !await AdmitIdleWeatherAsync()) return;
                await RefreshCalibrationAsync(lifetime.Token);
                if (calibration.Enabled)
                {
                    await StopIdleEquipmentAsync(lifetime.Token);
                    if (await calibration.RunOneAsync(false, async ct =>
                    {
                        if (window.Ended || interlock.ReadCurrent().Safety != PlannerSafety.Safe || enclosure.ReadCurrent().Motion != RecoveryMotion.Permitted) return false;
                        if (DateTimeOffset.UtcNow >= pollAt)
                        {
                            var fresh = await workloads.RequestAsync(ct);
                            calibrationFoundWork = fresh.Allocation;
                            pollAt = DateTimeOffset.UtcNow.AddSeconds(Math.Min(fresh.RetryAfterSeconds, 30));
                        }
                        return calibrationFoundWork is null;
                    }, CheckIdleContext, lifetime.Token))
                    {
                        if (calibrationFoundWork is not null) return;
                        continue;
                    }
                }
                await window.WaitAsync(TimeSpan.FromMilliseconds(250), lifetime.Token);
            }
        }
        async Task StopIdleEquipmentAsync(CancellationToken ct)
        {
            await NinaMountShutdown.StopAndConfirmAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!, ct);
            using var stopped = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stopped.CancelAfter(TimeSpan.FromSeconds(15));
            if (guider?.GetInfo().Connected == true)
            {
                await ConfirmGuiderStoppedAsync(stopped.Token);
            }
        }
        async Task<bool> AdmitIdleWeatherAsync()
        {
            CheckIdleContext();
            if (window.Ended) return false;
            var clear = interlock.ReadCurrent().Safety == PlannerSafety.Safe && enclosure.ReadCurrent().Motion == RecoveryMotion.Permitted;
            if (clear && recovery!.Record!.Snapshot.Phase is RecoveryPhase.Acquiring
                && !interlock.Interrupted.IsCancellationRequested && !enclosure.Interrupted.IsCancellationRequested)
            { interlock.Arm(); enclosure.Arm(); return true; }
            Report("Weather/roof hold; stopping idle equipment", null);
            await StopIdleEquipmentAsync(lifetime.Token);
            await recovery!.InterruptWeatherAsync(enclosure.ReadCurrent().Motion != RecoveryMotion.Permitted, lifetime.Token);
            if (camera.GetInfo().IsExposing || !mountShutdown.CanResumeWeather)
                throw new InvalidOperationException("Idle weather hold requires quiescent equipment.");
            if (options.OnAbort == DirectorAbortPolicy.ParkMount && enclosure.Read().Motion == RecoveryMotion.Permitted)
            {
                enclosure.Arm();
                await mountShutdown.ParkAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!, enclosure.Read,
                    enclosure.Interrupted, progress, lifetime.Token);
            }
            var safetyRevision = interlock.RefusalRevision;
            var enclosureRevision = enclosure.RefusalRevision;
            while (true)
            {
                CheckIdleContext();
                if (window.Ended) return false;
                if (safetyRevision != interlock.RefusalRevision || enclosureRevision != enclosure.RefusalRevision)
                    await recovery.InterruptWeatherAsync(enclosureRevision != enclosure.RefusalRevision, lifetime.Token);
                safetyRevision = interlock.RefusalRevision; enclosureRevision = enclosure.RefusalRevision;
                await recovery.ObserveWeatherAsync(lifetime.Token);
                if (recovery.Record!.Snapshot.Phase is not RecoveryPhase.WeatherHolding held)
                    throw new InvalidOperationException("Idle weather hold exhausted its observing-night budget.");
                var remaining = held.StableSinceMs is { } since ? Math.Max(0, options.StableSafeSeconds - ((double)Now() - since) / 1000) : options.StableSafeSeconds;
                container.UpdateDisplay(d => d with
                {
                    Operation = "",
                    WaitReason = $"Weather hold {recovery.Record.Snapshot.WeatherInterruptions}/{options.MaximumWeatherInterruptions}; {Math.Ceiling(recovery.Record.Snapshot.WeatherHoldMs / 1000d)} s used"
                });
                Report(held.StableSinceMs is null ? "Weather/roof hold; waiting for Safe/Open before workload" : $"Idle weather hold; stable Safe/Open in {Math.Ceiling(remaining)} s", null);
                await schedulerEvents.WaitingAsync("Waiting for safe weather and an open enclosure", window.Remaining(TimeSpan.FromSeconds(30)));
                if (held.StableSinceMs is not null && remaining <= 0)
                {
                    NinaCaptureAdapter.RequireQuiescent(profiles, camera, profile, equipmentBinding.CameraDeviceId);
                    await recovery.ResumeWeatherAsync(lifetime.Token, idle: true);
                    interlock.Rearm(safetyRevision); enclosure.Rearm(enclosureRevision);
                    operations.Renew(lifetime.Token, interlock.Interrupted, enclosure.Interrupted);
                    container.UpdateDisplay(d => d with { WaitReason = "-" });
                    Report("Weather cleared; requesting fresh work", null);
                    return true;
                }
                await RefreshCalibrationAsync(lifetime.Token);
                if (held.StableSinceMs is null && await calibration.RunOneAsync(true, async ct =>
                {
                    if (window.Ended) return false;
                    await recovery.ObserveWeatherAsync(ct);
                    return recovery.Record!.Snapshot.Phase is RecoveryPhase.WeatherHolding { StableSinceMs: null };
                }, CheckIdleContext, lifetime.Token)) continue;
                await window.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token);
            }
        }

        async Task<bool> FinishIdleNightAsync()
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var motionBlocked = weatherHolds && enclosure.Read().Motion != RecoveryMotion.Permitted;
            NinaSessionRecovery? endingRecovery = recoveryRequired
                ? new(runtime, options, () => new(interlock.Read().Safety, enclosure.Read().Motion), () => { }, _ => { }, TimeProvider.System) : null;
            var errors = new List<Exception>();
            try { if (endingRecovery is not null) await endingRecovery.EndNightAsync(cleanup.Token, night, motionBlocked); }
            catch (Exception error) { errors.Add(error); }
            try
            {
                using var guideStop = CancellationTokenSource.CreateLinkedTokenSource(cleanup.Token);
                guideStop.CancelAfter(TimeSpan.FromSeconds(15));
                if (native is not null) await native.StopGuidingAsync(progress, guideStop.Token).WaitAsync(guideStop.Token);
            }
            catch (Exception error) { errors.Add(error); }
            RecoveryIssued? permit = null;
            try { if (endingRecovery is not null) permit = await endingRecovery.BeginParkAsync(cleanup.Token); }
            catch (Exception error) { errors.Add(error); }
            try
            {
                if (motionBlocked) await NinaMountShutdown.StopAndConfirmAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!, cleanup.Token);
                else await mountShutdown.ParkAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!,
                    enclosure.Read, enclosure.Interrupted, progress, cleanup.Token);
                if (permit is not null) await endingRecovery!.FinishParkAsync(permit, RecoveryParkResult.Parked, cleanup.Token);
            }
            catch (Exception error)
            {
                errors.Add(error);
                if (permit is not null)
                    try { await endingRecovery!.FinishParkAsync(permit, RecoveryParkResult.Uncertain, cleanup.Token); }
                    catch (Exception journalError) { errors.Add(journalError); }
            }
            if (errors.Count != 0) throw new AggregateException("Night-end shutdown failed; review required.", errors);
            lifetime.Token.ThrowIfCancellationRequested();
            Report(motionBlocked ? "Night ended; tracking off; enclosure blocks parking" : "Night ended; parked", null);
            return false;
        }

        var program = allocation.Envelope.Snapshot.Program;
        calibration.UpdateRecipes(program, configuration);
        if (program.Targets.IsEmpty || !options.LocalTargetScheduling && program.Targets.Length != 1
            || program.Targets.Any(t => t.PositionAngleMas is not null) && (native?.RotatorConnected != true || !program.Configuration.EnableSlewCenter)
            || options.Dither == DirectorOperationOwner.Sequence && program.Recipes.Any(r => r.DitherOverride is > 0))
            throw new InvalidOperationException("The allocation exceeds this mode's target, rotation or sequence-owned preparation capabilities.");
        DirectorPointing? previousPointing = null;
        var targetContexts = new Dictionary<string, NinaTargetContainer>(StringComparer.Ordinal);
        var filterCounts = new Dictionary<string, uint>(StringComparer.Ordinal);
        var assignment = program.Assignment;
        var planningNightEnd = window.EndOn(allocation.PlanningNowMs);
        var orientation = NinaEarthOrientation.Read(NinaEarthOrientation.DatabasePath, assignment.ValidFromMs, assignment.ExpiresAtMs, lifetime.Token,
            NinaEarthOrientation.SearchMargins(assignment, options.MeridianExclusion()));
        var inputs = new NinaGeometryInputs(1, options.MaximumAltitude, orientation.Orientation,
            assignment.Goals.Select(g => new DirectorGoalLimits(g.Id, options.MinimumAltitude, options.MaximumAltitude, 0)).ToImmutableArray());
        var geometry = new NinaGeometrySnapshot(constraintsReader, equipmentReader);
        new CoordinatorAllocationCache(runRoot, endpoint, pairing.Binding, pairing.ClientId, configuration, connection.AllowInsecureHttp)
            .Store(allocation, allocation.PlanningNowMs);
        LastRunDirectory = runRoot;
        Task? watchdog = null;
        Task? constraintWatchdog = null;
        Task? telemetryTask = null;
        Task? checkpointTask = null;
        using var background = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        using var checkpointWake = new SemaphoreSlim(0, 1);
        using var checkpointDelivery = new SemaphoreSlim(1, 1);
        var priorityPollRequested = 0;
        NinaTargetContainer? context = null;
        CoordinatorCheckpointClient? checkpoint = null;
        CoordinatorCheckpointClient? operationCheckpoint = null;
        CoordinatorSessionReporter? telemetry = null;
        Exception? executionError = null;
        Exception? reportingError = null;
        Exception? shutdownError = null;
        Exception? constraintError = null;
        var released = false;
        var priorityRefresh = 0;
        var terminalFailed = false;
        var archive = new CoordinatorRunArchive(runRoot, endpoint, pairing.Binding, pairing.ClientId, connection.AllowInsecureHttp);
        try
        {
            Check();
            if (deferRecoveryAdmission) await AdmitRecoveryAsync();
            if (recoveryRequired)
            {
                recoveryCheck = () =>
                    {
                        Check(); CheckPointing(); if (camera.GetInfo().IsExposing || telescope.GetInfo().AtPark || telescope.GetInfo().Slewing)
                            throw new InvalidOperationException("Equipment is not quiescent for recovery.");
                    };
                if (native is not null && options.RetryFocusAndGuiding)
                {
                    native.Recovery = recovery;
                    native.SelectedTargetId = () => target?.Id ?? throw new InvalidOperationException("No recovery target.");
                }
            }
            var snapshot = Snapshot();
            owner.BeginExecution();
            var ledger = Require(await runtime.OpenGeometryAsync(program, snapshot.Constraints, snapshot.State, lifetime.Token));
            LastLedger = ledger;
            nightCheckpoint?.MarkDispatched(Path.GetFileName(runRoot));
            archive.Store(new(allocation.Envelope, snapshot.Constraints, snapshot.State, ledger,
                options.AutomaticWorkloads, options.LocalTargetScheduling));
            // Server accepts this only once. Nothing on disk can replay this permit.
            await intake.StartOnceAsync(pairing.Binding, pairing.ClientId, allocation, ledger, lifetime.Token);
            Volatile.Write(ref launched, true);
            watchdog = WatchdogAsync();
            constraintWatchdog = Task.Run(ConstraintWatchdogAsync);
            checkpoint = new(runRoot, endpoint, pairing.Binding, ledger, Credential, connection.AllowInsecureHttp);
            operationCheckpoint = new(runRoot, endpoint, pairing.Binding, ledger, Credential, connection.AllowInsecureHttp, CoordinatorEventFeed.Preparation);
            telemetry = new CoordinatorSessionReporter(endpoint, pairing.Binding, Credential, connection.AllowInsecureHttp);
            if (options.LiveStatus) telemetryTask = TelemetryAsync(telemetry, ledger.LedgerId);
            var hooks = new NinaSessionHooks(container, TimeProvider.System, native is null ? null : native.ConfigureTargetSetup);
            native?.Install(container);
            if (options.CheckInAtStart) await CheckIn();
            // Only this adapter's own saved science lights reach the upload queue.
            var uploadDestination = new DirectorUploadDestination(endpoint, pairing.Binding, connection.AllowInsecureHttp);
            void QueueUpload(CaptureEvidence saved)
            {
                if (profiles.ActiveProfile.Id == profile
                    && settings.GetValueBoolean(DirectorImageUploads.SettingKey, DirectorImageUploads.DefaultEnabled))
                    DirectorImageUploads.Queue.Offer(uploadDestination, saved.SavedPath!, saved.Intent.CaptureId.ToString("D"));
            }
            using var adapter = new NinaCaptureAdapter(profiles, camera, imaging, saves, history, Path.Combine(runRoot, "journal"),
                TimeSpan.FromSeconds(options.SaveTimeoutSeconds), TimeProvider.System, QueueUpload)
            { CollectQuality = options.Quality != DirectorQualityPolicy.Off };
            var qualityStore = options.Quality == DirectorQualityPolicy.Off ? null : new QualityReferenceStore(Path.Combine(recoveryDirectory, "quality"), night, runtime);
            var capture = new NinaProgramCapture(equipmentReader, camera, filters, adapter);
            var preparation = new NinaPreparationItems(profiles, camera, filters, equipmentReader, allocation.PlanningClock, telescope,
                TimeSpan.FromSeconds(options.HookTimeoutSeconds));
            var dispatch = new NinaGeometryDispatch(runtime, Snapshot, Check,
                refreshRecovery: recovery is null ? null : ct => recovery.RefreshAsync(ct));
            var interruptedSequenceTrigger = false;
            var pointingRecovery = new NinaPointingRecovery();
            var nextCheckIn = DateTimeOffset.UtcNow;
            long? lastWaitingRefresh = null;
            if (options.CheckInMode == DirectorCheckInMode.Live) checkpointTask = CheckpointPumpAsync();
            while (true)
            {
                var canRepairPointing = false;
                string? pointingCaptureId = null;
                try
                {
                    if (WeatherInterrupted()) await HoldWeatherAsync();
                    if (window.Ended) break;
                    Check();
                    if (window.Ended) break;
                    if (recovery is not null && !await recovery.RefreshAsync(lifetime.Token, allowNightEnd: true)) break;
                    if (Volatile.Read(ref priorityRefresh) != 0)
                    {
                        Report("Plans changed. Requesting updated work from PSF Guard", "Online");
                        break;
                    }
                    await RefreshCalibrationAsync(operations.Token);
                    var current = Snapshot();
                    if (window.Ended) break;
                    var decision = Require(await runtime.EvaluateGeometryAsync(current.Constraints, current.State, lifetime.Token));
                    var message = DirectorSessionText.ForDecision(decision);
                    if (lastLoggedPhase != message.Phase) Logger.Debug($"Director planner decision: {decision.Action}, {decision.Reason}.");
                    if (program.Recipes.Any(r => r.Moonlight is not null)
                        && (decision.Action == PlannerAction.Acquire || decision.Reason == "moon_avoidance"))
                    {
                        // An explanation only: without one the decision stands.
                        var costs = (await runtime.ReadMoonlightCostsAsync(current.State, lifetime.Token)).Value?.Costs ?? [];
                        if (DirectorSessionText.Moonlight(costs, decision.GoalId, FilterOf) is { } cost) message.Detail = cost;
                    }
                    Report(message.Phase, null, message.Detail);
                    if (decision.Action == PlannerAction.Complete)
                    {
                        if (context is not null && decision.Reason != "observing_night_ended") await hooks.TargetCompletedAsync(progress, operations.Token);
                        break;
                    }
                    if (decision.Action == PlannerAction.Wait && decision.Reason == "pending_assessment") break;
                    if (calibration.FlatsDue && decision.Action is PlannerAction.Acquire or PlannerAction.Wait)
                    {
                        await StopIdleEquipmentAsync(operations.Token);
                        if (await calibration.RunOneAsync(false, ct => Task.FromResult(!window.Ended && !WeatherInterrupted()), Check, operations.Token))
                        { previousPointing = null; continue; }
                    }
                    if (decision.Action == PlannerAction.Wait)
                    {
                        await schedulerEvents.WaitingAsync(message.Phase, window.Remaining(TimeSpan.FromSeconds(30)));
                        if (DateTimeOffset.UtcNow >= nextCheckIn)
                        {
                            QueueCheckIn();
                            nextCheckIn = DateTimeOffset.UtcNow.AddMinutes(options.CheckInMinutes);
                        }
                        if (options.ParkOnWait)
                        {
                            if (native is not null) await native.StopGuidingAsync(progress, operations.Token);
                            await Park(lifetime.Token);
                        }
                        // Waiting for geometry must not hide newly activated plans
                        // until the held assignment ends. This read-only poll also
                        // works when capture delivery is deferred. The normal
                        // handoff below delivers saved images before requesting work.
                        if (options.AutomaticWorkloads && (lastWaitingRefresh is null
                            || TimeProvider.System.GetElapsedTime(lastWaitingRefresh.Value) >= TimeSpan.FromSeconds(30)))
                        {
                            lastWaitingRefresh = TimeProvider.System.GetTimestamp();
                            await RefreshWorkAsync(operations.Token, waiting: true);
                            if (Volatile.Read(ref priorityRefresh) != 0) continue;
                        }
                        await RefreshCalibrationAsync(operations.Token);
                        if (calibration.Enabled)
                        {
                            await StopIdleEquipmentAsync(operations.Token);
                            if (await calibration.RunOneAsync(false, async ct =>
                            {
                                if (window.Ended || WeatherInterrupted()) return false;
                                if (lastWaitingRefresh is null || TimeProvider.System.GetElapsedTime(lastWaitingRefresh.Value) >= TimeSpan.FromSeconds(30))
                                {
                                    lastWaitingRefresh = TimeProvider.System.GetTimestamp();
                                    await RefreshWorkAsync(ct, waiting: true);
                                }
                                var state = Snapshot();
                                var next = Require(await runtime.EvaluateGeometryAsync(state.Constraints, state.State, ct));
                                return next.Action == PlannerAction.Wait && Volatile.Read(ref priorityRefresh) == 0;
                            }, Check, operations.Token)) { previousPointing = null; continue; }
                        }
                        await hooks.WaitAsync(ct => window.WaitAsync(TimeSpan.FromSeconds(5), ct), progress, operations.Token);
                        // Waiting ends the target visit, so re-enter its setup on
                        // the next core selection even if the mount has not moved.
                        previousPointing = null;
                        continue;
                    }
                    if (decision.Action != PlannerAction.Acquire || decision.GoalId is null)
                        throw new InvalidOperationException(message.Detail == "-" ? message.Phase : message.Detail);
                    // Resolve the core's choice, never sort targets in the adapter.
                    var selected = program.Bindings.Single(b => b.GoalId == decision.GoalId);
                    target = program.Targets.Single(t => t.Id == selected.TargetId);
                    if (target.Moves && !configuration.EnableSlewCenter)
                        throw PolicyStop($"{target.Name} moves against the stars. Set Slew and center to Director defaults in the Director Session, so each visit centers on where it is then.");
                    if (!targetContexts.TryGetValue(target.Id, out context))
                    {
                        context = new NinaTargetContainer(profiles, profile, target, nighttime.Calculate(), TimeProvider.System, allocation.PlanningNowMs);
                        context.AttachNewParent(container);
                        targetContexts.Add(target.Id, context);
                    }
                    var selectedTarget = target;
                    var selectedContext = context;
                    container.ShowSky(context.Target.DeepSkyObject, context.NighttimeData);
                    var newTarget = previousPointing?.Target.Id != target.Id;
                    if (newTarget) cometAim = null;
                    // Centering and autofocus also take light exposures.
                    await calibration.PrepareLightsAsync(Check, operations.Token);
                    current = Snapshot();
                    var id = Guid.NewGuid().ToString("D");
                    var begin = await runtime.BeginGeometryPreparationAsync(id, decision.GoalId,
                        new(configuration, previousPointing, telescope.GetInfo().AtPark,
                            native?.RotatorConnected == true && target.PositionAngleMas is not null,
                            filterCounts.GetValueOrDefault(program.Recipes.Single(r => r.Id == selected.RecipeId).FilterId)),
                        new(30000, native is not null && configuration.EnableSlewCenter ? 60000UL : 0,
                            options.Focus == DirectorOperationOwner.Director ? 120000UL : 0,
                            configuration.DitherEvery > 0 ? 30000UL : 0, 10000, 1000, 5000), current.Constraints, current.State, lifetime.Token);
                    if (begin.Error == LedgerError.PreparationNotSelected)
                    {
                        // No operation was issued. Conditions/time can change
                        // between selection and preparation admission.
                        Report("Reevaluating local work", null);
                        await window.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token);
                        continue;
                    }
                    var began = Require(begin);
                    if (!began.Created) throw new InvalidOperationException("Preparation is not new.");
                    var recipe = program.Recipes.Single(r => r.Id == selected.RecipeId);
                    var selectedGoal = assignment.Goals.Single(g => g.Id == decision.GoalId);
                    var planningNow = allocation.PlanningNowMs;
                    var eligibleEnd = selectedGoal.EligibleWindows.Where(w => w.StartMs <= planningNow && w.EndMs > planningNow)
                        .Select(w => w.EndMs).DefaultIfEmpty(assignment.ExpiresAtMs).Min();
                    var eventEnd = Math.Min(eligibleEnd, assignment.ExpiresAtMs);
                    await schedulerEvents.TargetStartingAsync(target, recipe,
                        allocation.Envelope.Snapshot.Links.Single(l => l.GoalId == decision.GoalId).ProjectName,
                        equipmentBinding.Filters.Single(f => f.Id == recipe.FilterId).ExpectedName ?? "Light",
                        DateTimeOffset.UtcNow + window.Remaining(TimeSpan.FromMilliseconds(eventEnd > planningNow ? eventEnd - planningNow : 0)), planningNow);
                    var reselect = false;
                    while (true)
                    {
                        if (recovery is not null) await recovery.RefreshAsync(lifetime.Token);
                        current = Snapshot();
                        var next = Require(await runtime.AdvanceGeometryPreparationAsync(id, current.Configuration, current.Constraints, current.State, lifetime.Token));
                        if (next is PreparationNext.ReadyToReserve) break;
                        if (next is PreparationNext.Decision stopped && CanReselect(stopped.Value, program.Recipes.Any(r => r.WaitsForMoon)))
                        {
                            // A clean boundary is not an uncertain hardware result.
                            // Close the unused preparation and ask Rust for work again.
                            Require(await runtime.ClosePreparationAsync(id, lifetime.Token));
                            reselect = true;
                            break;
                        }
                        if (next is not PreparationNext.Run) throw new InvalidOperationException("Target setup could not finish. Director must check equipment before retrying.");
                        var block = TargetBlock();
                        var operationName = DirectorSessionText.OperationName(((PreparationNext.Run)next).Command.Operation);
                        container.UpdateDisplay(d => d with { Phase = "Preparing target", Target = selectedTarget.Name, Goal = decision.GoalId, Operation = operationName });
                        container.RecordAction(selectedTarget.Name, operationName, "Started");
                        var issued = preparation.Create(next, program, equipmentBinding, dispatch.Pending(next, () =>
                            { native?.CheckTriggers(); block.ValidateContext(); }),
                            async (p, ct) =>
                            {
                                container.UpdateDisplay(d => d with { Phase = "Preparing target", Target = selectedTarget.Name, Goal = decision.GoalId, Operation = "Target setup" });
                                await hooks.SelectTargetAsync(selectedTarget.Id, selectedContext, p, ct);
                                Check(); CheckPointing();
                                if (previousPointing?.Target.Id != selectedTarget.Id) filterCounts.Clear();
                                previousPointing = new(configuration.Id, selectedTarget);
                            }, native is null ? null : (operation, p, ct) => native.PrepareAsync(operation, block, p, ct));
                        try { await RunItem(block, issued.Item, operations.Token); }
                        catch (Exception error) when (pointingRecovery.HasAttempted && !operations.Token.IsCancellationRequested
                            && next is PreparationNext.Run { Command.Operation: PreparationOperation.Center })
                        {
                            throw PolicyStop($"Recentering the target failed. {DirectorSessionText.Failure(error)} Check the mount and plate solving before restarting.");
                        }
                        finally
                        {
                            if (issued.Fence.Completion is { } completed)
                            {
                                Require(await runtime.CompletePreparationAsync(completed, CancellationToken.None));
                                QueueCheckIn(refreshPriority: false);
                                container.RecordAction(selectedTarget.Name, operationName, completed.Outcome.GetType().Name, completed.ElapsedMs);
                            }
                            else container.RecordAction(selectedTarget.Name, operationName, "Not dispatched");
                        }
                        if (issued.Fence.Completion?.Outcome is not PreparationOutcome.Succeeded)
                            throw new InvalidOperationException("Native preparation failed.");
                        if (selectedTarget.Moves && next is PreparationNext.Run { Command.Operation: PreparationOperation.Center })
                        {
                            NinaSequencerDispatcher.Invoke(() => selectedContext.AdoptCometCenter(block));
                            cometAim = block.Aim;
                        }
                        if (next is PreparationNext.Run { Command.Operation: PreparationOperation.Dither })
                            filterCounts[program.Recipes.Single(r => r.Id == selected.RecipeId).FilterId] = 0;
                    }
                    if (reselect) continue;
                    if (Volatile.Read(ref priorityRefresh) != 0)
                    {
                        // Preparation is settled and no capture was reserved.
                        // Close it before yielding instead of starting another sub.
                        Require(await runtime.ClosePreparationAsync(id, lifetime.Token));
                        continue;
                    }
                    canRepairPointing = true;
                    // Use the same bounded recenter path before reservation and at dispatch.
                    CheckPointing(beforeExposure: true);
                    if (options.CheckInOnTarget && newTarget) QueueCheckIn();
                    if (recovery is not null) await recovery.RefreshAsync(lifetime.Token);
                    current = Snapshot();
                    var captureId = Guid.NewGuid().ToString("D");
                    var reservation = Require(await runtime.ReserveGeometryPreparedAsync(id, captureId, current.Configuration, current.Constraints, current.State, lifetime.Token));
                    if (reservation.Kind == ReservationKind.Decision && CanReselect(reservation.Decision, program.Recipes.Any(r => r.WaitsForMoon)))
                    {
                        Require(await runtime.ClosePreparationAsync(id, lifetime.Token));
                        continue;
                    }
                    if (reservation.Kind != ReservationKind.Created) throw new InvalidOperationException("Capture reservation is not newly authorized.");
                    pointingCaptureId = captureId;
                    var binding = Require(await runtime.FindCaptureBindingAsync(captureId, lifetime.Token)).Binding ?? throw new InvalidDataException("Missing capture binding.");
                    var captureBlock = TargetBlock();
                    var exposure = new NinaExposureItem(capture, reservation, binding, equipmentBinding, dispatch.Capture(id, reservation, () =>
                    {
                        captureBlock.ValidateContext(); Check(); CheckPointing(beforeExposure: true);
                        calibration.Panel.RequireLightsReady();
                        if (camera.GetInfo().IsExposing) throw new InvalidOperationException("Camera is already exposing.");
                        if (telescope.GetInfo().AtPark || telescope.GetInfo().Slewing || !telescope.GetInfo().TrackingEnabled)
                            throw new InvalidOperationException("Mount is not tracking and ready to expose.");
                    }))
                    {
                        ExecutionTimeout = TimeSpan.FromSeconds(options.HookTimeoutSeconds + options.SaveTimeoutSeconds)
                            + TimeSpan.FromMilliseconds(binding.Recipe.ExposureMs),
                        OnExecuting = () => container.RecordAction(target.Name, "Exposure", "Started")
                    };
                    var filterName = equipmentBinding.Filters.Single(f => f.Id == binding.Recipe.FilterId).ExpectedName ?? "Light";
                    container.UpdateDisplay(d => d with
                    {
                        Phase = "Acquiring",
                        Target = target.Name,
                        Goal = decision.GoalId,
                        Operation = $"{filterName} · {binding.Recipe.ExposureMs / 1000d:g} s exposure"
                    });
                    try { await RunItem(captureBlock, exposure, operations.Token); }
                    catch
                    {
                        // If the adapter did not report the failure, a native
                        // trigger may have been interrupted before/after it.
                        interruptedSequenceTrigger = exposure.ExecutionError is null;
                        container.RecordAction(target.Name, "Exposure", "Exposure failed or was interrupted. Saved images will be checked before retrying.");
                        throw;
                    }
                    canRepairPointing = false;
                    var evidence = exposure.Evidence;
                    if (evidence?.Phase != CapturePhase.Saved) throw new InvalidOperationException("The image save could not be confirmed. Director must check saved images before retrying.");
                    Require(await runtime.RecordAsync(captureId, new LedgerEvidence.Saved(captureId, checked((ulong)Math.Ceiling(evidence.TotalMs!.Value))), lifetime.Token));
                    pointingRecovery.ExposureSaved();
                    container.RecordAction(target.Name, "Exposure", "Saved; pending assessment", checked((ulong)Math.Ceiling(evidence.TotalMs!.Value)));
                    filterCounts[binding.Recipe.FilterId] = checked(filterCounts.GetValueOrDefault(binding.Recipe.FilterId) + 1);
                    await hooks.ExposureSavedAsync(captureId, progress, operations.Token);
                    if (qualityStore is not null) await ScreenQualityAsync(evidence, binding, capture.CreateIntent(reservation, binding, equipmentBinding));
                    if (DateTimeOffset.UtcNow >= nextCheckIn)
                    {
                        QueueCheckIn();
                        nextCheckIn = DateTimeOffset.UtcNow.AddMinutes(options.CheckInMinutes);
                    }
                }
                catch (Exception) when (WeatherInterrupted() && !lifetime.IsCancellationRequested)
                {
                    await HoldWeatherAsync();
                }
                catch (Exception error) when (!operations.Token.IsCancellationRequested
                    && NinaPointingRecovery.Find(error) is { } offset)
                {
                    Check();
                    if (!canRepairPointing)
                        throw PolicyStop($"{offset.Message} Pointing changed during an instruction. Director stopped; check target setup before restarting.");
                    if (!pointingRecovery.TryBegin(native is not null && configuration.EnableSlewCenter))
                        throw PolicyStop(configuration.EnableSlewCenter
                            ? $"{offset.Message} Recentering did not resolve the pointing error. Check the mount and plate solving before restarting."
                            : $"{offset.Message} Enable Director's slew and center option or correct the target setup instructions before restarting.");

                    var unresolved = Require(await runtime.FindUnresolvedAttemptAsync(lifetime.Token)).Attempt;
                    if (unresolved is not null || pointingCaptureId is not null)
                    {
                        var refused = pointingCaptureId is null ? null : await adapter.ReadPointingRefusalAsync(pointingCaptureId, lifetime.Token);
                        if (unresolved is null || refused?.Intent.Program is null || unresolved.CaptureId != pointingCaptureId
                            || refused.Intent.Program.LedgerId != LastLedger?.LedgerId || refused.Intent.GoalId != unresolved.GoalId
                            || unresolved.Evidence is not LedgerEvidence.Reserved)
                            throw; // Never discard an uncertain exposure or another attempt's evidence.
                        Require(await runtime.RecordAsync(unresolved.CaptureId, new LedgerEvidence.Failed("pointing_refused_before_capture"), lifetime.Token));
                        adapter.AcknowledgeInterrupted(unresolved.CaptureId);
                        QueueCheckIn(refreshPriority: false);
                    }
                    var active = Require(await runtime.FindActivePreparationAsync(lifetime.Token)).Record;
                    if (active is not null) Require(await runtime.ClosePreparationAsync(active.PreparationId, lifetime.Token));
                    await EnsureSettledAsync(runtime, lifetime.Token);
                    // Ask the shared planner to issue target preparation again;
                    // do not reuse an old dispatch or move equipment here.
                    previousPointing = null;
                    container.RecordAction(target?.Name ?? "", "Pointing", $"{offset.Message} Recentering before another exposure.");
                    Report("Recentering the target", null, offset.Message);
                }
            }
            bool WeatherInterrupted() => weatherHolds && (interlock.Interrupted.IsCancellationRequested || enclosure.Interrupted.IsCancellationRequested);

            string FilterOf(string goalId)
            {
                var recipe = program.Recipes.Single(r => r.Id == program.Bindings.Single(b => b.GoalId == goalId).RecipeId);
                return equipmentBinding.Filters.Single(f => f.Id == recipe.FilterId).ExpectedName ?? "Light";
            }

            QualityMoonlight? MoonlightOver(CaptureBinding binding)
            {
                if (binding.Recipe.Moonlight is not { } rule) return null;
                var (ra, dec) = binding.Target.PositionAt(allocation.PlanningNowMs);
                return new(Snapshot().Constraints.Rig.Site, new(ra, dec), rule.Response);
            }

            async Task ScreenQualityAsync(CaptureEvidence evidence, CaptureBinding binding, CaptureIntent original)
            {
                if (evidence.Quality is not { } frame)
                {
                    container.UpdateDisplay(d => d with { Quality = "Unknown; measurements unavailable" });
                    return;
                }
                var observation = await qualityStore!.ObserveAsync(frame, Now(), operations.Token, MoonlightOver(binding));
                ShowQuality(observation);
                if (!observation.IsNew || observation.Reference is not { } reference || observation.Assessment is not { } assessment) return;
                if (Now() < frame.ObservedAtMs || Now() - frame.ObservedAtMs > recovery!.Record!.Snapshot.Policy.EvidenceMaxAgeMs) return;
                var qualityContext = new RecoveryQualityContext(binding.Target.Id, binding.Recipe.FilterId, binding.Recipe.ExposureMs,
                    (ushort)binding.Recipe.Binning.X, (ushort)binding.Recipe.Binning.Y, reference.Id, "nina-pixels", frame.Context.AnalysisFingerprint);
                RecoveryQualitySample Sample(QualityFrame measured, QualityAssessment result) => new(rig, configuration.Id,
                    measured.CaptureId, measured.ObservedAtMs, qualityContext, result.Verdict);
                await recovery!.ObserveQualityAsync(Sample(frame, assessment), operations.Token);
                if (recovery.Record!.Snapshot.Phase is RecoveryPhase.Acquiring) return;
                await EnsureSettledAsync(runtime, operations.Token);
                while (recovery.Record.Snapshot.Phase is RecoveryPhase.Holding hold)
                {
                    Check(); CheckPointing();
                    Report("Quality hold; waiting for a bounded probe", null);
                    var qualityNow = Now();
                    await schedulerEvents.WaitingAsync("Waiting to check image quality again",
                        window.Remaining(TimeSpan.FromMilliseconds(hold.Hold.RetryAtMs > qualityNow ? hold.Hold.RetryAtMs - qualityNow : 0)));
                    while (Now() < hold.Hold.RetryAtMs)
                    {
                        await window.WaitAsync(TimeSpan.FromMilliseconds(250), operations.Token);
                        Check();
                        await recovery.ObserveWeatherAsync(operations.Token);
                        if (recovery.Record.Snapshot.Phase is not RecoveryPhase.Holding) break;
                    }
                    if (recovery.Record.Snapshot.Phase is not RecoveryPhase.Holding) break;
                    // A quality hold can outlast the useful pointing. Check before
                    // claiming a probe and again after inherited triggers run.
                    Check(); CheckPointing(beforeExposure: true);
                    var attempt = Guid.NewGuid().ToString("D");
                    var granted = await recovery.BeginProbeAsync(attempt, operations.Token);
                    if (granted.Issued is not { } issued) break;
                    var block = TargetBlock();
                    var probe = new NinaExposureItem(original with
                    {
                        CaptureId = Guid.Parse(attempt),
                        QualityProbe = true,
                        RaDegrees = block.Aim.RaDegrees,
                        DecDegrees = block.Aim.DecDegrees
                    }, adapter,
                        dispatch.Probe(original.GoalId, binding.Recipe, granted, () =>
                        {
                            Check(); CheckPointing(beforeExposure: true); native?.CheckTriggers(); block.ValidateContext();
                            capture.CheckPrepared(binding, equipmentBinding);
                            if (telescope.GetInfo().AtPark || telescope.GetInfo().Slewing || !telescope.GetInfo().TrackingEnabled)
                                throw new InvalidOperationException("Mount is not ready for the quality probe.");
                        }));
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(operations.Token);
                    if (issued.DeadlineMs <= Now()) throw new TimeoutException("Quality probe expired.");
                    deadline.CancelAfter(TimeSpan.FromMilliseconds(issued.DeadlineMs - Now()));
                    container.RecordAction(binding.Target.Name, "Quality probe", "Started");
                    try { await RunItem(block, probe, deadline.Token); }
                    catch
                    {
                        // Do not let weather clearance replay an uncertain probe
                        // or user trigger. Terminal cleanup retains its journal.
                        interruptedSequenceTrigger = true;
                        await recovery.StopAsync(CancellationToken.None);
                        throw;
                    }
                    if (probe.Evidence is not { Phase: CapturePhase.ProbeMeasured, Quality: { } measured })
                        throw new InvalidOperationException("Quality probe has no measured evidence.");
                    var result = await qualityStore.ObserveAsync(measured, Now(), operations.Token, MoonlightOver(binding));
                    ShowQuality(result);
                    if (!result.IsNew || result.Assessment is not { } classified || result.Reference?.Id != reference.Id)
                        throw new InvalidOperationException("Quality probe reference changed or evidence was repeated.");
                    await recovery.CompleteProbeAsync(attempt, Sample(measured, classified), operations.Token);
                    container.RecordAction(binding.Target.Name, "Quality probe", classified.Reason.ToString());
                    if (recovery.Record.Snapshot.Phase is RecoveryPhase.Acquiring) return;
                }
                throw PolicyStop("Image quality recovery stopped; parking according to the abort policy.");
            }

            void ShowQuality(QualityObservation observation)
            {
                var status = observation.Reference is null
                    ? observation.SamplesSeen >= 16 ? "Unknown; no stable initial group" : $"Collecting reference ({observation.SamplesSeen}/16); quality unknown"
                    : $"Reference quality unknown; {observation.Assessment?.Reason.ToString() ?? "initial group frozen"}";
                container.UpdateDisplay(d => d with { Quality = status });
            }

            async Task HoldWeatherAsync()
            {
                if (recovery is null) throw new InvalidOperationException("Weather recovery is not admitted.");
                var roof = enclosure.Interrupted.IsCancellationRequested;
                Report(roof ? "Roof hold; stopping motion" : "Weather hold; stopping acquisition", null);
                // Stop motion before journaling or waiting for the guider.
                await NinaMountShutdown.StopAndConfirmAsync(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!, lifetime.Token);
                using (var stopped = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
                {
                    if (guider?.GetInfo().Connected == true)
                    {
                        if (guider.GetInfo().DeviceId != profiles.ActiveProfile.GuiderSettings.GuiderName)
                            throw new InvalidOperationException("Guider binding changed during weather interruption.");
                        if (!await guider.StopGuiding(stopped.Token).WaitAsync(stopped.Token))
                            throw new InvalidOperationException("Guider stop could not be confirmed.");
                    }
                }
                await recovery.InterruptWeatherAsync(roof, lifetime.Token);
                string? lateSavedCapture = null;
                var unresolved = Require(await runtime.FindUnresolvedAttemptAsync(lifetime.Token)).Attempt;
                if (unresolved is not null)
                {
                    Report("Weather hold; settling interrupted exposure", null);
                    var settled = await adapter.ReconcileInterruptedAsync(unresolved.CaptureId, lifetime.Token);
                    if (settled is null || settled.Intent.Program is null || settled.Intent.Program.LedgerId != LastLedger?.LedgerId
                        || settled.Intent.GoalId != unresolved.GoalId || unresolved.Evidence is not LedgerEvidence.Reserved)
                        throw new InvalidOperationException("Interrupted exposure has no live, matching settlement evidence.");
                    LedgerEvidence outcome = settled.Phase switch
                    {
                        CapturePhase.Saved => new LedgerEvidence.Saved(unresolved.CaptureId, checked((ulong)Math.Ceiling(settled.TotalMs!.Value))),
                        CapturePhase.Failed or CapturePhase.Interrupted => new LedgerEvidence.Failed("interrupted_capture_not_saved"),
                        _ => throw new InvalidOperationException("Interrupted exposure remains uncertain.")
                    };
                    Require(await runtime.RecordAsync(unresolved.CaptureId, outcome, lifetime.Token));
                    adapter.AcknowledgeInterrupted(unresolved.CaptureId);
                    QueueCheckIn(refreshPriority: false);
                    if (settled.Phase == CapturePhase.Saved) lateSavedCapture = unresolved.CaptureId;
                    container.RecordAction(target?.Name ?? "", "Exposure", settled.Phase == CapturePhase.Saved
                        ? "Image saved after interruption; waiting for grading" : "Exposure interrupted; no saved image confirmed");
                }
                var active = Require(await runtime.FindActivePreparationAsync(lifetime.Token)).Record;
                if (active is not null) Require(await runtime.ClosePreparationAsync(active.PreparationId, lifetime.Token));
                await EnsureSettledAsync(runtime, lifetime.Token);
                if (!mountShutdown.CanResumeWeather || !hooks.CanResumeWeather || interruptedSequenceTrigger || camera.GetInfo().IsExposing || telescope.GetInfo().Slewing || telescope.GetInfo().TrackingEnabled)
                    throw new InvalidOperationException("Weather interrupted target setup or a sequence instruction. Director must check equipment before retrying.");
                if (options.OnAbort == DirectorAbortPolicy.ParkMount && enclosure.Read().Motion == RecoveryMotion.Permitted)
                    await Park(lifetime.Token);
                var safetyRevision = interlock.RefusalRevision;
                var enclosureRevision = enclosure.RefusalRevision;
                while (true)
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (safetyRevision != interlock.RefusalRevision || enclosureRevision != enclosure.RefusalRevision)
                        await recovery.InterruptWeatherAsync(enclosureRevision != enclosure.RefusalRevision, lifetime.Token);
                    safetyRevision = interlock.RefusalRevision;
                    enclosureRevision = enclosure.RefusalRevision;
                    await recovery.ObserveWeatherAsync(lifetime.Token);
                    if (recovery.Record!.Snapshot.Phase is not RecoveryPhase.WeatherHolding held)
                    {
                        if (window.Ended) return;
                        throw PolicyStop("Weather hold stopped; recovery budget or night limit reached.");
                    }
                    var remaining = held.StableSinceMs is { } since
                        ? Math.Max(0, options.StableSafeSeconds - ((double)Now() - since) / 1000) : options.StableSafeSeconds;
                    container.UpdateDisplay(d => d with { Operation = "" });
                    Report(held.StableSinceMs is null ? "Weather/roof hold; waiting for Safe/Open" : $"Weather hold; stable Safe/Open in {Math.Ceiling(remaining)} s", null);
                    await schedulerEvents.WaitingAsync("Waiting for safe weather and an open enclosure", window.Remaining(TimeSpan.FromSeconds(30)));
                    container.UpdateDisplay(d => d with { WaitReason = $"Weather hold {recovery.Record.Snapshot.WeatherInterruptions}/{options.MaximumWeatherInterruptions}; {Math.Ceiling(recovery.Record.Snapshot.WeatherHoldMs / 1000d)} s used" });
                    if (held.StableSinceMs is not null && remaining <= 0)
                    {
                        NinaCaptureAdapter.RequireQuiescent(profiles, camera, profile, equipmentBinding.CameraDeviceId);
                        await recovery.ResumeWeatherAsync(lifetime.Token);
                        interlock.Rearm(safetyRevision);
                        enclosure.Rearm(enclosureRevision);
                        operations.Renew(lifetime.Token, interlock.Interrupted, enclosure.Interrupted);
                        previousPointing = null;
                        filterCounts.Clear();
                        if (lateSavedCapture is not null) await hooks.ExposureSavedAsync(lateSavedCapture, progress, operations.Token);
                        await hooks.ReenterAfterWeatherAsync(progress, operations.Token);
                        container.UpdateDisplay(d => d with { WaitReason = "-" });
                        Report("Weather cleared; selecting fresh work", null);
                        return;
                    }
                    await RefreshCalibrationAsync(lifetime.Token);
                    if (held.StableSinceMs is null && await calibration.RunOneAsync(true, async ct =>
                    {
                        if (window.Ended) return false;
                        await recovery.ObserveWeatherAsync(ct);
                        return recovery.Record!.Snapshot.Phase is RecoveryPhase.WeatherHolding { StableSinceMs: null };
                    }, () => CheckContext(ignoreWeather: true), lifetime.Token)) continue;
                    await window.WaitAsync(TimeSpan.FromSeconds(1), lifetime.Token);
                }
            }

            // Never execute user motion hooks against an unsafe/closed enclosure.
            if (!WeatherInterrupted()) await hooks.FinishAsync(progress, operations.Token);
            await EnsureSettledAsync(runtime, lifetime.Token);
            if (options.CheckInAtEnd && !window.Ended) await CheckIn(drain: true);
            Report(DirectorSessionText.FinishedAllocation(window.Ended, Volatile.Read(ref priorityRefresh) != 0), null);

            void QueueCheckIn(bool refreshPriority = true)
            {
                if (options.CheckInMode != DirectorCheckInMode.Live)
                {
                    container.UpdateDisplay(d => d with { QueueDepth = "Deferred" });
                    return;
                }
                if (refreshPriority) Interlocked.Exchange(ref priorityPollRequested, 1);
                if (checkpointWake.CurrentCount == 0) checkpointWake.Release();
            }
            async Task CheckpointPumpAsync()
            {
                try
                {
                    while (true)
                    {
                        await checkpointWake.WaitAsync(background.Token);
                        await CheckIn(background.Token, refreshPriority: Interlocked.Exchange(ref priorityPollRequested, 0) != 0);
                    }
                }
                catch (OperationCanceledException) when (background.IsCancellationRequested) { }
                catch (Exception error) { Logger.Error(error); lifetime.Cancel(); throw; }
            }
            async Task CheckIn(CancellationToken? cancellation = null, bool drain = false, bool refreshPriority = true)
            {
                var ct = cancellation ?? lifetime.Token;
                await checkpointDelivery.WaitAsync(ct);
                try
                {
                    CoordinatorCheckpointResult result;
                    CoordinatorCheckpointResult operations;
                    do
                    {
                        result = await checkpoint.DeliverAsync((after, limit, ct) => CheckpointLocalRead.ReadAsync(
                            async () => Require(await runtime.ReadEventsAsync(after, limit, CancellationToken.None)), ct),
                            allocation.Envelope.PreviewRevision, token: ct);
                        operations = await operationCheckpoint.DeliverPreparationAsync((after, limit, ct) => CheckpointLocalRead.ReadAsync(
                            async () => Require(await runtime.ReadPreparationEventsAsync(after, limit, CancellationToken.None)), ct),
                            allocation.Envelope.PreviewRevision, token: ct);
                        container.UpdateDisplay(d => d with { Connectivity = "Online", QueueDepth = result.CaughtUp && operations.CaughtUp ? "0" : "Pending", LastCheckIn = DateTimeOffset.UtcNow.ToString("u") });
                    } while (drain && (!result.CaughtUp || !operations.CaughtUp));
                    if (refreshPriority && !drain && result.CaughtUp && options.AutomaticWorkloads && options.CheckInMode == DirectorCheckInMode.Live)
                    {
                        await RefreshWorkAsync(ct, waiting: false);
                    }
                }
                catch (CoordinatorIntakeException e) when (options.AllowOffline && OfflineFailure(e.Failure))
                {
                    container.UpdateDisplay(d => d with { Connectivity = "Offline", QueueDepth = "Pending" });
                    Logger.Info("Director check-in offline; local scheduling continues within the allocation.");
                }
                finally { checkpointDelivery.Release(); }
            }
            async Task RefreshWorkAsync(CancellationToken ct, bool waiting)
            {
                try
                {
                    var preview = await previews.ReadPreviewAsync(pairing.Binding, configuration, token: ct);
                    var changed = waiting
                        ? CoordinatorPriorityRefresh.RequiredWhileWaiting(program, preview.Envelope.Program)
                        : CoordinatorPriorityRefresh.Required(program, preview.Envelope.Program);
                    // Latch the handoff. A concurrent priority-only check must not
                    // erase a newly activated plan detected by the waiting loop.
                    if (changed && Interlocked.Exchange(ref priorityRefresh, 1) == 0)
                        Logger.Info("Director plans changed. Updated work will be requested after saved images are reported.");
                }
                catch (CoordinatorIntakeException e) when (e.Failure == CoordinatorIntakeFailure.NotReady)
                { Logger.Info("Director plan preview is not ready. Keeping the current assignment."); }
                catch (CoordinatorIntakeException e) when (options.AllowOffline && OfflineFailure(e.Failure))
                { Logger.Info("Director could not check for plan changes. It will check again automatically."); }
            }
        }
        catch (Exception error)
        {
            executionError = Volatile.Read(ref constraintError) is { } changed
                ? new InvalidOperationException("Rig constraints changed or became unavailable; review and re-arm the session.", changed) : error;
            Report($"Stopping. {DirectorSessionText.Failure(executionError)}", null, DirectorSessionText.Failure(executionError));
            if (!ReferenceEquals(executionError, error)) throw executionError;
            throw;
        }
        finally
        {
            background.Cancel();
            if (watchdog is not null) await watchdog;
            if (constraintWatchdog is not null) await constraintWatchdog;
            if (telemetryTask is not null) await telemetryTask;
            if (checkpointTask is not null)
            {
                // Do not let a reporting fault skip the physical shutdown.
                try { await checkpointTask; }
                catch (Exception error) { reportingError = error; executionError ??= error; }
            }
            foreach (var c in targetContexts.Values) { c.AttachNewParent(null); c.NighttimeData.Ticker.Stop(); }
            if (launched)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var parked = false;
                var stopped = false;
                var aborted = executionError is not null || lifetime.IsCancellationRequested;
                try
                {
                    if (recovery is not null && (aborted || !options.AutomaticWorkloads || window.Ended))
                    {
                        try
                        {
                            if (!aborted && window.Ended) await recovery.EndNightAsync(cleanup.Token,
                                motionBlocked: weatherHolds && enclosure.Read().Motion != RecoveryMotion.Permitted);
                            else await recovery.StopAsync(cleanup.Token);
                        }
                        catch (Exception error) { shutdownError = error; executionError ??= error; aborted = true; Logger.Error(error); }
                    }
                    // A guider failure must not prevent physical mount shutdown.
                    if (native is not null)
                        try
                        {
                            using var guiderStop = CancellationTokenSource.CreateLinkedTokenSource(cleanup.Token);
                            guiderStop.CancelAfter(TimeSpan.FromSeconds(15));
                            await native.StopGuidingAsync(progress, guiderStop.Token).WaitAsync(guiderStop.Token);
                        }
                        catch (Exception error) { shutdownError = error; executionError ??= error; aborted = true; Logger.Error(error); }
                    if (aborted && options.OnAbort == DirectorAbortPolicy.StopMount
                        || !aborted && weatherHolds && window.Ended && enclosure.Read().Motion != RecoveryMotion.Permitted)
                    {
                        NinaMountShutdown.Stop(profiles, profile, telescope, equipmentBinding.TelescopeDeviceId!);
                        stopped = true;
                    }
                    else
                    {
                        RecoveryIssued? parkPermit = null;
                        if (recovery?.Record?.Snapshot.Phase is RecoveryPhase.Stopping)
                            try { parkPermit = await recovery.BeginParkAsync(cleanup.Token); }
                            catch (Exception error) { shutdownError = error; executionError ??= error; aborted = true; Logger.Error(error); }
                        try
                        {
                            await Park(cleanup.Token); parked = true;
                            if (parkPermit is not null) await recovery!.FinishParkAsync(parkPermit, RecoveryParkResult.Parked, cleanup.Token);
                        }
                        catch
                        {
                            if (parkPermit is not null)
                                try { await recovery!.FinishParkAsync(parkPermit, RecoveryParkResult.Uncertain, cleanup.Token); }
                                catch (Exception journalError) { Logger.Error(journalError); }
                            throw;
                        }
                    }
                    native?.CheckTriggers();
                    native?.Dispose();
                    if (parked && options.AutomaticWorkloads && executionError is null && !lifetime.IsCancellationRequested)
                    {
                        await EnsureSettledAsync(runtime, cleanup.Token);
                        archive.MarkCompleted();
                        try
                        {
                            var final = await checkpoint!.DeliverAsync(async (after, limit, ct) => Require(await runtime.ReadEventsAsync(after, limit, ct)),
                                allocation.Envelope.PreviewRevision, maxPages: 256, token: cleanup.Token);
                            if (!final.CaughtUp) throw new InvalidOperationException("Capture feed is not fully delivered; workload remains outstanding.");
                            var finalOperations = await operationCheckpoint!.DeliverPreparationAsync(async (after, limit, ct) => Require(await runtime.ReadPreparationEventsAsync(after, limit, ct)),
                                allocation.Envelope.PreviewRevision, maxPages: 256, token: cleanup.Token);
                            if (!finalOperations.CaughtUp) throw new InvalidOperationException("Operation feed is not fully delivered; workload remains outstanding.");
                            await workloads.ReleaseAsync(allocation, LastLedger!, final.AcknowledgedThrough, cleanup.Token);
                            archive.MarkReleased();
                            nightCheckpoint?.MarkSettled(Path.GetFileName(runRoot));
                            released = true;
                        }
                        catch (CoordinatorIntakeException e) when (options.AllowOffline && OfflineFailure(e.Failure))
                        { Report("Mount parked; waiting to send saved image records before requesting more targets", "Offline"); }
                        catch (OperationCanceledException) when (options.AllowOffline && window.Ended && cleanup.IsCancellationRequested && !lifetime.IsCancellationRequested)
                        { Report("Session ended; mount parked; saved image records will be sent later", "Offline"); }
                    }
                }
                catch (Exception error) when (executionError is not null)
                { throw new AggregateException("Director acquisition and shutdown failed.", executionError, error); }
                catch { terminalFailed = true; throw; }
                finally
                {
                    var phase = stopped ? !aborted && weatherHolds && window.Ended ? "Session ended; tracking off; enclosure blocks parking" : "Mount motion and tracking stopped."
                        : !parked ? enclosure.Read().Motion != RecoveryMotion.Permitted ? "Stopped; enclosure blocks parking" : "Shutdown failed"
                        : Volatile.Read(ref constraintError) is not null ? "Stopped; parked; rig constraints changed; review required"
                        : terminalFailed || aborted ? "Mount parked."
                        : window.Ended ? released || !options.AutomaticWorkloads ? "Session ended; mount parked" : "Session ended; mount parked; saved image records will be sent later"
                        : options.AutomaticWorkloads ? released ? "Mount parked; ready to request the next targets" : "Mount parked; waiting to send saved image records" : "Finished; mount parked";
                    container.UpdateDisplay(d => d with { Operation = "", WaitReason = "-" });
                    Report(executionError is null ? phase : $"{DirectorSessionText.Failure(executionError)} {phase}", null,
                        executionError is null ? "-" : DirectorSessionText.Failure(executionError));
                    if (options.LiveStatus && telemetry is not null && LastLedger is not null)
                    {
                        try { await telemetry.ReportAsync(allocation, LastLedger.LedgerId, LiveSnapshot(), cleanup.Token); }
                        catch (Exception error) { Logger.Error(error); }
                    }
                    telemetry?.Dispose();
                    checkpoint?.Dispose();
                    operationCheckpoint?.Dispose();
                }
            }
            else { telemetry?.Dispose(); checkpoint?.Dispose(); operationCheckpoint?.Dispose(); }
            if (calibration.Enabled)
            {
                try
                {
                    using var sync = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await calibrationClient.RefreshAsync(configuration, sync.Token);
                }
                catch (Exception error)
                {
                    Logger.Error(error);
                    container.RecordAction("", "Flat coverage", "Flat records are saved locally; PSF Guard sync will retry during the next calibration session or Director Flats instruction.");
                }
            }
        }
        if (reportingError is not null) throw new InvalidOperationException($"Could not send image records to PSF Guard. {reportingError.Message}", reportingError);
        if (shutdownError is not null) throw new InvalidOperationException($"Could not stop guiding. {shutdownError.Message}", shutdownError);
        token.ThrowIfCancellationRequested();
        return released && !window.Ended;

        static ulong Now() => checked((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        void Check() => CheckContext(ignoreWeather: false);
        void CheckContext(bool ignoreWeather)
        {
            lifetime.Token.ThrowIfCancellationRequested(); owner.CheckClock();
            native?.CheckEquipment();
            if (profiles.ActiveProfile.Id != profile || container.Options.Safety != options.Safety
                || !ignoreWeather && (interlock.Read().Safety != PlannerSafety.Safe || enclosure.Read().Motion != RecoveryMotion.Permitted)
                || runtime.Status.State != RuntimeState.Ready || allocation.PlanningNowMs >= assignment.ExpiresAtMs)
                throw new InvalidOperationException("Director context, safety, runtime or allocation validity changed.");
        }
        NinaDispatchSnapshot Snapshot()
        {
            Check();
            var g = geometry.Read(constraintBinding, equipmentBinding, inputs);
            return new(g.Configuration, g.Constraints, new(rig, configuration.Id, allocation.PlanningNowMs, Math.Min(planningNightEnd, assignment.ExpiresAtMs),
                interlock.Read().Safety, true, false, constraintBinding.MeridianExclusion, planningNightEnd));
        }
        void CheckPointing(bool beforeExposure = false)
        {
            native?.CheckTriggers();
            if (target is null) throw new InvalidOperationException("No core-selected target.");
            var info = telescope.GetInfo();
            if (!info.Connected || info.DeviceId != equipmentBinding.TelescopeDeviceId || info.Slewing)
                throw new InvalidOperationException("Prepared telescope is unavailable or moving.");
            var p = telescope.GetCurrentPosition().Transform(Epoch.J2000);
            // A comet is checked against where the mount was centered on it.
            var (aimRa, aimDec) = cometAim ?? target.PositionAt(allocation.PlanningNowMs);
            var expected = new Coordinates(aimRa, aimDec, Epoch.J2000, Coordinates.RAType.Degrees);
            var separation = (p - expected).Distance.Degree;
            if (!double.IsFinite(p.RA) || !double.IsFinite(p.Dec) || !double.IsFinite(separation))
                throw new InvalidOperationException("The mount did not report valid pointing coordinates.");
            if (separation > CometReaimDegrees) throw new NinaPointingOffsetException(separation * 60);
            // An inherited trigger can delay dispatch well past reservation.
            if (beforeExposure && target.Moves)
                NinaPointingRecovery.CheckCometDrift(target, cometAim, allocation.PlanningNowMs);
        }
        NinaTargetContainer TargetBlock()
        {
            var block = new NinaTargetContainer(profiles, profile, target ?? throw new InvalidOperationException("No selected target."), nighttime.Calculate(), TimeProvider.System, allocation.PlanningNowMs);
            block.AttachNewParent(container); return block;
        }
        async Task RunItem(NinaTargetContainer block, NINA.Sequencer.SequenceItem.SequenceItem item, CancellationToken ct)
        {
            block.Add(item);
            // Target setup runs in a sibling target context beneath the session,
            // not beneath the temporary block that holds the issued operation.
            using var failure = new NinaSequenceFailure(container);
            try
            {
                // N.I.N.A. runs inherited triggers on both sides of Execute. A cloud
                // hold can outlast the instruction, but must still respect night end.
                using var night = window.UntilEnd(ct);
                await block.Run(progress, night.Token);
                if (item.Status != SequenceEntityStatus.FINISHED)
                    throw failure.Failure ?? (item as NinaExposureItem)?.ExecutionError
                        ?? new InvalidOperationException($"{item.Name} did not finish. Check the N.I.N.A. log for the failed instruction.");
            }
            catch (Exception error) when (failure.Failure is { } original && !ReferenceEquals(error, original))
            { throw original; }
            finally { block.Remove(item); block.AttachNewParent(null); block.NighttimeData.Ticker.Stop(); }
        }
        Task Park(CancellationToken ct) => mountShutdown.ParkAsync(profiles, profile, telescope,
            equipmentBinding.TelescopeDeviceId!, enclosure.Read, enclosure.Interrupted, progress, ct);
        async Task WatchdogAsync()
        {
            try
            {
                while (true) { await Task.Delay(250, background.Token); CheckContext(ignoreWeather: weatherHolds); }
            }
            catch (OperationCanceledException) when (background.IsCancellationRequested) { }
            catch (Exception e) { Logger.Error(e); lifetime.Cancel(); }
        }
        async Task ConstraintWatchdogAsync()
        {
            try
            {
                while (true)
                {
                    // Keep slow file I/O independent of the safety watchdog.
                    // A stalled read cannot postpone the acquisition stop.
                    await Task.Run(() => constraintsReader.VerifyUnchangedAsync(constraintBinding, admittedConstraints, background.Token), background.Token)
                        .WaitAsync(TimeSpan.FromSeconds(2), background.Token);
                    await Task.Delay(1000, background.Token);
                }
            }
            catch (OperationCanceledException) when (background.IsCancellationRequested) { }
            catch (Exception error)
            {
                Volatile.Write(ref constraintError, error);
                Logger.Error(error);
                lifetime.Cancel();
            }
        }
        async Task TelemetryAsync(CoordinatorSessionReporter reporter, string sessionId)
        {
            try
            {
                while (true)
                {
                    try { await reporter.ReportAsync(allocation, sessionId, LiveSnapshot(), background.Token); }
                    catch (CoordinatorIntakeException e) when (options.AllowOffline && OfflineFailure(e.Failure))
                    { Logger.Info("Director telemetry offline; evidence remains in the local ledger."); }
                    await Task.Delay(TimeSpan.FromSeconds(options.StatusSeconds), background.Token);
                }
            }
            catch (OperationCanceledException) when (background.IsCancellationRequested) { }
            catch (Exception e) { Logger.Error(e); lifetime.Cancel(); }
        }
        CoordinatorLiveStatus LiveSnapshot()
        {
            var snapshot = container.TelemetrySnapshot();
            var display = snapshot.Display;
            CoordinatorPointing? pointing = null;
            try
            {
                if (telescope.GetInfo().Connected)
                {
                    var position = telescope.GetCurrentPosition().Transform(Epoch.J2000);
                    if (double.IsFinite(position.RA) && double.IsFinite(position.Dec) && position.RA is >= 0 and < 24 && position.Dec is >= -90 and <= 90)
                        pointing = new(position.RA * 15, position.Dec);
                }
            }
            catch (Exception error) { Logger.Warning($"Director pointing unavailable: {error.GetType().Name}"); }
            // Autofocus also uses the camera. Do not label its frames as a plan exposure.
            var phase = display.Phase != "Running N.I.N.A. trigger" && camera.GetInfo() is { Connected: true, IsExposing: true } ? "exposing" : display.Phase;
            return new(phase, display.Target, interlock.Monitored ? interlock.Read().Safety.ToString() : PlannerSafety.Unknown.ToString(), snapshot.Operation,
                snapshot.StartedMs, snapshot.ElapsedMs, display.Goal == "-" ? null : display.Goal,
                display.WaitReason == "-" ? null : display.WaitReason, display.QueueDepth,
                int.TryParse(display.QueueDepth, out var depth) && depth >= 0 ? depth : null, pointing,
                Math.Clamp(options.StatusSeconds * 3000, 15000, 600000));
        }
        void Report(string phase, string? connectivity, string? waitReason = null)
        {
            var safetyEvidence = interlock.Read();
            container.UpdateDisplay(d => d with
            {
                Phase = phase,
                Operation = "",
                WaitReason = waitReason ?? d.WaitReason,
                Rig = rig,
                Connectivity = connectivity ?? d.Connectivity,
                Safety = interlock.Monitored ? safetyEvidence.Safety.ToString() : safetyEvidence.Reason
            });
            if (lastLoggedPhase != phase)
            {
                container.RecordAction(target?.Name ?? "", "Session", waitReason is not null and not "-" && !phase.Contains(waitReason, StringComparison.Ordinal)
                    ? $"{phase.TrimEnd('.')}. {waitReason}" : phase);
                lastLoggedPhase = phase;
            }
        }
    }

    private NinaNativeImaging? CreateNativeImaging(DirectorSessionOptions options) => !NinaNativeImaging.Required(options) ? null
        : new(sequenceFactory ?? throw new InvalidOperationException("NINA's sequence action factory is unavailable."), profiles,
            guider ?? throw new InvalidOperationException("NINA guider service unavailable."),
            focuser ?? throw new InvalidOperationException("NINA focuser service unavailable."),
            rotator ?? throw new InvalidOperationException("NINA rotator service unavailable."), options);

    private static bool OfflineFailure(CoordinatorIntakeFailure failure) => failure is CoordinatorIntakeFailure.Transport
        or CoordinatorIntakeFailure.Timeout or CoordinatorIntakeFailure.ServerUnavailable or CoordinatorIntakeFailure.Busy;
    private static T Require<T>(LedgerResult<T> result) where T : class => result.Value ?? throw new InvalidOperationException($"Director ledger refused: {result.Error}");
    internal static async Task EnsureSettledAsync(RuntimeController runtime, CancellationToken token)
    {
        if (Require(await runtime.FindUnresolvedAttemptAsync(token)).Attempt is not null
            || Require(await runtime.FindActivePreparationAsync(token)).Record is not null)
            throw new InvalidOperationException("Unresolved operations prevent normal session completion.");
    }
    internal static bool CanReselect(PlannerDecision? decision, bool moonScheduling = false) => decision is { Action: PlannerAction.Wait }
        or { Action: PlannerAction.CheckIn, Reason: "preparation_goal_changed" }
        || moonScheduling && decision is { Action: PlannerAction.CheckIn, Reason: "no_authorized_feasible_work" };
}
