using Ravan.Core.Interop;
using Ravan.Core.Models;

namespace Ravan.Core.Control;

public sealed record SafetyEvaluation(bool IsAllowed, string ReasonIfBlocked);

/// <summary>
/// Evaluates whether a running process may be modified by Ravan's CPU or close actions.
/// Excludes critical, protected, security-sensitive, core OS, anti-cheat, audio engine,
/// Realtime, and other users' processes.
/// </summary>
public static class ProcessSafetyGuard
{
    private static readonly HashSet<string> ProtectedCoreExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "Secure System",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "lsaiso",
        "svchost",
        "fontdrvhost",
        "dwm",
        "explorer",
        "sihost",
        "taskhostw",
        "ctfmon",
        "audiodg",
        "MsMpEng",
        "MpDefenderCoreService",
        "NisSrv",
        "SecurityHealthService",
        "SecurityHealthSystray",
        "spoolsv",
        "WmiPrvSE",
        "SearchIndexer"
    };

    private static readonly string[] AntiCheatPrefixes =
    {
        "EasyAntiCheat",
        "BEService",
        "BattlEye",
        "vgk",
        "vgc",
        "EAAntiCheat",
        "Ricochet",
        "FACEIT",
        "PnkBstr"
    };

    public static bool IsAntiCheatOrCoreAudio(string processName)
    {
        var clean = StripExe(processName);
        if (string.Equals(clean, "audiodg", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        foreach (var prefix in AntiCheatPrefixes)
        {
            if (clean.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static SafetyEvaluation EvaluateForPriorityControl(
        int pid,
        string processName,
        string? executablePath,
        bool isForeground,
        bool disallowForeground,
        IReadOnlyCollection<ExecutableIdentity>? userExclusions = null)
    {
        if (pid <= 4)
        {
            return new SafetyEvaluation(false, "Kernel and system processes (PID <= 4) cannot be modified.");
        }

        if (pid == Environment.ProcessId)
        {
            return new SafetyEvaluation(false, "Ravan excludes itself from CPU throttling.");
        }

        var cleanName = StripExe(processName);
        if (ProtectedCoreExecutables.Contains(cleanName))
        {
            return new SafetyEvaluation(false, $"'{cleanName}' is a protected Windows, security, or desktop shell component.");
        }

        if (IsAntiCheatOrCoreAudio(cleanName))
        {
            return new SafetyEvaluation(false, $"'{cleanName}' is protected anti-cheat or Windows core audio software.");
        }

        if (userExclusions is not null)
        {
            foreach (var excl in userExclusions)
            {
                if (excl.Matches(processName, executablePath))
                {
                    return new SafetyEvaluation(false, $"'{processName}' is in your exclusion/protected list.");
                }
            }
        }

        if (disallowForeground && isForeground)
        {
            return new SafetyEvaluation(false, $"'{processName}' is currently the active foreground application.");
        }

        NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out var mySession);
        if (!NativeMethods.ProcessIdToSessionId((uint)pid, out var targetSession) ||
            targetSession == 0 ||
            targetSession != mySession)
        {
            return new SafetyEvaluation(false, "Process runs in system Session 0 or belongs to another user session.");
        }

        var hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | NativeMethods.PROCESS_SET_INFORMATION,
            false,
            (uint)pid);

        if (hProcess == IntPtr.Zero)
        {
            return new SafetyEvaluation(false, "Access denied by Windows (elevated, protected PPL, or another user's process). Monitoring continues normally.");
        }

        try
        {
            if (NativeMethods.IsProcessCritical(hProcess, out var isCritical) && isCritical)
            {
                return new SafetyEvaluation(false, "Process is marked OS-critical by Windows.");
            }

            if (!NativeMethods.OpenProcessToken(hProcess, NativeMethods.TOKEN_QUERY, out var hToken))
            {
                return new SafetyEvaluation(false, "Security token cannot be queried by standard user; process excluded.");
            }
            NativeMethods.CloseHandle(hToken);

            var prio = PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(hProcess));
            if (prio == PriorityLevel.Realtime)
            {
                return new SafetyEvaluation(false, "Realtime priority processes are never modified.");
            }

            if (prio == PriorityLevel.Unavailable)
            {
                return new SafetyEvaluation(false, "Current process priority could not be read.");
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }

        return new SafetyEvaluation(true, "");
    }

    private static string StripExe(string name)
    {
        var trimmed = name.Trim();
        return trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
    }
}
