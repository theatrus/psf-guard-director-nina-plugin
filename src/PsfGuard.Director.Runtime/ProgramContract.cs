using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PsfGuard.Director.Runtime;

// Immutable wire snapshots. Capability validation and scheduling remain in Rust.
public sealed record DirectorProgram(uint SchemaVersion, PlannerAssignment Assignment, DirectorConfiguration Configuration,
    ImmutableArray<DirectorTarget> Targets, ImmutableArray<ExposureRecipe> Recipes, ImmutableArray<GoalBinding> Bindings,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectorObservingPreferences? ObservingPreferences = null);
public sealed record DirectorObservingPreferences(uint SchemaVersion,
    [property: JsonConverter(typeof(OrdinalMapConverter<DirectorResolvedPolicy>))] ImmutableDictionary<string, DirectorResolvedPolicy> Policies,
    [property: JsonConverter(typeof(OrdinalMapConverter<string>))] ImmutableDictionary<string, string> Bindings);
public sealed record DirectorObservingPolicy([property: JsonConverter(typeof(OrdinalMapConverter<ushort>))] ImmutableDictionary<string, ushort> Weights, ushort Importance, ulong MinimumDwellMs, ushort SwitchMargin);
public sealed record DirectorPreferenceSource(string Scope, string Id, ulong Revision);
public sealed record DirectorPreferenceOverrides([property: JsonConverter(typeof(OrdinalMapConverter<ushort>))] ImmutableDictionary<string, ushort> Weights, ushort? Importance, ulong? MinimumDwellMs, ushort? SwitchMargin);
public sealed record DirectorPreferenceLayer(DirectorPreferenceSource Source, DirectorPreferenceOverrides Overrides);
public sealed record DirectorPreferenceProvenance([property: JsonConverter(typeof(OrdinalMapConverter<DirectorPreferenceSource>))] ImmutableDictionary<string, DirectorPreferenceSource> Weights,
    DirectorPreferenceSource Importance, DirectorPreferenceSource MinimumDwellMs, DirectorPreferenceSource SwitchMargin);
public sealed record DirectorResolvedPolicy(uint SchemaVersion, DirectorObservingPolicy Policy, DirectorPreferenceProvenance Provenance,
    DirectorObservingPolicy Global, DirectorPreferenceSource GlobalSource, ImmutableArray<DirectorPreferenceLayer> Layers);
/// <summary>
/// A target to point at. A comet also has a <see cref="Track"/>: its positions
/// over the program in time order, so each slew points where the comet is then.
/// The fixed position is the comet's place partway through the program.
/// </summary>
public sealed record DirectorTarget(string Id, string Name, uint IcrsRaMas, int IcrsDecMas, uint? PositionAngleMas,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableArray<DirectorTrackPoint>? Track = null)
{
    private const double MasPerDegree = 3_600_000.0;

    /// <summary>Whether the target moves against the stars.</summary>
    [JsonIgnore]
    public bool Moves => Track is { IsDefaultOrEmpty: false };

    /// <summary>
    /// Where the target is at <paramref name="at"/> in ICRS degrees: the fixed
    /// position, or the track interpolated between its two nearest points,
    /// the short way across 0 h. Before the track's first point or after its
    /// last, the nearest end. The same rule as the core's <c>Target::position_at</c>.
    /// </summary>
    public (double RaDegrees, double DecDegrees) PositionAt(DateTimeOffset at) =>
        PositionAt((ulong)Math.Max(0, at.ToUnixTimeMilliseconds()));

    public (double RaDegrees, double DecDegrees) PositionAt(ulong ms)
    {
        if (Track is not { IsDefaultOrEmpty: false } track)
            return (IcrsRaMas / MasPerDegree, IcrsDecMas / MasPerDegree);
        if (ms <= track[0].AtMs) return track[0].Degrees;
        if (ms >= track[^1].AtMs) return track[^1].Degrees;
        var after = 1;
        while (track[after].AtMs <= ms) after++;
        var (start, end) = (track[after - 1], track[after]);
        var fraction = (double)(ms - start.AtMs) / (end.AtMs - start.AtMs);
        var (fromRa, fromDec) = start.Degrees;
        var (toRa, toDec) = end.Degrees;
        var raStep = Modulo(toRa - fromRa + 180.0, 360.0) - 180.0;
        return (Modulo(fromRa + raStep * fraction, 360.0), fromDec + (toDec - fromDec) * fraction);
    }

    private static double Modulo(double value, double divisor) => ((value % divisor) + divisor) % divisor;

    // ImmutableArray compares by reference; two reads of one program must be equal.
    public bool Equals(DirectorTarget? other) => other is not null && Id == other.Id && Name == other.Name
        && IcrsRaMas == other.IcrsRaMas && IcrsDecMas == other.IcrsDecMas && PositionAngleMas == other.PositionAngleMas
        && (Track, other.Track) switch
        {
            (null, null) => true,
            ({ } left, { } right) => left.SequenceEqual(right),
            _ => false,
        };

