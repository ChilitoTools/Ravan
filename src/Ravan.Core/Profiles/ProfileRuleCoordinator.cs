using Ravan.Core.Control;
using Ravan.Core.Models;

namespace Ravan.Core.Profiles;

public sealed record ProfileHistoryEntry(
    DateTimeOffset TimestampUtc,
    RavanProfileKind PreviousProfile,
    RavanProfileKind NewProfile,
    string Reason);

public sealed record GamingSessionStatus(
    bool IsSessionActive,
    DateTimeOffset? SessionStartedAtUtc,
    IReadOnlyList<string> RunningGameDescriptions,
    int ActiveBackgroundRulesCount);

/// <summary>
/// Evaluates profile policies (Everyday advisory/accepted rules, Gaming multi-instance session rules
/// with protected games/anti-cheat/audio/streaming companions, and Battery power-source dynamic efficiency policies)
/// on top of CpuControlEngine's ownership &amp; overlapping-rule foundation.
/// </summary>
public sealed class ProfileRuleCoordinator
{
    public const string GamingSessionRuleId = "profile-gaming-session";
    public const string BatterySessionRuleId = "profile-battery-efficiency";

    private readonly CpuControlEngine _cpuEngine;
    private readonly RavanSettingsStore _settingsStore;
    private readonly IPowerStatusProvider _powerProvider;
    private readonly BoundedRingBuffer<ProfileHistoryEntry> _profileHistory = new(100);
    private readonly HashSet<ProcessIdentity> _activeRunningGames = new();
    private readonly object _gate = new();

    private RavanUserSettings _settings;
    private DateTimeOffset? _gamingSessionStartedUtc;
    private bool _wasBatteryPolicyActive;

    public ProfileRuleCoordinator(
        CpuControlEngine cpuEngine,
        RavanSettingsStore? settingsStore = null,
        IPowerStatusProvider? powerProvider = null)
    {
        _cpuEngine = cpuEngine ?? throw new ArgumentNullException(nameof(cpuEngine));
        _settingsStore = settingsStore ?? new RavanSettingsStore();
        _powerProvider = powerProvider ?? new Win32PowerStatusProvider();
        _settings = _settingsStore.Load();

        foreach (var excl in _settings.Exclusions)
        {
            _cpuEngine.AddExclusion(excl);
        }
    }

    public RavanUserSettings Settings
    {
        get
        {
            lock (_gate)
            {
                return _settings;
            }
        }
    }

    public RavanProfileKind ActiveProfile
    {
        get
        {
            lock (_gate)
            {
                return _settings.ActiveProfile;
            }
        }
    }

    public IReadOnlyList<ProfileHistoryEntry> GetProfileHistory() => _profileHistory.ToArray();

    public PowerEnvironmentState GetCurrentPowerState() => _powerProvider.GetCurrentPowerState();

    public GamingSessionStatus GetGamingSessionStatus()
    {
        lock (_gate)
        {
            var activeGrants = _cpuEngine.GetActivePriorityChanges()
                .Count(c => c.ActiveGrants.Any(g => string.Equals(g.RuleId, GamingSessionRuleId, StringComparison.OrdinalIgnoreCase)));

            var descs = _activeRunningGames
                .Select(g => $"PID {g.Pid}")
                .ToList();

            if (_settings.ManualGamingSessionActive && descs.Count == 0)
            {
                descs.Add("Manual Session");
            }

            var isActive = _activeRunningGames.Count > 0 ||
                           (_settings.ActiveProfile == RavanProfileKind.Gaming && _settings.ManualGamingSessionActive);

            return new GamingSessionStatus(
                IsSessionActive: isActive,
                SessionStartedAtUtc: _gamingSessionStartedUtc,
                RunningGameDescriptions: descs,
                ActiveBackgroundRulesCount: activeGrants);
        }
    }

