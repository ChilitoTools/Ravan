using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using Ravan.Core.Interop;
using Ravan.Core.Models;

namespace Ravan.Core.Control;

public sealed record ActiveJobCapInfo(
    ProcessIdentity Identity,
    string ProcessName,
    string? ExecutablePath,
    int CapPercent,
    uint CpuRatePer10000,
    DateTimeOffset AppliedAtUtc,
    bool LaunchedByRavan,
    string TriggerDescription)
{
    public string EffectSummary =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"Hard CPU ceiling at {CapPercent}% of total logical processors ({CpuRatePer10000}/10,000 cycles; child processes share budget).");
}

public sealed record JobCapOperationResult(
    bool Succeeded,
    string Message,
    ActiveJobCapInfo? CapInfo = null);

/// <summary>
/// Manages documented Windows Job Object hard CPU rate caps (JOBOBJECT_CPU_RATE_CONTROL_INFORMATION).
/// Never sets JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE so closing handles or exiting Ravan never terminates user processes.
/// </summary>
public sealed class JobObjectCpuCapController : IDisposable
{
    private sealed class ManagedJobEntry
    {
        public required IntPtr JobHandle { get; init; }
        public required ActiveJobCapInfo Info { get; set; }
    }

    private readonly Dictionary<ProcessIdentity, ManagedJobEntry> _jobs = new();
    private readonly Dictionary<ProcessIdentity, IntPtr> _dormantJobHandles = new();
    private readonly object _gate = new();
    private bool _disposed;

    public IReadOnlyList<ActiveJobCapInfo> GetActiveCaps()
    {
        lock (_gate)
        {
            PruneExitedLocked();
            return _jobs.Values.Select(v => v.Info).OrderByDescending(i => i.AppliedAtUtc).ToList();
        }
    }

    /// <summary>
    /// Launches an executable inside a dedicated Windows Job Object with a hard CPU rate ceiling.
    /// Uses CREATE_SUSPENDED so the job ceiling is attached before instruction execution resumes.
    /// </summary>
    public JobCapOperationResult LaunchWithCpuCap(
        string executablePath,
        string? arguments,
        string? workingDirectory,
        int capPercent)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
        {
            return new JobCapOperationResult(false, $"Executable not found: '{executablePath}'.");
        }

        capPercent = Math.Clamp(capPercent, 1, 99);
        var cpuRate = (uint)(capPercent * 100);

        var hJob = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
        if (hJob == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            return new JobCapOperationResult(false, $"CreateJobObjectW failed (Win32 error {err}: {new Win32Exception(err).Message}).");
        }

        if (!ConfigureJobCpuRate(hJob, enable: true, cpuRate, out var rateError))
        {
            NativeMethods.CloseHandle(hJob);
            return new JobCapOperationResult(false, rateError);
        }

        var cmdLine = string.IsNullOrWhiteSpace(arguments)
            ? $"\"{executablePath}\""
            : $"\"{executablePath}\" {arguments}";

        var workDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : Path.GetDirectoryName(executablePath);

        var si = new NativeMethods.STARTUPINFOW
        {
            cb = (uint)Marshal.SizeOf<NativeMethods.STARTUPINFOW>()
        };

        var created = NativeMethods.CreateProcessW(
            lpApplicationName: executablePath,
            lpCommandLine: cmdLine,
            lpProcessAttributes: IntPtr.Zero,
            lpThreadAttributes: IntPtr.Zero,
            bInheritHandles: false,
            dwCreationFlags: NativeMethods.CREATE_SUSPENDED,
            lpEnvironment: IntPtr.Zero,
            lpCurrentDirectory: workDir,
            ref si,
            out var pi);

        if (!created)
        {
            var err = Marshal.GetLastWin32Error();
            NativeMethods.CloseHandle(hJob);
            return new JobCapOperationResult(false, $"Failed to launch '{executablePath}' (Win32 error {err}: {new Win32Exception(err).Message}).");
        }

