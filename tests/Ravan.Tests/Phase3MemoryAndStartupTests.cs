using System.Diagnostics;
using Microsoft.Win32;
using Ravan.Core.Memory;
using Ravan.Core.Models;
using Ravan.Core.Startup;
using Xunit;
using Xunit.Abstractions;

namespace Ravan.Tests;

public sealed class Phase3MemoryAndStartupTests
{
    private readonly ITestOutputHelper _output;

    public Phase3MemoryAndStartupTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string HelperExePath => Path.Combine(AppContext.BaseDirectory, "Ravan.WorkloadHelper.exe");

    [Fact]
    public void MemoryDiagnostics_DistinguishesSystemPressureFromSingleAppFootprint_AndShortVsSustainedGrowth()
    {
        var engine = new MemoryDiagnosticsEngine();
        var t0 = DateTimeOffset.UtcNow;
        var heavyAppId = 9901;
        var creationFt = 123_456_789L;

        // 1. High single-app footprint (900 MB) with abundant free RAM (10 GB / 16 GB) -> NOT system pressure
        for (var i = 0; i < 5; i++)
        {
            var ts = t0.AddSeconds(i * 2);
            var mem = new SystemMemorySnapshot(
                TotalPhysicalBytes: 16L * 1024 * 1024 * 1024,
                AvailablePhysicalBytes: 10L * 1024 * 1024 * 1024,
                CommitTotalBytes: 8L * 1024 * 1024 * 1024,
                CommitLimitBytes: 20L * 1024 * 1024 * 1024,
                CommitPeakBytes: 9L * 1024 * 1024 * 1024,
                SystemCacheBytes: 4L * 1024 * 1024 * 1024,
                PageSizeBytes: 4096);

            // Short upward growth (+5 MB per tick over 8s = +20 MB total)
            var proc = new ProcessSample(
                Pid: heavyAppId,
                CreationTimeFileTime: creationFt,
                ProcessName: "LargeEditor",
                CpuPercent: 2.0,
                IsFirstCpuSample: false,
                WorkingSetBytes: (900L + i * 5) * 1024 * 1024,
                PrivateBytes: (850L + i * 5) * 1024 * 1024,
                ExecutablePath: @"C:\Apps\LargeEditor.exe",
                Priority: PriorityLevel.Normal,
                IsForeground: false,
                IsCurrentUserSession: true,
                IsProtectedOrCritical: false,
                SampleTimestampUtc: ts);

            engine.RecordTelemetryTick(new SystemTelemetrySnapshot(ts, 8.0, 12, TimeSpan.FromSeconds(2), mem, 0, new[] { proc }));
        }

        var calmDiag = engine.EvaluateCurrentWindow();
        Assert.Equal(MemoryPressureState.LargeAppFootprintNoSystemPressure, calmDiag.State);

        var shortTrend = engine.EvaluateProcessTrend(new ProcessIdentity(heavyAppId, creationFt), "LargeEditor");
        Assert.Equal(ProcessMemoryTrendClassification.ShortUpwardTrendInsufficientForLeak, shortTrend.Classification);

        // 2. Feed sustained low physical RAM (< 1.0 GB available) + persistent 90s private memory growth (+120 MB)
        var enginePressure = new MemoryDiagnosticsEngine();
        for (var i = 0; i < 12; i++)
        {
            var ts = t0.AddSeconds(i * 8); // 88s total span
            var mem = new SystemMemorySnapshot(
                TotalPhysicalBytes: 16L * 1024 * 1024 * 1024,
                AvailablePhysicalBytes: 900L * 1024 * 1024, // 900 MB free (< 1.5 GB threshold)
                CommitTotalBytes: 18L * 1024 * 1024 * 1024, // 90% of 20 GB commit limit
                CommitLimitBytes: 20L * 1024 * 1024 * 1024,
                CommitPeakBytes: 18L * 1024 * 1024 * 1024,
                SystemCacheBytes: 1L * 1024 * 1024 * 1024,
                PageSizeBytes: 4096);

            var proc = new ProcessSample(
                Pid: heavyAppId,
                CreationTimeFileTime: creationFt,
                ProcessName: "GrowingWorker",
                CpuPercent: 5.0,
                IsFirstCpuSample: false,
                WorkingSetBytes: (500L + i * 12) * 1024 * 1024,
                PrivateBytes: (500L + i * 12) * 1024 * 1024,
                ExecutablePath: @"C:\Apps\GrowingWorker.exe",
                Priority: PriorityLevel.Normal,
                IsForeground: false,
                IsCurrentUserSession: true,
                IsProtectedOrCritical: false,
                SampleTimestampUtc: ts);

            enginePressure.RecordTelemetryTick(new SystemTelemetrySnapshot(ts, 12.0, 12, TimeSpan.FromSeconds(8), mem, 0, new[] { proc }));
        }

        var pressureDiag = enginePressure.EvaluateCurrentWindow();
        Assert.Equal(MemoryPressureState.CombinedPhysicalAndCommitPressure, pressureDiag.State);
        Assert.NotEmpty(pressureDiag.TriggeringSignals);

        var sustainedTrend = enginePressure.EvaluateProcessTrend(new ProcessIdentity(heavyAppId, creationFt), "GrowingWorker");
        Assert.Equal(ProcessMemoryTrendClassification.CandidateForInvestigationSustainedGrowth, sustainedTrend.Classification);
    }