    public void SwitchProfile(RavanProfileKind newProfile, string reason = "User switched profile")
    {
        lock (_gate)
        {
            var old = _settings.ActiveProfile;
            if (old == newProfile)
            {
                return;
            }

            // Tear down session-scoped grants belonging to outgoing profile while preserving persistent/other rules
            if (old == RavanProfileKind.Gaming)
            {
                _activeRunningGames.Clear();
                _settings.ManualGamingSessionActive = false;
                _gamingSessionStartedUtc = null;
                _cpuEngine.RemoveRuleAcrossAllLeases(GamingSessionRuleId, $"Exited Gaming profile -> {newProfile}");
            }
            else if (old == RavanProfileKind.Battery)
            {
                _wasBatteryPolicyActive = false;
                _cpuEngine.RemoveRuleAcrossAllLeases(BatterySessionRuleId, $"Exited Battery profile -> {newProfile}");
            }

            // Also remove per-app saved rules that do not apply in newProfile
            foreach (var rule in _settings.SavedRules)
            {
                if (!DoesRuleApplyToProfile(rule, newProfile))
                {
                    _cpuEngine.RemoveRuleAcrossAllLeases(rule.RuleId, $"Rule '{rule.Name}' not enabled for {newProfile} profile");
                }
            }

            _settings.ActiveProfile = newProfile;
            _settingsStore.Save(_settings);

            var entry = new ProfileHistoryEntry(DateTimeOffset.UtcNow, old, newProfile, reason);
            _profileHistory.Add(entry);
            _cpuEngine.RecordAudit(new ActionAuditEntry(
                entry.TimestampUtc,
                AuditActionKind.ProfileChanged,
                $"Profile: {newProfile}",
                null,
                reason,
                old.ToString(),
                newProfile.ToString(),
                $"Switched active profile from {old} to {newProfile}."));
        }
    }

    public void SaveSettings()
    {
        lock (_gate)
        {
            _settingsStore.Save(_settings);
        }
    }

    public void AddOrUpdateSavedRule(SavedProcessRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        lock (_gate)
        {
            var idx = _settings.SavedRules.FindIndex(r => string.Equals(r.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _settings.SavedRules[idx] = rule;
            }
            else
            {
                _settings.SavedRules.Add(rule);
            }

            if (!rule.IsEnabled || !rule.AcceptedByUser)
            {
                _cpuEngine.RemoveRuleAcrossAllLeases(rule.RuleId, $"Rule '{rule.Name}' disabled");
            }

            _settingsStore.Save(_settings);
        }
    }

    public bool RemoveSavedRule(string ruleId)
    {
        lock (_gate)
        {
            var existing = _settings.SavedRules.FirstOrDefault(r => string.Equals(r.RuleId, ruleId, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                return false;
            }

            _settings.SavedRules.Remove(existing);
            _cpuEngine.RemoveRuleAcrossAllLeases(ruleId, $"Deleted saved rule '{existing.Name}'");
            _settingsStore.Save(_settings);
            return true;
        }
    }

    public void AddExclusion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (!_settings.Exclusions.Contains(identity))
            {
                _settings.Exclusions.Add(identity);
                _settingsStore.Save(_settings);
            }
            _cpuEngine.AddExclusion(identity);
        }
    }

