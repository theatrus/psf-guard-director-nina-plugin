using System.Globalization;
using NINA.Astrometry;
using PsfGuard.Director.Runtime;

namespace PsfGuard.Director.Plugin.Acquisition;

internal sealed class NinaPointingOffsetException(double arcminutes, bool cometMoved = false) : InvalidOperationException(
    cometMoved ? $"The comet moved {arcminutes.ToString("F1", CultureInfo.InvariantCulture)} arcminutes since centering (limit 3 arcminutes)."
        : $"The mount is {arcminutes.ToString("F1", CultureInfo.InvariantCulture)} arcminutes from the selected target (limit 3 arcminutes).")
{
    internal double Arcminutes { get; } = arcminutes;
}

// A successful science exposure resets the budget. A failed recenter must not
// fall back into the outer park/unpark/session-restart loop.
internal sealed class NinaPointingRecovery
{
    private bool attempted;
    internal bool HasAttempted => attempted;

    internal bool TryBegin(bool directorOwnsCenter)
    {
        if (!directorOwnsCenter || attempted) return false;
        attempted = true;
        return true;
    }

    internal void ExposureSaved() => attempted = false;

    internal static void CheckCometDrift(DirectorTarget target, (double RaDegrees, double DecDegrees)? center, ulong now)
    {
        if (center is not { } aim) throw new InvalidOperationException("The comet has not been centered.");
        var current = target.PositionAt(now);
        var drift = (new Coordinates(current.RaDegrees, current.DecDegrees, Epoch.J2000, Coordinates.RAType.Degrees)
            - new Coordinates(aim.RaDegrees, aim.DecDegrees, Epoch.J2000, Coordinates.RAType.Degrees)).Distance.Degree;
        if (!double.IsFinite(drift)) throw new InvalidOperationException("The comet position is invalid.");
        if (drift > DirectorAcquisition.CometReaimDegrees) throw new NinaPointingOffsetException(drift * 60, cometMoved: true);
    }

    internal static NinaPointingOffsetException? Find(Exception error)
    {
        // N.I.N.A. wraps sequence failures, but cancellation or multiple failures
        // (for example a failed journal write) must never become a local retry.
        while (error is not (AggregateException or OperationCanceledException))
        {
            if (error is NinaPointingOffsetException offset) return offset;
            if (error.InnerException is not { } inner) break;
            error = inner;
        }
        return null;
    }
}