    public override int GetHashCode() => HashCode.Combine(Id, Name, IcrsRaMas, IcrsDecMas, PositionAngleMas, Track?.Length ?? -1);
}

/// <summary>Where a moving target is at one moment, in Unix milliseconds and ICRS milliarcseconds.</summary>
public readonly record struct DirectorTrackPoint(ulong AtMs, uint IcrsRaMas, int IcrsDecMas)
{
    internal (double RaDegrees, double DecDegrees) Degrees => (IcrsRaMas / 3_600_000.0, IcrsDecMas / 3_600_000.0);
}
public readonly record struct CameraBinning(short X, short Y);
public sealed record DirectorFilter(string Id, short? Position);
[JsonPolymorphic(TypeDiscriminatorPropertyName = "support")]
[JsonDerivedType(typeof(CameraControl.Unsupported), "unsupported")]
[JsonDerivedType(typeof(CameraControl.Range), "range")]
[JsonDerivedType(typeof(CameraControl.Values), "values")]
public abstract record CameraControl
{
    public sealed record Unsupported : CameraControl;
    public sealed record Range(int Minimum, int Maximum) : CameraControl;
    public sealed record Values([property: JsonPropertyName("values")] ImmutableArray<int> Items) : CameraControl;
}
public sealed record DirectorConfiguration(string RigId, string Id, string CameraId, string? FilterWheelId,
    ImmutableArray<DirectorFilter> Filters, ImmutableArray<CameraBinning> BinningModes, ImmutableArray<short> ReadoutModes,
    CameraControl Gain, CameraControl Offset, ulong ExposureMinMs, ulong ExposureMaxMs, bool EnableSlewCenter, uint DitherEvery);
public sealed record ExposureRecipe(string Id, ulong ExposureMs, string FilterId, CameraBinning Binning,
    int? Gain, int? Offset, short ReadoutMode, uint? DitherOverride,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectorMoonPolicy? Moon = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DirectorMoonlightRule? Moonlight = null)
{
    /// <summary>Whether the Moon alone can make this exposure wait.</summary>
    [JsonIgnore]
    public bool WaitsForMoon => Moon?.Enabled == true || Moonlight?.Limit is not null;
}
public sealed record DirectorMoonPolicy(bool Enabled, double SeparationDegrees, double WidthDays,
    double RelaxDegreesPerDegree, double RelaxMinAltitudeDegrees, double RelaxMaxAltitudeDegrees, bool MoonDown);
/// <summary>What moonlight costs the rig in this filter, measured from its own frames, and the most the template accepts.</summary>
public sealed record DirectorMoonlightRule(DirectorMoonlightResponse Response,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Limit = null);
public sealed record DirectorMoonlightResponse(double Moonlight, double Sky);
public sealed record GoalBinding(string GoalId, string TargetId, string RecipeId);
public sealed record DirectorPointing(string ConfigurationId, DirectorTarget Target);
public sealed record ProgramLocalState(DirectorConfiguration Configuration, DirectorPointing? PreviousPointing,
    bool MountParked, bool RotatorConnected, uint FilterExposuresSinceDither);
/// <summary>Saved settings and evidence only, never a hardware dispatch permit.</summary>
public sealed record CaptureBinding(LedgerIdentity Ledger, LedgerAttempt Attempt, DirectorTarget Target,
    ExposureRecipe Recipe, DirectorConfiguration Configuration);
public sealed record CaptureBindingLookup(CaptureBinding? Binding);

internal static class ProgramContract
{
    internal const uint Version = 1;

