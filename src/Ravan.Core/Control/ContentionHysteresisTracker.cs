namespace Ravan.Core.Control;

public sealed record ContentionThresholds(
    double SystemCpuStartPercent = 55.0,
    double ProcessCpuStartPercent = 15.0,
    int StartSustainedSeconds = 5,
    double SystemCpuRecoveryPercent = 35.0,
    double ProcessCpuRecoveryPercent = 8.0,
    int RecoverySustainedSeconds = 5);

/// <summary>
/// Deterministic hysteresis state machine detecting sustained CPU contention
/// with separate start and recovery thresholds and minimum durations.
/// </summary>
public sealed class ContentionHysteresisTracker
{
    private DateTimeOffset? _contentionCandidateSince;
    private DateTimeOffset? _recoveryCandidateSince;

    public ContentionHysteresisTracker(ContentionThresholds? thresholds = null)
    {
        Thresholds = thresholds ?? new ContentionThresholds();
    }

    public ContentionThresholds Thresholds { get; private set; }

    public bool IsInContention { get; private set; }

    public void UpdateThresholds(ContentionThresholds thresholds)
    {
        ArgumentNullException.ThrowIfNull(thresholds);
        Thresholds = thresholds;
        ResetCandidates();
    }

    /// <summary>
    /// Evaluates a new telemetry tick and returns whether sustained contention is currently active.
    /// </summary>
    public (bool IsActive, bool TransitionedToActive, bool TransitionedToRecovered) Evaluate(
        double systemCpuPercent,
        double candidateProcessCpuPercent,
        DateTimeOffset timestampUtc)
    {
        if (!IsInContention)
        {
            var meetsStart = systemCpuPercent >= Thresholds.SystemCpuStartPercent &&
                             candidateProcessCpuPercent >= Thresholds.ProcessCpuStartPercent;
            if (!meetsStart)
            {
                _contentionCandidateSince = null;
                return (false, false, false);
            }

            _contentionCandidateSince ??= timestampUtc;
            var elapsed = timestampUtc - _contentionCandidateSince.Value;
            if (elapsed >= TimeSpan.FromSeconds(Thresholds.StartSustainedSeconds))
            {
                IsInContention = true;
                _contentionCandidateSince = null;
                _recoveryCandidateSince = null;
                return (true, true, false);
            }

            return (false, false, false);
        }
        else
        {
            var meetsRecovery = systemCpuPercent <= Thresholds.SystemCpuRecoveryPercent ||
                                candidateProcessCpuPercent <= Thresholds.ProcessCpuRecoveryPercent;
            if (!meetsRecovery)
            {
                _recoveryCandidateSince = null;
                return (true, false, false);
            }

            _recoveryCandidateSince ??= timestampUtc;
            var elapsed = timestampUtc - _recoveryCandidateSince.Value;
            if (elapsed >= TimeSpan.FromSeconds(Thresholds.RecoverySustainedSeconds))
            {
                IsInContention = false;
                _recoveryCandidateSince = null;
                _contentionCandidateSince = null;
                return (false, false, true);
            }

            return (true, false, false);
        }
    }

    public void ForceReset()
    {
        IsInContention = false;
        ResetCandidates();
    }

    private void ResetCandidates()
    {
        _contentionCandidateSince = null;
        _recoveryCandidateSince = null;
    }
}