    public void RemoveExclusion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (_settings.Exclusions.Remove(identity))
            {
                _settingsStore.Save(_settings);
            }
            _cpuEngine.RemoveExclusion(identity);
        }
    }

    public void AddGameExecutable(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (!_settings.GameExecutables.Contains(identity))
            {
                _settings.GameExecutables.Add(identity);
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool RemoveGameExecutable(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            var ok = _settings.GameExecutables.Remove(identity);
            if (ok)
            {
                _settingsStore.Save(_settings);
            }
            return ok;
        }
    }

    public void AddGamingBackgroundTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (!_settings.GamingEligibleBackgroundApps.Contains(identity))
            {
                _settings.GamingEligibleBackgroundApps.Add(identity);
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool RemoveGamingBackgroundTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            var ok = _settings.GamingEligibleBackgroundApps.Remove(identity);
            if (ok)
            {
                _settingsStore.Save(_settings);
            }
            return ok;
        }
    }

    public void AddGamingProtectedCompanion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (!_settings.GamingProtectedCompanionApps.Contains(identity))
            {
                _settings.GamingProtectedCompanionApps.Add(identity);
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool RemoveGamingProtectedCompanion(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            var ok = _settings.GamingProtectedCompanionApps.Remove(identity);
            if (ok)
            {
                _settingsStore.Save(_settings);
            }
            return ok;
        }
    }

    public void SetManualGamingSession(bool active)
    {
        lock (_gate)
        {
            _settings.ManualGamingSessionActive = active;
            if (!active && _activeRunningGames.Count == 0)
            {
                _gamingSessionStartedUtc = null;
                _cpuEngine.RemoveRuleAcrossAllLeases(GamingSessionRuleId, "User stopped manual Gaming session");
            }
            _settingsStore.Save(_settings);
        }
    }

    public void SetAllowBatteryEfficiencyOnAcPower(bool allow)
    {
        lock (_gate)
        {
            _settings.AllowBatteryEfficiencyOnAcPower = allow;
            if (!allow && !_powerProvider.GetCurrentPowerState().IsOnBatteryPower && _wasBatteryPolicyActive)
            {
                _wasBatteryPolicyActive = false;
                _cpuEngine.RemoveRuleAcrossAllLeases(BatterySessionRuleId, "Disabled AC override for Battery profile");
            }
            _settingsStore.Save(_settings);
        }
    }

    public void StopAllActiveSessionsAndRules()
    {
        lock (_gate)
        {
            _settings.ManualGamingSessionActive = false;
            _settings.AllowBatteryEfficiencyOnAcPower = false;
            _activeRunningGames.Clear();
            _gamingSessionStartedUtc = null;
            _wasBatteryPolicyActive = false;
            foreach (var r in _settings.SavedRules)
            {
                r.IsEnabled = false;
            }
            _settingsStore.Save(_settings);
        }
    }

    public void AddBatteryTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            if (!_settings.BatteryApprovedBackgroundApps.Contains(identity))
            {
                _settings.BatteryApprovedBackgroundApps.Add(identity);
                _settingsStore.Save(_settings);
            }
        }
    }

    public bool RemoveBatteryTarget(ExecutableIdentity identity)
    {
        lock (_gate)
        {
            var ok = _settings.BatteryApprovedBackgroundApps.Remove(identity);
            if (ok)
            {
                _settingsStore.Save(_settings);
            }
            return ok;
        }
    }

    /// <summary>
    /// Evaluates active profile policies, gaming session lifecycle (including multiple simultaneous games),
    /// battery power transitions, and accepted user rules against the latest telemetry snapshot.
    /// </summary>
    public void EvaluateTick(SystemTelemetrySnapshot snapshot)
    {
        // Let underlying CpuControlEngine handle exit pruning, foreground restores, expirations, and hysteresis first
        _cpuEngine.ProcessTelemetryTick(snapshot);

        lock (_gate)
        {
            if (_cpuEngine.IsPaused)
            {
                return;
            }

            var profile = _settings.ActiveProfile;

            // 1. Evaluate Saved Per-Application Rules accepted & enabled by the user
            ApplySavedRulesForProfileLocked(snapshot, profile);

            // 2. Evaluate Gaming Session rules when Gaming profile is active (or detect running games)
            if (profile == RavanProfileKind.Gaming)
            {
                EvaluateGamingSessionLocked(snapshot);
            }

            // 3. Evaluate Battery Power Efficiency rules when Battery profile is active
            if (profile == RavanProfileKind.Battery)
            {
                EvaluateBatterySessionLocked(snapshot);
            }
        }
    }

    private void ApplySavedRulesForProfileLocked(SystemTelemetrySnapshot snapshot, RavanProfileKind profile)
    {
        var applicableRules = _settings.SavedRules
            .Where(r => r.IsEnabled && r.AcceptedByUser && DoesRuleApplyToProfile(r, profile))
            .ToList();

        if (applicableRules.Count == 0)
        {
            return;
        }

        var activeChanges = _cpuEngine.GetActivePriorityChanges()
            .ToDictionary(c => c.Identity);

        foreach (var proc in snapshot.Processes)
        {
            if (proc.IsForeground || proc.IsProtectedOrCritical || proc.Identity is not { IsValid: true } id)
            {
                continue;
            }

            if (IsGamingProtectedProcessLocked(proc, profile == RavanProfileKind.Gaming))
            {
                continue;
            }

            foreach (var rule in applicableRules)
            {
                if (!rule.TargetExecutable.Matches(proc.ProcessName, proc.ExecutablePath))
                {
                    continue;
                }

                // Skip re-applying if grant already present OR if user manually overrode priority externally
                if (activeChanges.TryGetValue(id, out var existing) &&
                    existing.ActiveGrants.Any(g => string.Equals(g.RuleId, rule.RuleId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                _ = _cpuEngine.ApplyPriorityRule(
                    proc.Pid,
                    proc.ProcessName,
                    proc.ExecutablePath,
                    ruleId: rule.RuleId,
                    ruleLabel: string.IsNullOrWhiteSpace(rule.Name) ? $"Rule: {rule.TargetExecutable.DisplayName}" : rule.Name,
                    triggerDescription: $"Accepted {profile} rule",
                    explicitTargetPriority: rule.TargetPriority,
                    enableEfficiencyEcoQos: rule.EnableEfficiencyEcoQos,
                    disallowForeground: true);
            }
        }
    }

    private void EvaluateGamingSessionLocked(SystemTelemetrySnapshot snapshot)
    {
        // Find all currently live matching game process instances (PID + CreationTime)
        var liveMatchingGames = new HashSet<ProcessIdentity>();
        foreach (var proc in snapshot.Processes)
        {
            if (proc.Identity is not { IsValid: true } id)
            {
                continue;
            }

            if (_settings.GameExecutables.Any(g => g.Matches(proc.ProcessName, proc.ExecutablePath)))
            {
                liveMatchingGames.Add(id);
                // Protect the game itself: if any Ravan priority reduction is currently active on the game, undo it!
                _ = _cpuEngine.UndoAllForProcess(id, "Protected active game executable");
            }
        }

        var wasActive = _activeRunningGames.Count > 0 || _gamingSessionStartedUtc.HasValue;
        _activeRunningGames.Clear();
        foreach (var g in liveMatchingGames)
        {
            _activeRunningGames.Add(g);
        }

        var isNowActive = _activeRunningGames.Count > 0 || _settings.ManualGamingSessionActive;

        if (!isNowActive)
        {
            if (wasActive)
            {
                // Last matching game exited! Restore all gaming-session owned priority changes
                // (while preserving any independent non-gaming rules!).
                _gamingSessionStartedUtc = null;
                _cpuEngine.RemoveRuleAcrossAllLeases(GamingSessionRuleId, "Last matching game exited");
            }
            return;
        }

        if (!wasActive)
        {
            _gamingSessionStartedUtc = snapshot.TimestampUtc;
        }

        var activeChanges = _cpuEngine.GetActivePriorityChanges().ToDictionary(c => c.Identity);

        foreach (var proc in snapshot.Processes)
        {
            if (proc.IsForeground || proc.IsProtectedOrCritical || proc.Identity is not { IsValid: true } id)
            {
                continue;
            }

            // Protect the game(s), anti-cheat, core audio, and user-selected recording/streaming/voice-chat apps!
            if (IsGamingProtectedProcessLocked(proc, includeGamingCompanions: true))
            {
                if (activeChanges.ContainsKey(id))
                {
                    _ = _cpuEngine.RemoveRuleFromProcess(id, GamingSessionRuleId, "Protected gaming companion/audio/anti-cheat");
                }
                continue;
            }

            if (!_settings.GamingEligibleBackgroundApps.Any(bg => bg.Matches(proc.ProcessName, proc.ExecutablePath)))
            {
                continue;
            }

            if (activeChanges.TryGetValue(id, out var existing) &&
                existing.ActiveGrants.Any(g => string.Equals(g.RuleId, GamingSessionRuleId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _ = _cpuEngine.ApplyPriorityRule(
                proc.Pid,
                proc.ProcessName,
                proc.ExecutablePath,
                ruleId: GamingSessionRuleId,
                ruleLabel: "Gaming Session Background Rule",
                triggerDescription: $"Active game session ({_activeRunningGames.Count} game instance(s) running)",
                explicitTargetPriority: PriorityLevel.BelowNormal,
                enableEfficiencyEcoQos: false,
                disallowForeground: true);
        }
    }

    private void EvaluateBatterySessionLocked(SystemTelemetrySnapshot snapshot)
    {
        var power = _powerProvider.GetCurrentPowerState();
        var shouldActivate = power.IsOnBatteryPower || _settings.AllowBatteryEfficiencyOnAcPower;
        if (!shouldActivate)
        {
            if (_wasBatteryPolicyActive)
            {
                _wasBatteryPolicyActive = false;
                _cpuEngine.RemoveRuleAcrossAllLeases(BatterySessionRuleId, "System switched to AC power");
            }
            return;
        }

        _wasBatteryPolicyActive = true;
        var activeChanges = _cpuEngine.GetActivePriorityChanges().ToDictionary(c => c.Identity);

        foreach (var proc in snapshot.Processes)
        {
            if (proc.IsForeground || proc.IsProtectedOrCritical || proc.Identity is not { IsValid: true } id)
            {
                continue;
            }

            if (!_settings.BatteryApprovedBackgroundApps.Any(b => b.Matches(proc.ProcessName, proc.ExecutablePath)))
            {
                continue;
            }

            if (activeChanges.TryGetValue(id, out var existing) &&
                existing.ActiveGrants.Any(g => string.Equals(g.RuleId, BatterySessionRuleId, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            _ = _cpuEngine.ApplyPriorityRule(
                proc.Pid,
                proc.ProcessName,
                proc.ExecutablePath,
                ruleId: BatterySessionRuleId,
                ruleLabel: "Battery Efficiency Policy",
                triggerDescription: power.StatusSummary,
                explicitTargetPriority: PriorityLevel.Idle,
                enableEfficiencyEcoQos: power.SupportsEcoQosEfficiencyMode,
                disallowForeground: true);
        }
    }

    private bool IsGamingProtectedProcessLocked(ProcessSample proc, bool includeGamingCompanions)
    {
        if (ProcessSafetyGuard.IsAntiCheatOrCoreAudio(proc.ProcessName))
        {
            return true;
        }

        if (_settings.GameExecutables.Any(g => g.Matches(proc.ProcessName, proc.ExecutablePath)))
        {
            return true;
        }

        if (includeGamingCompanions &&
            _settings.GamingProtectedCompanionApps.Any(c => c.Matches(proc.ProcessName, proc.ExecutablePath)))
        {
            return true;
        }

        return false;
    }

    private static bool DoesRuleApplyToProfile(SavedProcessRule rule, RavanProfileKind profile) =>
        profile switch
        {
            RavanProfileKind.Everyday => rule.ApplyInEveryday,
            RavanProfileKind.Gaming => rule.ApplyInGaming,
            RavanProfileKind.Battery => rule.ApplyInBattery,
            _ => false
        };
}
