using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Ravan.Core.Interop;
using Ravan.Core.Models;

namespace Ravan.Core.Control;

public enum AuditActionKind
{
    PriorityApplied,
    PriorityUpdatedByOverlap,
    PriorityRestored,
    ManualOverridePreserved,
    StartupCrashRecovery,
    JobCapApplied,
    JobCapUpdated,
    JobCapRemoved,
    GracefulCloseRequested,
    GracefulCloseResult,
    StartupEntryChanged,
    ProfileChanged,
    RulePausedOrResumed,
    ActionDenied
}

public sealed record ActionAuditEntry(
    DateTimeOffset TimestampUtc,
    AuditActionKind Kind,
    string TargetDisplay,
    int? Pid,
    string Trigger,
    string BeforeState,
    string AfterState,
    string Details);

public sealed record ActivePriorityChangeView(
    ProcessIdentity Identity,
    string ProcessName,
    string? ExecutablePath,
    PriorityLevel OriginalPriority,
    PriorityLevel EffectivePriority,
    bool EfficiencyEcoQosEnabled,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? EarliestExpiryUtc,
    IReadOnlyList<ActiveRuleGrant> ActiveGrants)
{
    public string TriggerSummary => string.Join(" + ", ActiveGrants.Select(g => g.RuleLabel));

    public string CurrentEffectSummary
    {
        get
        {
            var prio = $"{PriorityHelper.ToDisplayString(OriginalPriority)} -> {PriorityHelper.ToDisplayString(EffectivePriority)}";
            return EfficiencyEcoQosEnabled ? $"{prio} + EcoQoS Efficiency" : prio;
        }
    }
}

public sealed record PriorityOperationResult(
    bool Succeeded,
    string Message,
    ActivePriorityChangeView? ActiveView = null);

/// <summary>
/// Central priority, EcoQoS, overlapping-rule, and restoration-ownership engine.
/// Coordinates with LeaseJournalStore for crash-safe recovery and JobObjectCpuCapController for explicit caps.
/// </summary>
public sealed class CpuControlEngine : IDisposable
{
    private const int MaxAuditEntries = 500;

    private readonly LeaseJournalStore _journal;
    private readonly Dictionary<ProcessIdentity, PersistedPriorityLease> _leases = new();
    private readonly HashSet<ProcessIdentity> _manualOverrideExemptions = new();
    private readonly BoundedRingBuffer<ActionAuditEntry> _auditLog = new(MaxAuditEntries);
    private readonly HashSet<ExecutableIdentity> _eligibleContentionTargets = new();
    private readonly HashSet<ExecutableIdentity> _userExclusions = new();
    private readonly ContentionHysteresisTracker _hysteresis = new();
    private readonly object _gate = new();

    private bool _isPaused;
    private DateTimeOffset? _pausedUntilUtc;
    private bool _autoContentionEnabled;
    private bool _disposed;

    public CpuControlEngine(LeaseJournalStore? journal = null, JobObjectCpuCapController? jobController = null)
    {
        _journal = journal ?? new LeaseJournalStore();
        JobController = jobController ?? new JobObjectCpuCapController();
    }

    public JobObjectCpuCapController JobController { get; }