        try
        {
            if (!NativeMethods.AssignProcessToJobObject(hJob, pi.hProcess))
            {
                var err = Marshal.GetLastWin32Error();
                // Resume process anyway or terminate? Since we haven't started user work yet and user explicitly asked for capped launch,
                // resume it only if desired? No: if job assignment fails before resume, resume it uncapped would violate ceiling silently—Wait:
                // on Windows 10/11 nested jobs always succeed for a brand-new child created by us; if it ever fails, resume and report clearly!
                _ = NativeMethods.ResumeThread(pi.hThread);
                NativeMethods.CloseHandle(hJob);
                return new JobCapOperationResult(
                    false,
                    $"Process launched (PID {pi.dwProcessId}), but Windows rejected job assignment (Win32 error {err}: {new Win32Exception(err).Message}).");
            }

            long creationFileTime = 0;
            if (NativeMethods.GetProcessTimes(pi.hProcess, out var createFt, out _, out _, out _))
            {
                creationFileTime = createFt.ToTicks();
            }

            _ = NativeMethods.ResumeThread(pi.hThread);

            var identity = new ProcessIdentity(unchecked((int)pi.dwProcessId), creationFileTime);
            var info = new ActiveJobCapInfo(
                Identity: identity,
                ProcessName: Path.GetFileNameWithoutExtension(executablePath),
                ExecutablePath: executablePath,
                CapPercent: capPercent,
                CpuRatePer10000: cpuRate,
                AppliedAtUtc: DateTimeOffset.UtcNow,
                LaunchedByRavan: true,
                TriggerDescription: "Explicit user Job Object launch");

            lock (_gate)
            {
                _jobs[identity] = new ManagedJobEntry
                {
                    JobHandle = hJob,
                    Info = info
                };
            }

            return new JobCapOperationResult(
                true,
                string.Create(CultureInfo.InvariantCulture, $"Launched '{info.ProcessName}' (PID {identity.Pid}) with a {capPercent}% hard CPU cap."),
                info);
        }
        finally
        {
            NativeMethods.CloseHandle(pi.hThread);
            NativeMethods.CloseHandle(pi.hProcess);
        }
    }

    /// <summary>
    /// Attaches a new Job Object CPU cap to an eligible already-running process where Windows nested jobs permit it.
    /// Explicitly detects and explains incompatible job configurations or access denials.
    /// </summary>
    public JobCapOperationResult AttachCpuCapToRunningProcess(
        int pid,
        string processName,
        string? executablePath,
        int capPercent,
        IReadOnlyCollection<ExecutableIdentity>? userExclusions = null)
    {
        var safety = ProcessSafetyGuard.EvaluateForPriorityControl(
            pid,
            processName,
            executablePath,
            isForeground: false,
            disallowForeground: false,
            userExclusions);

        if (!safety.IsAllowed)
        {
            return new JobCapOperationResult(false, safety.ReasonIfBlocked);
        }

        capPercent = Math.Clamp(capPercent, 1, 99);
        var cpuRate = (uint)(capPercent * 100);

        var hProcess = NativeMethods.OpenProcess(
            NativeMethods.PROCESS_SET_INFORMATION | NativeMethods.PROCESS_TERMINATE | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);

        if (hProcess == IntPtr.Zero)
        {
            var err = Marshal.GetLastWin32Error();
            return new JobCapOperationResult(
                false,
                $"Cannot attach CPU cap to '{processName}' (PID {pid}): Windows denied required job-assignment rights (Win32 error {err}). Launch the application via Ravan's Job Launcher instead.");
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out _, out _, out _))
            {
                return new JobCapOperationResult(false, "Could not verify target process creation timestamp.");
            }

            var identity = new ProcessIdentity(pid, createFt.ToTicks());

            lock (_gate)
            {
                if (_jobs.ContainsKey(identity))
                {
                    return UpdateCpuCap(identity, capPercent);
                }

                if (_dormantJobHandles.Remove(identity, out var existingJobHandle))
                {
                    if (!ConfigureJobCpuRate(existingJobHandle, enable: true, cpuRate, out var reuseErr))
                    {
                        _dormantJobHandles[identity] = existingJobHandle;
                        return new JobCapOperationResult(false, reuseErr);
                    }

                    var reusedInfo = new ActiveJobCapInfo(
                        Identity: identity,
                        ProcessName: processName,
                        ExecutablePath: executablePath,
                        CapPercent: capPercent,
                        CpuRatePer10000: cpuRate,
                        AppliedAtUtc: DateTimeOffset.UtcNow,
                        LaunchedByRavan: false,
                        TriggerDescription: "Re-enabled Windows Job Object CPU cap");

                    _jobs[identity] = new ManagedJobEntry
                    {
                        JobHandle = existingJobHandle,
                        Info = reusedInfo
                    };

                    return new JobCapOperationResult(
                        true,
                        string.Create(CultureInfo.InvariantCulture, $"Re-applied {capPercent}% hard CPU cap to '{processName}' (PID {pid})."),
                        reusedInfo);
                }
            }

            NativeMethods.IsProcessInJob(hProcess, IntPtr.Zero, out var alreadyInOuterJob);

            var hJob = NativeMethods.CreateJobObjectW(IntPtr.Zero, null);
            if (hJob == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                return new JobCapOperationResult(false, $"CreateJobObjectW failed (Win32 error {err}).");
            }

            if (!ConfigureJobCpuRate(hJob, enable: true, cpuRate, out var rateErr))
            {
                NativeMethods.CloseHandle(hJob);
                return new JobCapOperationResult(false, rateErr);
            }

            if (!NativeMethods.AssignProcessToJobObject(hJob, hProcess))
            {
                var err = Marshal.GetLastWin32Error();
                NativeMethods.CloseHandle(hJob);
                var jobDetail = alreadyInOuterJob
                    ? "The process is already inside an incompatible Windows Job Object hierarchy that restricts nested CPU rate assignment."
                    : $"Win32 error {err}: {new Win32Exception(err).Message}.";
                return new JobCapOperationResult(
                    false,
                    $"Cannot attach CPU cap to running '{processName}' (PID {pid}). {jobDetail} Launch it directly from Ravan's CPU Cap Launcher instead.");
            }

            var info = new ActiveJobCapInfo(
                Identity: identity,
                ProcessName: processName,
                ExecutablePath: executablePath,
                CapPercent: capPercent,
                CpuRatePer10000: cpuRate,
                AppliedAtUtc: DateTimeOffset.UtcNow,
                LaunchedByRavan: false,
                TriggerDescription: alreadyInOuterJob
                    ? "Attached nested Windows Job Object CPU cap"
                    : "Attached Windows Job Object CPU cap");

            lock (_gate)
            {
                _jobs[identity] = new ManagedJobEntry
                {
                    JobHandle = hJob,
                    Info = info
                };
            }

            return new JobCapOperationResult(
                true,
                string.Create(CultureInfo.InvariantCulture, $"Applied {capPercent}% hard CPU cap to '{processName}' (PID {pid})."),
                info);
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    /// <summary>
    /// Modifies the CPU ceiling percentage dynamically while the target process continues running.
    /// </summary>
    public JobCapOperationResult UpdateCpuCap(ProcessIdentity identity, int newCapPercent)
    {
        newCapPercent = Math.Clamp(newCapPercent, 1, 99);
        var cpuRate = (uint)(newCapPercent * 100);

        lock (_gate)
        {
            if (!_jobs.TryGetValue(identity, out var entry))
            {
                return new JobCapOperationResult(false, $"No active Ravan CPU cap found for PID {identity.Pid}.");
            }

            if (!IsIdentityStillAlive(identity))
            {
                NativeMethods.CloseHandle(entry.JobHandle);
                _jobs.Remove(identity);
                return new JobCapOperationResult(false, $"Target process (PID {identity.Pid}) has already exited.");
            }

            if (!ConfigureJobCpuRate(entry.JobHandle, enable: true, cpuRate, out var err))
            {
                return new JobCapOperationResult(false, err);
            }

            entry.Info = entry.Info with
            {
                CapPercent = newCapPercent,
                CpuRatePer10000 = cpuRate
            };

            return new JobCapOperationResult(
                true,
                string.Create(CultureInfo.InvariantCulture, $"Updated CPU cap on '{entry.Info.ProcessName}' (PID {identity.Pid}) to {newCapPercent}%."),
                entry.Info);
        }
    }

    /// <summary>
    /// Disables the Job Object CPU rate control while keeping the target running.
    /// Retains the disabled job handle while the process lives so re-capping the same process works seamlessly.
    /// </summary>
    public JobCapOperationResult RemoveCpuCap(ProcessIdentity identity)
    {
        lock (_gate)
        {
            if (!_jobs.Remove(identity, out var entry))
            {
                return new JobCapOperationResult(false, $"No active CPU cap owned for PID {identity.Pid}.");
            }

            var alive = IsIdentityStillAlive(identity);
            var ok = ConfigureJobCpuRate(entry.JobHandle, enable: false, cpuRate: 0, out var err);

            if (!alive)
            {
                NativeMethods.CloseHandle(entry.JobHandle);
                return new JobCapOperationResult(true, $"Target '{entry.Info.ProcessName}' (PID {identity.Pid}) already exited; released job handle.");
            }

            _dormantJobHandles[identity] = entry.JobHandle;

            return ok
                ? new JobCapOperationResult(true, $"Removed CPU cap from '{entry.Info.ProcessName}' (PID {identity.Pid}); target continues running uncapped.")
                : new JobCapOperationResult(false, $"Failed to clear job rate control on PID {identity.Pid}: {err}");
        }
    }

    public int RemoveAllCaps()
    {
        List<ProcessIdentity> keys;
        lock (_gate)
        {
            keys = _jobs.Keys.ToList();
        }

        var count = 0;
        foreach (var k in keys)
        {
            if (RemoveCpuCap(k).Succeeded)
            {
                count++;
            }
        }

        return count;
    }

    private void PruneExitedLocked()
    {
        List<ProcessIdentity>? dead = null;
        foreach (var kvp in _jobs)
        {
            if (!IsIdentityStillAlive(kvp.Key))
            {
                dead ??= new List<ProcessIdentity>();
                dead.Add(kvp.Key);
            }
        }

        if (dead is not null)
        {
            foreach (var id in dead)
            {
                if (_jobs.Remove(id, out var entry))
                {
                    NativeMethods.CloseHandle(entry.JobHandle);
                }
            }
        }

        List<ProcessIdentity>? deadDormant = null;
        foreach (var kvp in _dormantJobHandles)
        {
            if (!IsIdentityStillAlive(kvp.Key))
            {
                deadDormant ??= new List<ProcessIdentity>();
                deadDormant.Add(kvp.Key);
            }
        }

        if (deadDormant is not null)
        {
            foreach (var id in deadDormant)
            {
                if (_dormantJobHandles.Remove(id, out var h))
                {
                    NativeMethods.CloseHandle(h);
                }
            }
        }
    }

    private static bool ConfigureJobCpuRate(IntPtr hJob, bool enable, uint cpuRate, out string errorMessage)
    {
        var info = new NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION
        {
            ControlFlags = enable
                ? NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_ENABLE | NativeMethods.JOB_OBJECT_CPU_RATE_CONTROL_HARD_CAP
                : 0u,
            CpuRate = enable ? cpuRate : 0u
        };

        var ok = NativeMethods.SetInformationJobObject(
            hJob,
            NativeMethods.JobObjectCpuRateControlInformation,
            ref info,
            (uint)Marshal.SizeOf<NativeMethods.JOBOBJECT_CPU_RATE_CONTROL_INFORMATION>());

        if (!ok)
        {
            var err = Marshal.GetLastWin32Error();
            errorMessage = $"SetInformationJobObject(JobObjectCpuRateControlInformation) failed (Win32 error {err}: {new Win32Exception(err).Message}).";
            return false;
        }

        errorMessage = "";
        return true;
    }

    public static bool IsIdentityStillAlive(ProcessIdentity identity)
    {
        if (!identity.IsValid)
        {
            return false;
        }

        var hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)identity.Pid);
        if (hProcess == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _))
            {
                return false;
            }

            if (createFt.ToTicks() != identity.CreationTimeFileTime)
            {
                return false;
            }

            // Note: exitFt is 0 while process is still active
            return exitFt.ToTicks() == 0;
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (_gate)
        {
            // Normal exit: clear rate limits so user processes continue uncapped, and close job handles.
            // Because JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE was never set, target processes never terminate.
            foreach (var entry in _jobs.Values)
            {
                _ = ConfigureJobCpuRate(entry.JobHandle, enable: false, cpuRate: 0, out _);
                NativeMethods.CloseHandle(entry.JobHandle);
            }
            _jobs.Clear();

            foreach (var h in _dormantJobHandles.Values)
            {
                NativeMethods.CloseHandle(h);
            }
            _dormantJobHandles.Clear();
        }
    }
}