    [Fact]
    public async Task GracefulProcessCloser_Closes160MbWindowAndMeasuresBeforeAfter_AndRespectsDeclinedClose()
    {
        // 1. Test clean WM_CLOSE exit + before/after memory & commit measurement on a 160 MiB windowed process
        using var appOk = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "window --seconds 30 --mb 160",
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await appOk.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            var closeReport = await GracefulProcessCloser.RequestGracefulCloseAsync(
                appOk.Id,
                "Ravan.WorkloadHelper",
                HelperExePath,
                waitForExitTimeout: TimeSpan.FromSeconds(5),
                postExitSettleDelay: TimeSpan.FromMilliseconds(600));

            _output.WriteLine($"[Phase3 Graceful Close Exited] {closeReport.PlainLanguageResult}");
            Assert.Equal(GracefulCloseOutcome.Exited, closeReport.Outcome);
            Assert.True(appOk.WaitForExit(1000));
            Assert.NotNull(closeReport.AvailablePhysicalDeltaBytes);
            Assert.NotNull(closeReport.CommitChargeDeltaBytes);
            // Releasing 160 MiB private commit should reduce system commit charge noticeably (allowing concurrent OS noise)
            Assert.True(closeReport.CommitChargeDeltaBytes!.Value < -40L * 1024 * 1024,
                $"Expected commit charge to drop after closing 160 MiB process, delta={closeReport.CommitChargeDeltaBytes}");
        }
        finally
        {
            if (!appOk.HasExited)
            {
                appOk.Kill();
            }
        }

        // 2. Test application declining WM_CLOSE (simulating unsaved work prompt): must report RemainedOpenOrDeclined & stay alive!
        using var appDecline = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "window --seconds 30 --decline-close",
            UseShellExecute = false,
            CreateNoWindow = false,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await appDecline.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            var declineReport = await GracefulProcessCloser.RequestGracefulCloseAsync(
                appDecline.Id,
                "Ravan.WorkloadHelper",
                HelperExePath,
                waitForExitTimeout: TimeSpan.FromSeconds(1.2),
                postExitSettleDelay: TimeSpan.Zero);