    internal static JsonNode Encode<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        try { return JsonSerializer.SerializeToNode(value, PlannerContract.Options)!; }
        catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException or NotSupportedException)
        { throw new ArgumentException("Program snapshot cannot be serialized.", nameof(value), error); }
    }

    internal static void CheckRig(DirectorConfiguration configuration, string rigId)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.RigId != rigId) throw new ArgumentException("Program configuration belongs to another rig.");
    }

    private static (DirectorTarget Target, ExposureRecipe Recipe) Resolve(DirectorProgram program, string goalId)
    {
        var matches = program.Bindings.Where(b => b.GoalId == goalId).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("Program goal binding is missing or ambiguous.");
        var targets = program.Targets.Where(t => t.Id == matches[0].TargetId).ToArray();
        var recipes = program.Recipes.Where(r => r.Id == matches[0].RecipeId).ToArray();
        if (targets.Length != 1 || recipes.Length != 1) throw new InvalidDataException("Program target or recipe is missing or ambiguous.");
        return (targets[0], recipes[0]);
    }

    internal static CaptureBinding ReadBinding(JsonElement value, DirectorProgram program, LedgerIdentity identity, string captureId)
    {
        PipeProtocol.RequireFields(value, "ledger", "attempt", "target", "recipe", "configuration");
        var ledger = LedgerContract.ReadIdentity(value.GetProperty("ledger"), program.Assignment);
        if (ledger != identity) throw new InvalidDataException("Capture binding belongs to another ledger.");
        var attempt = LedgerContract.ReadAttempt(value.GetProperty("attempt"), program.Assignment, captureId);
        var resolved = Resolve(program, attempt.GoalId);
        RequireExact(value.GetProperty("target"), JsonSerializer.SerializeToElement(resolved.Target, PlannerContract.Options));
        RequireExact(value.GetProperty("recipe"), JsonSerializer.SerializeToElement(resolved.Recipe, PlannerContract.Options));
        RequireExact(value.GetProperty("configuration"), JsonSerializer.SerializeToElement(program.Configuration, PlannerContract.Options));
        return new(ledger, attempt, resolved.Target, resolved.Recipe, program.Configuration);
    }

    // Validate every field against the opened immutable snapshot. Unlike record
    // equality, this compares immutable-array contents and rejects duplicate keys.
    private static void RequireExact(JsonElement actual, JsonElement expected)
    {
        if (actual.ValueKind != expected.ValueKind) throw new InvalidDataException("Program field type mismatch.");
        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var fields = expected.EnumerateObject().ToArray();
                PipeProtocol.RequireFields(actual, fields.Select(f => f.Name).ToArray());
                foreach (var field in fields) RequireExact(actual.GetProperty(field.Name), field.Value);
                break;
            case JsonValueKind.Array:
                if (actual.GetArrayLength() != expected.GetArrayLength()) throw new InvalidDataException("Program array mismatch.");
                for (var i = 0; i < expected.GetArrayLength(); i++) RequireExact(actual[i], expected[i]);
                break;
            case JsonValueKind.Number:
                // Numeric equality accepts 7.0 versus 7 without rounding IDs
                // or underflowing small policy values through decimal/double.
                if (!JsonElement.DeepEquals(actual, expected))
                    throw new InvalidDataException("Program number mismatch.");
                break;
            case JsonValueKind.String:
                if (actual.GetString() != expected.GetString()) throw new InvalidDataException("Program text mismatch.");
                break;
            case JsonValueKind.Null:
            case JsonValueKind.True:
            case JsonValueKind.False:
                break;
            default: throw new InvalidDataException("Invalid program field.");
        }
    }

    internal static void CheckCommand(PreparationCommand command, DirectorProgram program)
    {
        var (target, recipe) = Resolve(program, command.GoalId);
        if (command.TargetId != target.Id || command.RecipeId != recipe.Id)
            throw new InvalidDataException("Preparation command differs from its program binding.");
        if (command.Operation is PreparationOperation.SwitchFilter filter && filter.FilterId != recipe.FilterId
            || command.Operation is PreparationOperation.SetReadoutMode mode && mode.Mode != recipe.ReadoutMode
            || command.Operation is PreparationOperation.Center center && (center.Rotate != target.PositionAngleMas.HasValue || !program.Configuration.EnableSlewCenter))
            throw new InvalidDataException("Preparation settings differ from the program.");
    }

    internal static void CheckRecord(PreparationRecord record, DirectorProgram program)
    {
        Resolve(program, record.GoalId);
        if (record.Pending is not null) CheckCommand(record.Pending, program);
        foreach (var observation in record.Observations) CheckCommand(observation.Command, program);
    }

    internal static void CheckNext(PreparationNext next, DirectorProgram program)
    {
        if (next is PreparationNext.Run run) CheckCommand(run.Command, program);
        if (next is PreparationNext.ReadyToReserve ready) Resolve(program, ready.GoalId);
    }

    internal static void CheckPage(PreparationEventPage page, DirectorProgram program)
    {
        foreach (var item in page.Events)
        {
            switch (item.Data)
            {
                case PreparationEventData.Started started:
                    var (target, recipe) = Resolve(program, started.Context.GoalId);
                    var context = started.Context;
                    if (context.TargetId != target.Id || context.RecipeId != recipe.Id || context.FilterId != recipe.FilterId
                        || context.ReadoutMode != recipe.ReadoutMode || context.DitherOverride != recipe.DitherOverride
                        || context.DitherEvery != program.Configuration.DitherEvery || context.EnableSlewCenter != program.Configuration.EnableSlewCenter)
                        throw new InvalidDataException("Preparation event differs from its program binding.");
                    break;
                case PreparationEventData.Issued issued: CheckCommand(issued.Command, program); break;
                case PreparationEventData.Completed completed: CheckCommand(completed.Observation.Command, program); break;
            }
        }
    }
}