    public ContentionHysteresisTracker Hysteresis => _hysteresis;

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                CheckPauseExpiryLocked();
                return _isPaused;
            }
        }
    }

    public bool AutoContentionEnabled
    {
        get
        {
            lock (_gate)
            {
                return _autoContentionEnabled;
            }
        }
        set
        {
            lock (_gate)
            {
                _autoContentionEnabled = value;
                if (!value)
                {
                    _hysteresis.ForceReset();
                    RemoveRuleAcrossAllLeasesLocked("auto-contention", "Automated contention rule disabled");
                }
            }
        }
    }

    public IReadOnlyList<ActionAuditEntry> GetAuditTimeline() => _auditLog.ToArray();

    public void RecordAudit(ActionAuditEntry entry) => _auditLog.Add(entry);

    public IReadOnlyList<ExecutableIdentity> GetUserExclusions()
    {
        lock (_gate)
        {
            return _userExclusions.ToList();
        }
    }

    public void AddExclusion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            _userExclusions.Add(identity);
            // Immediately restore any currently leased process matching the new exclusion
            var matching = _leases.Values
                .Where(l => identity.Matches(l.ProcessName, l.ExecutablePath))
                .Select(l => l.Identity)
                .ToList();
            foreach (var id in matching)
            {
                RestoreAllGrantsForProcessLocked(id, "Process added to exclusions");
            }
        }
    }

    public bool RemoveExclusion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            return _userExclusions.Remove(identity);
        }
    }

    public IReadOnlyList<ExecutableIdentity> GetEligibleContentionTargets()
    {
        lock (_gate)
        {
            return _eligibleContentionTargets.ToList();
        }
    }

    public void AddEligibleContentionTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            _eligibleContentionTargets.Add(identity);
        }
    }

    public bool RemoveEligibleContentionTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            var removed = _eligibleContentionTargets.Remove(identity);
            if (removed)
            {
                var matching = _leases.Values
                    .Where(l => identity.Matches(l.ProcessName, l.ExecutablePath))
                    .Select(l => l.Identity)
                    .ToList();
                foreach (var id in matching)
                {
                    RemoveGrantInternalLocked(id, "auto-contention", "Removed from eligible contention list");
                }
            }
            return removed;
        }
    }

    public IReadOnlyList<ActivePriorityChangeView> GetActivePriorityChanges()
    {
        lock (_gate)
        {
            return _leases.Values
                .Select(ToView)
                .OrderByDescending(v => v.StartedAtUtc)
                .ToList();
        }
    }

    public bool IsManuallyOverridden(ProcessIdentity identity)
    {
        lock (_gate)
        {
            return _manualOverrideExemptions.Contains(identity);
        }
    }

    /// <summary>
    /// Reconciles orphaned priority leases recorded before an unexpected crash or forced optimizer termination.
    /// Verifies both (PID, CreationTimeFileTime) and ownership (current OS priority == LastAppliedPriority).
    /// </summary>
    public int RecoverOrphanedLeasesOnStartup()
    {
        lock (_gate)
        {
            var persisted = _journal.Load();
            if (persisted.Count == 0)
            {
                return 0;
            }

            var recoveredCount = 0;
            foreach (var lease in persisted)
            {
                var hProcess = NativeMethods.OpenProcess(
                    NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_SET_INFORMATION,
                    false,
                    (uint)lease.Pid);

                if (hProcess == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _) ||
                        exitFt.ToTicks() != 0 ||
                        createFt.ToTicks() != lease.CreationTimeFileTime)
                    {
                        // Process exited or PID was reused by a different process while Ravan was not running
                        continue;
                    }

                    var currentPrio = PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(hProcess));
                    if (currentPrio != lease.LastAppliedPriority)
                    {
                        _manualOverrideExemptions.Add(lease.Identity);
                        _auditLog.Add(new ActionAuditEntry(
                            DateTimeOffset.UtcNow,
                            AuditActionKind.ManualOverridePreserved,
                            $"{lease.ProcessName} (PID {lease.Pid})",
                            lease.Pid,
                            "Startup crash-recovery check",
                            PriorityHelper.ToDisplayString(currentPrio),
                            PriorityHelper.ToDisplayString(currentPrio),
                            $"Skipped restoring {PriorityHelper.ToDisplayString(lease.OriginalPriority)} because external priority changed from {PriorityHelper.ToDisplayString(lease.LastAppliedPriority)} to {PriorityHelper.ToDisplayString(currentPrio)}."));
                        continue;
                    }

                    var rawOrig = PriorityHelper.ToWin32(lease.OriginalPriority);
                    if (rawOrig != 0 && NativeMethods.SetPriorityClass(hProcess, rawOrig))
                    {
                        if (lease.AppliedEfficiencyEcoQos)
                        {
                            _ = TrySetEcoQos(hProcess, enable: false);
                        }

                        recoveredCount++;
                        _auditLog.Add(new ActionAuditEntry(
                            DateTimeOffset.UtcNow,
                            AuditActionKind.StartupCrashRecovery,
                            $"{lease.ProcessName} (PID {lease.Pid})",
                            lease.Pid,
                            "Recovered orphaned session lease on startup",
                            PriorityHelper.ToDisplayString(lease.LastAppliedPriority),
                            PriorityHelper.ToDisplayString(lease.OriginalPriority),
                            "Verified exact (PID, CreationTime) and Ravan ownership before restoring original priority."));
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hProcess);
                }
            }

            _journal.Save(Array.Empty<PersistedPriorityLease>());
            return recoveredCount;
        }
    }

    /// <summary>
    /// Applies or merges a named rule grant onto a target running process.
    /// Overlapping rules resolve deterministically to the lowest (most conservative background) priority
    /// among all active grants, while preserving the true pre-Ravan OriginalPriority.
    /// </summary>
    public PriorityOperationResult ApplyPriorityRule(
        int pid,
        string processName,
        string? executablePath,
        string ruleId,
        string ruleLabel,
        string triggerDescription,
        PriorityLevel? explicitTargetPriority = null,
        bool enableEfficiencyEcoQos = false,
        TimeSpan? duration = null,
        bool disallowForeground = true,
        bool isExplicitUserManualAction = false)
    {
        lock (_gate)
        {
            CheckPauseExpiryLocked();
            if (_isPaused)
            {
                return new PriorityOperationResult(false, "Optimizations are currently paused. Resume rules before applying changes.");
            }

            var foregroundPid = Sampling.Win32TelemetryProvider.GetForegroundProcessId();
            var isForeground = pid == foregroundPid && foregroundPid != 0;

            var safety = ProcessSafetyGuard.EvaluateForPriorityControl(
                pid,
                processName,
                executablePath,
                isForeground,
                disallowForeground,
                _userExclusions);

            if (!safety.IsAllowed)
            {
                _auditLog.Add(new ActionAuditEntry(
                    DateTimeOffset.UtcNow,
                    AuditActionKind.ActionDenied,
                    $"{processName} (PID {pid})",
                    pid,
                    ruleLabel,
                    "Unchanged",
                    "Unchanged",
                    safety.ReasonIfBlocked));
                return new PriorityOperationResult(false, safety.ReasonIfBlocked);
            }

            var hProcess = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_SET_INFORMATION,
                false,
                (uint)pid);

            if (hProcess == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                var msg = $"Access denied opening '{processName}' (PID {pid}) for priority adjustment (Win32 error {err}).";
                _auditLog.Add(new ActionAuditEntry(
                    DateTimeOffset.UtcNow,
                    AuditActionKind.ActionDenied,
                    $"{processName} (PID {pid})",
                    pid,
                    ruleLabel,
                    "Unchanged",
                    "Unchanged",
                    msg));
                return new PriorityOperationResult(false, msg);
            }

            try
            {
                if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _) || exitFt.ToTicks() != 0)
                {
                    return new PriorityOperationResult(false, $"'{processName}' (PID {pid}) exited before modification.");
                }

                var identity = new ProcessIdentity(pid, createFt.ToTicks());
                if (isExplicitUserManualAction)
                {
                    _manualOverrideExemptions.Remove(identity);
                }
                else if (_manualOverrideExemptions.Contains(identity))
                {
                    return new PriorityOperationResult(false, $"Skipped automated rule on '{processName}' because a manual priority override is being preserved.");
                }

                var currentOsPriority = PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(hProcess));
                if (currentOsPriority is PriorityLevel.Unavailable or PriorityLevel.Realtime)
                {
                    return new PriorityOperationResult(false, $"Cannot modify priority of '{processName}' ({currentOsPriority}).");
                }

                var now = DateTimeOffset.UtcNow;
                DateTimeOffset? expiresAt = duration.HasValue ? now + duration.Value : null;

                if (_leases.TryGetValue(identity, out var existingLease))
                {
                    // Verify ownership before stacking another rule!
                    // If external user manually overrode priority while leased, respect manual override if automated,
                    // OR if user explicitly clicked a manual action, re-baseline from currentOsPriority!
                    if (currentOsPriority != existingLease.LastAppliedPriority)
                    {
                        _auditLog.Add(new ActionAuditEntry(
                            now,
                            AuditActionKind.ManualOverridePreserved,
                            $"{processName} (PID {pid})",
                            pid,
                            ruleLabel,
                            PriorityHelper.ToDisplayString(existingLease.LastAppliedPriority),
                            PriorityHelper.ToDisplayString(currentOsPriority),
                            "Detected external priority change; relinquished prior lease before evaluating new rule."));
                        _leases.Remove(identity);
                        existingLease = null;
                    }
                }

                var basePriority = existingLease?.OriginalPriority ?? currentOsPriority;
                var desiredPriority = explicitTargetPriority ?? PriorityHelper.StepDownOneLevel(basePriority);
                if (desiredPriority is PriorityLevel.Unavailable or PriorityLevel.Realtime)
                {
                    return new PriorityOperationResult(false, "Target priority is invalid.");
                }

                var grant = new ActiveRuleGrant(
                    RuleId: ruleId,
                    RuleLabel: ruleLabel,
                    TriggerDescription: triggerDescription,
                    TargetPriority: desiredPriority,
                    EnableEfficiencyEcoQos: enableEfficiencyEcoQos,
                    AppliedAtUtc: now,
                    ExpiresAtUtc: expiresAt);

                if (existingLease is null)
                {
                    var rawTarget = PriorityHelper.ToWin32(desiredPriority);
                    if (!NativeMethods.SetPriorityClass(hProcess, rawTarget))
                    {
                        var err = Marshal.GetLastWin32Error();
                        var msg = $"SetPriorityClass failed on '{processName}' (Win32 error {err}: {new Win32Exception(err).Message}).";
                        _auditLog.Add(new ActionAuditEntry(now, AuditActionKind.ActionDenied, $"{processName} (PID {pid})", pid, ruleLabel, PriorityHelper.ToDisplayString(currentOsPriority), PriorityHelper.ToDisplayString(currentOsPriority), msg));
                        return new PriorityOperationResult(false, msg);
                    }

                    var ecoApplied = false;
                    if (enableEfficiencyEcoQos)
                    {
                        ecoApplied = TrySetEcoQos(hProcess, enable: true);
                    }

                    var lease = new PersistedPriorityLease
                    {
                        Pid = pid,
                        CreationTimeFileTime = identity.CreationTimeFileTime,
                        ProcessName = processName,
                        ExecutablePath = executablePath,
                        OriginalPriority = basePriority,
                        LastAppliedPriority = desiredPriority,
                        AppliedEfficiencyEcoQos = ecoApplied,
                        CreatedAtUtc = now,
                        Grants = new List<ActiveRuleGrant> { grant }
                    };
                    _leases[identity] = lease;
                    PersistJournalLocked();

                    _auditLog.Add(new ActionAuditEntry(
                        now,
                        AuditActionKind.PriorityApplied,
                        $"{processName} (PID {pid})",
                        pid,
                        $"{ruleLabel} ({triggerDescription})",
                        PriorityHelper.ToDisplayString(basePriority),
                        PriorityHelper.ToDisplayString(desiredPriority) + (ecoApplied ? " + EcoQoS" : ""),
                        "Scheduling preference lowered under contention; original priority recorded for automatic restoration."));

                    return new PriorityOperationResult(
                        true,
                        $"Lowered '{processName}' (PID {pid}) from {PriorityHelper.ToDisplayString(basePriority)} to {PriorityHelper.ToDisplayString(desiredPriority)}.",
                        ToView(lease));
                }
                else
                {
                    // Replace grant with same RuleId or add overlapping grant
                    existingLease.Grants.RemoveAll(g => string.Equals(g.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
                    existingLease.Grants.Add(grant);

                    var effectiveTarget = ComputeEffectivePriority(existingLease.Grants);
                    var effectiveEco = existingLease.Grants.Any(g => g.EnableEfficiencyEcoQos);

                    if (effectiveTarget != existingLease.LastAppliedPriority)
                    {
                        var prevApplied = existingLease.LastAppliedPriority;
                        if (!NativeMethods.SetPriorityClass(hProcess, PriorityHelper.ToWin32(effectiveTarget)))
                        {
                            var err = Marshal.GetLastWin32Error();
                            return new PriorityOperationResult(false, $"SetPriorityClass failed updating overlapping rule (Win32 error {err}).");
                        }
                        existingLease.LastAppliedPriority = effectiveTarget;

                        _auditLog.Add(new ActionAuditEntry(
                            now,
                            AuditActionKind.PriorityUpdatedByOverlap,
                            $"{processName} (PID {pid})",
                            pid,
                            ruleLabel,
                            PriorityHelper.ToDisplayString(prevApplied),
                            PriorityHelper.ToDisplayString(effectiveTarget),
                            $"Resolved {existingLease.Grants.Count} overlapping rules to most conservative priority."));
                    }

                    if (effectiveEco != existingLease.AppliedEfficiencyEcoQos)
                    {
                        existingLease.AppliedEfficiencyEcoQos = TrySetEcoQos(hProcess, effectiveEco) && effectiveEco;
                    }

                    PersistJournalLocked();
                    return new PriorityOperationResult(
                        true,
                        $"Active rule '{ruleLabel}' applied to '{processName}' (effective priority: {PriorityHelper.ToDisplayString(existingLease.LastAppliedPriority)}).",
                        ToView(existingLease));
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProcess);
            }
        }
    }

    /// <summary>
    /// Removes a single rule grant from a process. If another overlapping rule is still active on that process,
    /// recalculates and applies the remaining rule's priority without dropping the remaining rule!
    /// </summary>
    public PriorityOperationResult RemoveRuleFromProcess(ProcessIdentity identity, string ruleId, string reason)
    {
        lock (_gate)
        {
            return RemoveGrantInternalLocked(identity, ruleId, reason);
        }
    }

    /// <summary>
    /// Undoes all active priority rules on a single process, restoring OriginalPriority if still owned by Ravan.
    /// </summary>
    public PriorityOperationResult UndoAllForProcess(ProcessIdentity identity, string reason = "User clicked Undo")
    {
        lock (_gate)
        {
            return RestoreAllGrantsForProcessLocked(identity, reason);
        }
    }

    public void PauseOptimizations(TimeSpan? pauseDuration = null)
    {
        lock (_gate)
        {
            _isPaused = true;
            _pausedUntilUtc = pauseDuration.HasValue ? DateTimeOffset.UtcNow + pauseDuration.Value : null;
            _hysteresis.ForceReset();

            var ids = _leases.Keys.ToList();
            foreach (var id in ids)
            {
                RestoreAllGrantsForProcessLocked(id, "User paused optimizations");
            }

            _auditLog.Add(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.RulePausedOrResumed,
                "All priority rules",
                null,
                "User paused optimizations",
                "Active",
                pauseDuration.HasValue ? $"Paused for {pauseDuration.Value.TotalMinutes:F0} min" : "Paused",
                "Restored all owned priority leases while paused."));
        }
    }

    public void ResumeOptimizations()
    {
        lock (_gate)
        {
            _isPaused = false;
            _pausedUntilUtc = null;
            _auditLog.Add(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.RulePausedOrResumed,
                "All priority rules",
                null,
                "User resumed optimizations",
                "Paused",
                "Active",
                "Rule engine resumed monitoring."));
        }
    }

    /// <summary>
    /// Single panic/reset command: disables automated rules, removes all Job Object CPU caps,
    /// and restores every owned priority/EcoQoS modification.
    /// </summary>
    public (int PriorityRestoredCount, int JobCapsRemovedCount) StopRulesAndRestoreAll(string reason = "User invoked Stop rules and restore settings")
    {
        int prioCount = 0;
        lock (_gate)
        {
            _autoContentionEnabled = false;
            _isPaused = false;
            _pausedUntilUtc = null;
            _hysteresis.ForceReset();

            var ids = _leases.Keys.ToList();
            foreach (var id in ids)
            {
                if (RestoreAllGrantsForProcessLocked(id, reason).Succeeded)
                {
                    prioCount++;
                }
            }
        }

        var jobsRemoved = JobController.RemoveAllCaps();
        if (jobsRemoved > 0)
        {
            _auditLog.Add(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.JobCapRemoved,
                $"{jobsRemoved} capped process(es)",
                null,
                reason,
                "Capped",
                "Uncapped",
                "Cleared all active Windows Job Object CPU caps."));
        }

        return (prioCount, jobsRemoved);
    }

    /// <summary>
    /// Called on every telemetry tick to enforce foreground restoration, lease expiration, exited-PID cleanup,
    /// external manual-override detection, and automated contention hysteresis.
    /// </summary>
    public void ProcessTelemetryTick(SystemTelemetrySnapshot snapshot)
    {
        lock (_gate)
        {
            CheckPauseExpiryLocked();

            var now = snapshot.TimestampUtc;
            var byPid = snapshot.Processes.ToDictionary(p => p.Pid);

            // 1. Reconcile existing leases (exit, PID reuse, foreground promotion, expiry, manual override)
            var activeIds = _leases.Keys.ToList();
            foreach (var id in activeIds)
            {
                if (!_leases.TryGetValue(id, out var lease))
                {
                    continue;
                }

                if (!byPid.TryGetValue(id.Pid, out var liveSample) ||
                    liveSample.CreationTimeFileTime != id.CreationTimeFileTime)
                {
                    // Process exited or PID reused! Drop lease cleanly without touching reused PID
                    _leases.Remove(id);
                    _manualOverrideExemptions.Remove(id);
                    PersistJournalLocked();
                    _auditLog.Add(new ActionAuditEntry(
                        now,
                        AuditActionKind.PriorityRestored,
                        $"{lease.ProcessName} (PID {lease.Pid})",
                        lease.Pid,
                        "Target process exited",
                        PriorityHelper.ToDisplayString(lease.LastAppliedPriority),
                        "Process exited",
                        "Cleared completed lease after process termination."));
                    continue;
                }

                // Live external manual-override check: if user or app changed priority outside Ravan, preserve it immediately
                if (liveSample.Priority != PriorityLevel.Unavailable &&
                    liveSample.Priority != lease.LastAppliedPriority)
                {
                    _leases.Remove(id);
                    _manualOverrideExemptions.Add(id);
                    PersistJournalLocked();
                    _auditLog.Add(new ActionAuditEntry(
                        now,
                        AuditActionKind.ManualOverridePreserved,
                        $"{lease.ProcessName} (PID {lease.Pid})",
                        lease.Pid,
                        "Detected live external priority override",
                        PriorityHelper.ToDisplayString(lease.LastAppliedPriority),
                        PriorityHelper.ToDisplayString(liveSample.Priority),
                        $"Preserved manual priority ({PriorityHelper.ToDisplayString(liveSample.Priority)}) and exempted process instance from automated rules."));
                    continue;
                }

                // Foreground check: immediately restore if process came to the foreground!
                if (liveSample.IsForeground)
                {
                    RestoreAllGrantsForProcessLocked(id, "Target process became active foreground window");
                    continue;
                }

                // Check individual grant expirations
                var expiredGrants = lease.Grants
                    .Where(g => g.ExpiresAtUtc.HasValue && now >= g.ExpiresAtUtc.Value)
                    .Select(g => g.RuleId)
                    .ToList();

                foreach (var ruleId in expiredGrants)
                {
                    RemoveGrantInternalLocked(id, ruleId, "Temporary priority rule expired");
                }
            }

            // 2. Automated contention hysteresis for explicitly eligible background targets
            if (!_isPaused && _autoContentionEnabled && snapshot.SystemCpuPercent.HasValue && _eligibleContentionTargets.Count > 0)
            {
                var eligibleRunning = snapshot.Processes
                    .Where(p => !p.IsForeground &&
                                !p.IsProtectedOrCritical &&
                                p.CpuPercent.HasValue &&
                                _eligibleContentionTargets.Any(e => e.Matches(p.ProcessName, p.ExecutablePath)))
                    .OrderByDescending(p => p.CpuPercent!.Value)
                    .ToList();

                var topCandidateCpu = eligibleRunning.Count > 0 ? eligibleRunning[0].CpuPercent!.Value : 0.0;
                var (isActive, _, transitionedToRecovered) = _hysteresis.Evaluate(
                    snapshot.SystemCpuPercent.Value,
                    topCandidateCpu,
                    now);

                if (isActive)
                {
                    foreach (var candidate in eligibleRunning)
                    {
                        if (candidate.CpuPercent!.Value >= _hysteresis.Thresholds.ProcessCpuStartPercent &&
                            candidate.CreationTimeFileTime is > 0)
                        {
                            var id = new ProcessIdentity(candidate.Pid, candidate.CreationTimeFileTime.Value);
                            if (!_leases.TryGetValue(id, out var l) ||
                                !l.Grants.Any(g => string.Equals(g.RuleId, "auto-contention", StringComparison.OrdinalIgnoreCase)))
                            {
                                _ = ApplyPriorityRule(
                                    candidate.Pid,
                                    candidate.ProcessName,
                                    candidate.ExecutablePath,
                                    ruleId: "auto-contention",
                                    ruleLabel: "Auto Contention Priority",
                                    triggerDescription: string.Create(
                                        CultureInfo.InvariantCulture,
                                        $"Sustained CPU >= {_hysteresis.Thresholds.SystemCpuStartPercent:F0}% (proc {candidate.CpuPercent.Value:F1}%)"));
                            }
                        }
                    }
                }
                else if (transitionedToRecovered)
                {
                    RemoveRuleAcrossAllLeasesLocked("auto-contention", "CPU contention subsided below recovery threshold");
                }
            }
        }
    }

    public void RemoveRuleAcrossAllLeases(string ruleId, string reason)
    {
        lock (_gate)
        {
            RemoveRuleAcrossAllLeasesLocked(ruleId, reason);
        }
    }

    private void RemoveRuleAcrossAllLeasesLocked(string ruleId, string reason)
    {
        var affected = _leases.Values
            .Where(l => l.Grants.Any(g => string.Equals(g.RuleId, ruleId, StringComparison.OrdinalIgnoreCase)))
            .Select(l => l.Identity)
            .ToList();

        foreach (var id in affected)
        {
            RemoveGrantInternalLocked(id, ruleId, reason);
        }
    }

    private PriorityOperationResult RemoveGrantInternalLocked(ProcessIdentity identity, string ruleId, string reason)
    {
        if (!_leases.TryGetValue(identity, out var lease))
        {
            return new PriorityOperationResult(false, "No active priority lease found for process.");
        }

        var removedCount = lease.Grants.RemoveAll(g => string.Equals(g.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
        if (removedCount == 0)
        {
            return new PriorityOperationResult(false, $"Rule '{ruleId}' was not active on '{lease.ProcessName}'.");
        }

        if (lease.Grants.Count == 0)
        {
            return RestoreAllGrantsForProcessLocked(identity, reason);
        }

        // Another overlapping rule still applies! Preserve remaining rule and update OS priority if still owned by Ravan
        var hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_SET_INFORMATION,
            false,
            (uint)identity.Pid);

        if (hProcess == IntPtr.Zero)
        {
            _leases.Remove(identity);
            PersistJournalLocked();
            return new PriorityOperationResult(false, "Target process exited or is no longer accessible.");
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _) ||
                exitFt.ToTicks() != 0 ||
                createFt.ToTicks() != identity.CreationTimeFileTime)
            {
                _leases.Remove(identity);
                PersistJournalLocked();
                return new PriorityOperationResult(true, "Target process already exited.");
            }

            var currentOsPrio = PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(hProcess));
            if (currentOsPrio != lease.LastAppliedPriority)
            {
                // Manual override occurred externally! Preserve manual change and clear lease
                _leases.Remove(identity);
                _manualOverrideExemptions.Add(identity);
                PersistJournalLocked();
                _auditLog.Add(new ActionAuditEntry(
                    DateTimeOffset.UtcNow,
                    AuditActionKind.ManualOverridePreserved,
                    $"{lease.ProcessName} (PID {lease.Pid})",
                    lease.Pid,
                    reason,
                    PriorityHelper.ToDisplayString(currentOsPrio),
                    PriorityHelper.ToDisplayString(currentOsPrio),
                    $"Preserved manual external priority ({PriorityHelper.ToDisplayString(currentOsPrio)})."));
                return new PriorityOperationResult(true, $"Preserved manual priority override ({PriorityHelper.ToDisplayString(currentOsPrio)}).");
            }

            var newEffective = ComputeEffectivePriority(lease.Grants);
            var newEco = lease.Grants.Any(g => g.EnableEfficiencyEcoQos);
            var prevApplied = lease.LastAppliedPriority;

            if (newEffective != prevApplied)
            {
                _ = NativeMethods.SetPriorityClass(hProcess, PriorityHelper.ToWin32(newEffective));
                lease.LastAppliedPriority = newEffective;
            }

            if (newEco != lease.AppliedEfficiencyEcoQos)
            {
                lease.AppliedEfficiencyEcoQos = TrySetEcoQos(hProcess, newEco) && newEco;
            }

            PersistJournalLocked();
            _auditLog.Add(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.PriorityUpdatedByOverlap,
                $"{lease.ProcessName} (PID {lease.Pid})",
                lease.Pid,
                reason,
                PriorityHelper.ToDisplayString(prevApplied),
                PriorityHelper.ToDisplayString(lease.LastAppliedPriority),
                $"Removed rule '{ruleId}'; preserved {lease.Grants.Count} remaining active rule(s)."));

            return new PriorityOperationResult(
                true,
                $"Removed rule '{ruleId}'; '{lease.ProcessName}' remains at {PriorityHelper.ToDisplayString(lease.LastAppliedPriority)} under remaining active rule.",
                ToView(lease));
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    private PriorityOperationResult RestoreAllGrantsForProcessLocked(ProcessIdentity identity, string reason)
    {
        if (!_leases.Remove(identity, out var lease))
        {
            return new PriorityOperationResult(false, "Process has no active priority modification owned by Ravan.");
        }

        PersistJournalLocked();

        var hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_SET_INFORMATION,
            false,
            (uint)identity.Pid);

        if (hProcess == IntPtr.Zero)
        {
            return new PriorityOperationResult(true, $"Target '{lease.ProcessName}' (PID {lease.Pid}) already exited.");
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _) ||
                exitFt.ToTicks() != 0 ||
                createFt.ToTicks() != identity.CreationTimeFileTime)
            {
                return new PriorityOperationResult(true, $"Target '{lease.ProcessName}' (PID {lease.Pid}) already exited.");
            }

            var currentOsPrio = PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(hProcess));
            if (currentOsPrio != lease.LastAppliedPriority)
            {
                // Ownership rule: preserve manual external changes!
                _manualOverrideExemptions.Add(identity);
                _auditLog.Add(new ActionAuditEntry(
                    DateTimeOffset.UtcNow,
                    AuditActionKind.ManualOverridePreserved,
                    $"{lease.ProcessName} (PID {lease.Pid})",
                    lease.Pid,
                    reason,
                    PriorityHelper.ToDisplayString(currentOsPrio),
                    PriorityHelper.ToDisplayString(currentOsPrio),
                    $"Skipped restoring {PriorityHelper.ToDisplayString(lease.OriginalPriority)} because priority was manually changed from {PriorityHelper.ToDisplayString(lease.LastAppliedPriority)} to {PriorityHelper.ToDisplayString(currentOsPrio)}."));
                return new PriorityOperationResult(
                    true,
                    $"Preserved external manual priority change ({PriorityHelper.ToDisplayString(currentOsPrio)}) on '{lease.ProcessName}'.");
            }

            var ok = NativeMethods.SetPriorityClass(hProcess, PriorityHelper.ToWin32(lease.OriginalPriority));
            if (lease.AppliedEfficiencyEcoQos)
            {
                _ = TrySetEcoQos(hProcess, enable: false);
            }

            if (ok)
            {
                _auditLog.Add(new ActionAuditEntry(
                    DateTimeOffset.UtcNow,
                    AuditActionKind.PriorityRestored,
                    $"{lease.ProcessName} (PID {lease.Pid})",
                    lease.Pid,
                    reason,
                    PriorityHelper.ToDisplayString(lease.LastAppliedPriority),
                    PriorityHelper.ToDisplayString(lease.OriginalPriority),
                    "Restored original pre-Ravan scheduling priority."));
                return new PriorityOperationResult(
                    true,
                    $"Restored '{lease.ProcessName}' (PID {lease.Pid}) to {PriorityHelper.ToDisplayString(lease.OriginalPriority)}.");
            }

            var err = Marshal.GetLastWin32Error();
            return new PriorityOperationResult(false, $"Failed restoring priority on '{lease.ProcessName}' (Win32 error {err}).");
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    private void CheckPauseExpiryLocked()
    {
        if (_isPaused && _pausedUntilUtc.HasValue && DateTimeOffset.UtcNow >= _pausedUntilUtc.Value)
        {
            _isPaused = false;
            _pausedUntilUtc = null;
        }
    }

    private void PersistJournalLocked() => _journal.Save(_leases.Values);

    private static PriorityLevel ComputeEffectivePriority(IReadOnlyList<ActiveRuleGrant> grants) =>
        grants.Min(g => g.TargetPriority);

    private static ActivePriorityChangeView ToView(PersistedPriorityLease lease) =>
        new(
            Identity: lease.Identity,
            ProcessName: lease.ProcessName,
            ExecutablePath: lease.ExecutablePath,
            OriginalPriority: lease.OriginalPriority,
            EffectivePriority: lease.LastAppliedPriority,
            EfficiencyEcoQosEnabled: lease.AppliedEfficiencyEcoQos,
            StartedAtUtc: lease.CreatedAtUtc,
            EarliestExpiryUtc: lease.Grants.Where(g => g.ExpiresAtUtc.HasValue).Select(g => g.ExpiresAtUtc).Min(),
            ActiveGrants: lease.Grants.ToList());

    internal static bool TrySetEcoQos(IntPtr hProcess, bool enable)
    {
        var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE
        {
            Version = NativeMethods.PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = enable ? NativeMethods.PROCESS_POWER_THROTTLING_EXECUTION_SPEED : 0u
        };

        return NativeMethods.SetProcessInformation(
            hProcess,
            NativeMethods.ProcessPowerThrottling,
            ref state,
            (uint)Marshal.SizeOf<NativeMethods.PROCESS_POWER_THROTTLING_STATE>());
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        // Normal exit: restore all Ravan-owned priority leases and release Job Object CPU caps without killing targets
        StopRulesAndRestoreAll("Ravan normal application exit");
        JobController.Dispose();
    }
}
