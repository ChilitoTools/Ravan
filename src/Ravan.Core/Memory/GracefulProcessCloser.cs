using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Ravan.Core.Control;
using Ravan.Core.Interop;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.Core.Memory;

public enum GracefulCloseOutcome
{
    Exited = 0,
    RemainedOpenOrDeclined = 1,
    NoClosableWindow = 2,
    BlockedBySafetyGuard = 3,
    AlreadyExited = 4
}

public sealed record GracefulCloseReport(
    GracefulCloseOutcome Outcome,
    int Pid,
    string ProcessName,
    int WindowsMessagedCount,
    TimeSpan SamplingInterval,
    SystemMemorySnapshot BeforeMemory,
    SystemMemorySnapshot AfterMemory,
    long? AvailablePhysicalDeltaBytes,
    long? CommitChargeDeltaBytes,
    string PlainLanguageResult,
    string AttributionDisclaimer);

/// <summary>
/// Sends documented WM_CLOSE messages to real top-level application windows (never TerminateProcess/Kill)
/// so applications can display their own save prompts, and performs a follow-up system memory measurement.
/// </summary>
public static class GracefulProcessCloser
{
    private static readonly HashSet<string> IgnoredInjectedWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "UAC_InputIndicatorOverlayWnd",
        "UAC Input Indicator",
        "IME",
        "MSCTFIME UI",
        "CiceroUIWndFrame",
        "CicLoaderWndClass",
        "Touch Tooltip Window",
        "tooltips_class32"
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    public const string PreActionUnsavedWorkWarning =
        "Graceful Close sends a standard close request (WM_CLOSE) to the application so it can prompt you to save open documents. " +
        "Warning: if the application closes without saving, reopening it later cannot restore unsaved work.";

    public const string FollowUpAttributionNote =
        "Note: System-wide Available RAM and Commit Charge changes reflect all concurrent Windows activity during the measurement interval, not solely the closed application.";

    public static async Task<GracefulCloseReport> RequestGracefulCloseAsync(
        int pid,
        string processName,
        string? executablePath,
        TimeSpan waitForExitTimeout,
        TimeSpan postExitSettleDelay,
        CancellationToken cancellationToken = default)
    {
        var beforeTime = DateTimeOffset.UtcNow;
        var beforeMem = Win32TelemetryProvider.CaptureSystemMemory();

        var safety = ProcessSafetyGuard.EvaluateForPriorityControl(
            pid,
            processName,
            executablePath,
            isForeground: false,
            disallowForeground: false);

        if (!safety.IsAllowed)
        {
            return new GracefulCloseReport(
                GracefulCloseOutcome.BlockedBySafetyGuard,
                pid,
                processName,
                0,
                TimeSpan.Zero,
                beforeMem,
                beforeMem,
                0,
                0,
                $"Cannot close '{processName}' (PID {pid}): {safety.ReasonIfBlocked}",
                FollowUpAttributionNote);
        }

        var hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (hProcess == IntPtr.Zero)
        {
            var afterEarly = Win32TelemetryProvider.CaptureSystemMemory();
            return BuildReport(
                GracefulCloseOutcome.AlreadyExited,
                pid,
                processName,
                0,
                DateTimeOffset.UtcNow - beforeTime,
                beforeMem,
                afterEarly,
                $"'{processName}' (PID {pid}) was no longer running.");
        }

        ProcessIdentity identity;
        try
        {
            if (!NativeMethods.GetProcessTimes(hProcess, out var createFt, out var exitFt, out _, out _) ||
                exitFt.ToTicks() != 0)
            {
                var afterEarly = Win32TelemetryProvider.CaptureSystemMemory();
                return BuildReport(
                    GracefulCloseOutcome.AlreadyExited,
                    pid,
                    processName,
                    0,
                    DateTimeOffset.UtcNow - beforeTime,
                    beforeMem,
                    afterEarly,
                    $"'{processName}' (PID {pid}) had already exited.");
            }

            identity = new ProcessIdentity(pid, createFt.ToTicks());
        }
        finally
        {
            NativeMethods.CloseHandle(hProcess);
        }

        var targetWindows = FindClosableTopLevelWindows((uint)pid);
        if (targetWindows.Count == 0)
        {
            var afterNoWin = Win32TelemetryProvider.CaptureSystemMemory();
            return BuildReport(
                GracefulCloseOutcome.NoClosableWindow,
                pid,
                processName,
                0,
                DateTimeOffset.UtcNow - beforeTime,
                beforeMem,
                afterNoWin,
                $"'{processName}' (PID {pid}) has no visible top-level application window to receive a graceful close request. Ravan does not force-terminate windowless processes.");
        }

        var posted = 0;
        foreach (var hwnd in targetWindows)
        {
            if (NativeMethods.PostMessageW(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero))
            {
                posted++;
            }
        }

        var deadline = DateTimeOffset.UtcNow + waitForExitTimeout;
        var exited = false;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (!JobObjectCpuCapController.IsIdentityStillAlive(identity))
            {
                exited = true;
                break;
            }

            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }

        if (!exited && !JobObjectCpuCapController.IsIdentityStillAlive(identity))
        {
            exited = true;
        }

        if (exited && postExitSettleDelay > TimeSpan.Zero)
        {
            await Task.Delay(postExitSettleDelay, cancellationToken).ConfigureAwait(false);
        }

        var afterMem = Win32TelemetryProvider.CaptureSystemMemory();
        var elapsed = DateTimeOffset.UtcNow - beforeTime;

        if (exited)
        {
            var availDelta = (afterMem.AvailablePhysicalBytes ?? 0) - (beforeMem.AvailablePhysicalBytes ?? 0);
            var commitDelta = (afterMem.CommitTotalBytes ?? 0) - (beforeMem.CommitTotalBytes ?? 0);
            return BuildReport(
                GracefulCloseOutcome.Exited,
                pid,
                processName,
                posted,
                elapsed,
                beforeMem,
                afterMem,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"'{processName}' (PID {pid}) exited cleanly. Over the {elapsed.TotalSeconds:F1}s measurement interval: Available RAM changed by {FormattingHelpers.FormatSignedBytesDelta(availDelta)} (now {FormattingHelpers.FormatBytesOrUnavailable(afterMem.AvailablePhysicalBytes)}) and System Commit changed by {FormattingHelpers.FormatSignedBytesDelta(commitDelta)} (now {FormattingHelpers.FormatBytesOrUnavailable(afterMem.CommitTotalBytes)})."));
        }

        return BuildReport(
            GracefulCloseOutcome.RemainedOpenOrDeclined,
            pid,
            processName,
            posted,
            elapsed,
            beforeMem,
            afterMem,
            string.Create(
                CultureInfo.InvariantCulture,
                $"'{processName}' (PID {pid}) remained open after {elapsed.TotalSeconds:F1}s (it may be displaying an unsaved-work prompt or declined closure). Ravan left the application running safely."));
    }

    public static IReadOnlyList<IntPtr> FindClosableTopLevelWindows(uint targetPid)
    {
        var primaryTitled = new List<IntPtr>();
        var fallbackAppWindows = new List<IntPtr>();

        NativeMethods.EnumWindows((hWnd, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(hWnd, out var winPid);
            if (winPid != targetPid)
            {
                return true;
            }

            if (!NativeMethods.IsWindowVisible(hWnd))
            {
                return true;
            }

            if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
            {
                return true;
            }

            var classSb = new StringBuilder(256);
            _ = GetClassNameW(hWnd, classSb, classSb.Capacity);
            var cls = classSb.ToString();
            if (IgnoredInjectedWindowClasses.Contains(cls))
            {
                return true;
            }

            var titleSb = new StringBuilder(256);
            _ = GetWindowTextW(hWnd, titleSb, titleSb.Capacity);
            if (titleSb.Length > 0)
            {
                primaryTitled.Add(hWnd);
            }
            else
            {
                fallbackAppWindows.Add(hWnd);
            }

            return true;
        }, IntPtr.Zero);

        return primaryTitled.Count > 0 ? primaryTitled : fallbackAppWindows;
    }

    private static GracefulCloseReport BuildReport(
        GracefulCloseOutcome outcome,
        int pid,
        string processName,
        int messagedCount,
        TimeSpan interval,
        SystemMemorySnapshot before,
        SystemMemorySnapshot after,
        string message)
    {
        long? availDelta = before.AvailablePhysicalBytes.HasValue && after.AvailablePhysicalBytes.HasValue
            ? after.AvailablePhysicalBytes.Value - before.AvailablePhysicalBytes.Value
            : null;
        long? commitDelta = before.CommitTotalBytes.HasValue && after.CommitTotalBytes.HasValue
            ? after.CommitTotalBytes.Value - before.CommitTotalBytes.Value
            : null;

        return new GracefulCloseReport(
            outcome,
            pid,
            processName,
            messagedCount,
            interval,
            before,
            after,
            availDelta,
            commitDelta,
            message,
            FollowUpAttributionNote);
    }
}