            _output.WriteLine($"[Phase3 Graceful Close Declined] {declineReport.PlainLanguageResult}");
            Assert.Equal(GracefulCloseOutcome.RemainedOpenOrDeclined, declineReport.Outcome);
            Assert.False(appDecline.HasExited);
        }
        finally
        {
            if (!appDecline.HasExited)
            {
                appDecline.Kill();
                appDecline.WaitForExit(2000);
            }
        }
    }

    [Fact]
    public void CurrentUserStartupManager_DisablesAndRestoresExactRegistryCommandArgumentsValueKindAndFolderFile()
    {
        var testId = Guid.NewGuid().ToString("N");
        var testRunSubKey = $@"Software\RavanStartupTest_{testId}\Run";
        var testFolder = Path.Combine(Path.GetTempPath(), $"RavanStartupFolder_{testId}");
        var testBackups = Path.Combine(Path.GetTempPath(), $"RavanStartupBackups_{testId}");

        Directory.CreateDirectory(testFolder);
        const string regEntryName = "RavanTestSyncAgent";
        const string exactUnexpandedCommand = "\"%LOCALAPPDATA%\\SyncAgent\\SyncAgent.exe\" --minimized --profile=\"Work & Home\" /interval:30";
        var shortcutPath = Path.Combine(testFolder, "LaunchHelper.cmd");
        const string exactFileContent = "@echo off\r\n\"C:\\Tools\\Helper.exe\" --autostart --quiet\r\n";

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(testRunSubKey, writable: true))
            {
                key.SetValue(regEntryName, exactUnexpandedCommand, RegistryValueKind.ExpandString);
            }
            File.WriteAllText(shortcutPath, exactFileContent);

            var manager = new CurrentUserStartupManager(
                customHkcuRunSubKey: testRunSubKey,
                customStartupFolderPath: testFolder,
                customBackupStorageDir: testBackups,
                includeReadOnlyMachineEntries: false);

            var initial = manager.EnumerateEntries();
            Assert.Equal(2, initial.Count);

            var regEntry = initial.First(e => e.Source == StartupEntrySource.CurrentUserRegistryRun);
            var folderEntry = initial.First(e => e.Source == StartupEntrySource.CurrentUserStartupFolder);
            Assert.Equal(exactUnexpandedCommand, regEntry.RawCommandAndArguments);
            Assert.True(regEntry.IsEnabled);

            // Disable both entries
            Assert.True(manager.DisableEntry(regEntry.EntryId).Succeeded);
            Assert.True(manager.DisableEntry(folderEntry.EntryId).Succeeded);

            using (var checkDisabled = Registry.CurrentUser.OpenSubKey(testRunSubKey, writable: false))
            {
                Assert.Null(checkDisabled?.GetValue(regEntryName));
            }
            Assert.False(File.Exists(shortcutPath));

            var disabledList = manager.EnumerateEntries();
            Assert.All(disabledList, e => Assert.False(e.IsEnabled));

            // Restore both entries and verify byte-for-byte identical command, arguments, RegistryValueKind, and file content!
            Assert.True(manager.RestoreEntry(regEntry.EntryId).Succeeded);
            Assert.True(manager.RestoreEntry(folderEntry.EntryId).Succeeded);

            using (var checkRestored = Registry.CurrentUser.OpenSubKey(testRunSubKey, writable: false)!)
            {
                var restoredRaw = checkRestored.GetValue(regEntryName, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                var restoredKind = checkRestored.GetValueKind(regEntryName);
                Assert.Equal(exactUnexpandedCommand, restoredRaw);
                Assert.Equal(RegistryValueKind.ExpandString, restoredKind);
            }

            Assert.True(File.Exists(shortcutPath));
            Assert.Equal(exactFileContent, File.ReadAllText(shortcutPath));
            _output.WriteLine($"[Phase3 Startup Exit Gate] Verified exact round-trip of REG_EXPAND_SZ command: {exactUnexpandedCommand}");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree($@"Software\RavanStartupTest_{testId}", throwOnMissingSubKey: false);
            if (Directory.Exists(testFolder))
            {
                Directory.Delete(testFolder, recursive: true);
            }
            if (Directory.Exists(testBackups))
            {
                Directory.Delete(testBackups, recursive: true);
            }
        }
    }
}
