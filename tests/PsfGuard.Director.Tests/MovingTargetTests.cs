using System.Collections.Immutable;
using System.Text.Json;
using PsfGuard.Director.Plugin.Acquisition;
using PsfGuard.Director.Runtime;
using Xunit;

namespace PsfGuard.Director.Tests;

public sealed class MovingTargetTests
{
    private const double MasPerDegree = 3_600_000.0;

    private static DirectorTarget Comet(params DirectorTrackPoint[] track) =>
        new("comet", "C/2025 A6 (Lemmon)", 0, 0, null, [.. track]);

    private static DateTimeOffset At(ulong ms) => DateTimeOffset.FromUnixTimeMilliseconds((long)ms);

    [Fact]
    public void DriftAcrossZeroDuringAnExposureTriggerRequiresABoundedRecenter()
    {
        var comet = Comet(new(1000, 1295928000, 0), new(3000, 216000, 0));
        var center = comet.PositionAt(1000);
        Assert.Throws<InvalidOperationException>(() => NinaPointingRecovery.CheckCometDrift(comet, null, 1000));
        NinaPointingRecovery.CheckCometDrift(comet, center, 2000);
        var error = Assert.Throws<NinaPointingOffsetException>(() => NinaPointingRecovery.CheckCometDrift(comet, center, 3000));
        Assert.Equal(4.8, error.Arcminutes, 6);
        var recovery = new NinaPointingRecovery();
        Assert.Same(error, NinaPointingRecovery.Find(error));
        Assert.True(recovery.TryBegin(true));
        Assert.False(recovery.TryBegin(true));
        NinaPointingRecovery.CheckCometDrift(comet, comet.PositionAt(3000), 3000);
    }

    [Fact]
    public void AFixedTargetIsWhereItsPositionIs()
    {
        var target = new DirectorTarget("m42", "M42", 298800000, -18000000, null);
        Assert.False(target.Moves);
        Assert.Equal((83.0, -5.0), target.PositionAt(At(123)));
    }

    [Fact]
    public void ACometIsInterpolatedAlongItsTrackAndHeldAtTheEnds()
    {
        var target = Comet(new(1000, (uint)(10 * MasPerDegree), (int)(20 * MasPerDegree)),
            new(3000, (uint)(12 * MasPerDegree), (int)(16 * MasPerDegree)));
        Assert.True(target.Moves);
        var (ra, dec) = target.PositionAt(At(2000));
        Assert.Equal(11.0, ra, 9);
        Assert.Equal(18.0, dec, 9);
        Assert.Equal((10.0, 20.0), target.PositionAt(At(0)));
        Assert.Equal((12.0, 16.0), target.PositionAt(At(9000)));
    }

    [Fact]
    public void ACometCrossingZeroHoursTakesTheShortWay()
    {
        var target = Comet(new(0, (uint)(359 * MasPerDegree), 0), new(1000, (uint)(1 * MasPerDegree), 0));
        Assert.Equal(0.0, target.PositionAt(At(500)).RaDegrees, 9);
        Assert.Equal(359.5, target.PositionAt(At(250)).RaDegrees, 9);
    }

    [Fact]
    public void TwoReadsOfOneTrackAreEqual()
    {
        var points = new DirectorTrackPoint[] { new(0, 1, 2), new(1000, 3, 4) };
        Assert.Equal(Comet(points), Comet(points.ToArray()));
        Assert.Equal(Comet(points).GetHashCode(), Comet(points.ToArray()).GetHashCode());
        Assert.NotEqual(Comet(points), Comet(new(0, 1, 2), new(1000, 3, 5)));
        Assert.NotEqual(Comet(points), Comet(points) with { Track = null });
    }

    [Fact]
    public void ATrackRoundTripsAndAFixedTargetWritesNone()
    {
        var comet = Comet(new(0, 1, 2), new(1000, 3, 4));
        var json = JsonSerializer.Serialize(comet, CoordinatorProgramContract.Options);
        Assert.DoesNotContain("\"moves\"", json);
        Assert.Contains("\"track\":[{\"at_ms\":0,\"icrs_ra_mas\":1,\"icrs_dec_mas\":2}", json);
        Assert.Equal(comet, JsonSerializer.Deserialize<DirectorTarget>(json, CoordinatorProgramContract.Options));

        var fixedTarget = new DirectorTarget("m42", "M42", 298800000, -18000000, null);
        var written = JsonSerializer.Serialize(fixedTarget, CoordinatorProgramContract.Options);
        Assert.DoesNotContain("track", written);
        Assert.DoesNotContain("\"moves\"", written);
        Assert.Equal(fixedTarget, JsonSerializer.Deserialize<DirectorTarget>(written, CoordinatorProgramContract.Options));
    }
}
