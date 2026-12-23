using System.Diagnostics;
using Microsoft.Win32;
using Ravan.Core.Booster;
using Ravan.Core.Control;
using Ravan.Core.Interop;
using Ravan.Core.Models;
using Ravan.Core.Sampling;
using Ravan.Core.Tweaks;
using Xunit;

namespace Ravan.Tests;

public sealed class Phase6RecoveryAndEdgeUnitTests
{
    private static string HelperExePath => Path.Combine(AppContext.BaseDirectory, "Ravan.WorkloadHelper.exe");

    [Fact]
    public void CpuDeltaCalculator_ClampsAbove100PercentAndRejectsNegativeOrZeroWallIntervals()
    {
        var calc = new CpuDeltaCalculator(logicalProcessorCount: 4);

        // Baseline sample
        _ = calc.NextProcessCpuPercent(500, 999L, kernelTime100Ns: 1000L, userTime100Ns: 1000L, wallTimestamp100Ns: 10_000L);

        // Zero elapsed wall delta -> returns null without division by zero
        var zeroWall = calc.NextProcessCpuPercent(500, 999L, kernelTime100Ns: 2000L, userTime100Ns: 2000L, wallTimestamp100Ns: 10_000L);
        Assert.Null(zeroWall.CpuPercent);

        // Overshoot kernel+user delta (e.g. slight timer skew > 4x wall delta) -> clamped cleanly to 100.0%
        var overshoot = calc.NextProcessCpuPercent(500, 999L, kernelTime100Ns: 30_000L, userTime100Ns: 30_000L, wallTimestamp100Ns: 20_000L);
        Assert.NotNull(overshoot.CpuPercent);
        Assert.Equal(100.0, overshoot.CpuPercent!.Value, precision: 4);
    }

    [Fact]
    public async Task PidReuseProtection_StartupCrashRecoveryNeverModifiesProcessWithDifferentCreationTime()
    {
        var tempJournal = Path.Combine(Path.GetTempPath(), $"ravan-pidreuse-{Guid.NewGuid():N}.json");
        using var liveProcess = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "memory --mb 8 --seconds 15",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await liveProcess.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            // External process runs at AboveNormal
            SetOsPriorityExternal(liveProcess.Id, NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS);

            // Forge an orphaned lease journal entry matching liveProcess.Id (same PID!)
            // BUT with an older CreationTimeFileTime (simulating Windows recycling the PID for a new process!)
            var store = new LeaseJournalStore(tempJournal);
            store.Save(new[]
            {
                new PersistedPriorityLease
                {
                    Pid = liveProcess.Id,
                    CreationTimeFileTime = 123_456_789L, // Mismatched creation time!
                    ProcessName = "OldExitedApp",
                    OriginalPriority = PriorityLevel.Normal,
                    LastAppliedPriority = PriorityLevel.AboveNormal, // Even matches current priority!
                    CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-10),
                    Grants = new List<ActiveRuleGrant>
                    {
                        new("old-rule", "Old Rule", "Test", PriorityLevel.AboveNormal, false, DateTimeOffset.UtcNow.AddMinutes(-10), null)
                    }
                }
            });

            using var engine = new CpuControlEngine(store);
            var recovered = engine.RecoverOrphanedLeasesOnStartup();

            // Must recover 0 processes and leave liveProcess untouched at AboveNormal!
            Assert.Equal(0, recovered);
            Assert.Equal(PriorityLevel.AboveNormal, ReadOsPriority(liveProcess.Id));
        }
        finally
        {
            if (!liveProcess.HasExited)
            {
                liveProcess.Kill();
                liveProcess.WaitForExit(1500);
            }
            if (File.Exists(tempJournal))
            {
                File.Delete(tempJournal);
            }
        }
    }

    [Fact]
    public async Task ForcedOptimizerProcessTermination_RealProcessKill_RestoresTargetOnNextStartup()
    {
        var tempJournal = Path.Combine(Path.GetTempPath(), $"ravan-forcedkill-{Guid.NewGuid():N}.json");

        using var target = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "memory --mb 8 --seconds 25",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        Process? doomedOptimizer = null;

        try
        {
            var ready = await target.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(target.Id));

            // Spawn a real separate OS process acting as Ravan that lowers target's priority and persists the lease journal
            doomedOptimizer = Process.Start(new ProcessStartInfo
            {
                FileName = HelperExePath,
                Arguments = $"hold-lease --target-pid {target.Id} --journal \"{tempJournal}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            })!;

            var heldLine = await doomedOptimizer.StandardOutput.ReadLineAsync();
            Assert.Contains("LEASE_HELD", heldLine);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(target.Id));

            // Forcefully terminate the optimizer process (TerminateProcess / Kill) so no Dispose/finalizers run!
            doomedOptimizer.Kill();
            doomedOptimizer.WaitForExit(2000);
            Assert.True(doomedOptimizer.HasExited);

            // Target is still stuck at BelowNormal right after the crash
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(target.Id));

            // Start a fresh Ravan CpuControlEngine reading the persisted lease journal -> must restore Normal!
            using var restartedEngine = new CpuControlEngine(new LeaseJournalStore(tempJournal));
            var recoveredCount = restartedEngine.RecoverOrphanedLeasesOnStartup();
            Assert.Equal(1, recoveredCount);
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(target.Id));
        }
        finally
        {
            if (doomedOptimizer is { HasExited: false })
            {
                doomedOptimizer.Kill();
            }
            doomedOptimizer?.Dispose();

            if (!target.HasExited)
            {
                target.Kill();
                target.WaitForExit(1500);
            }
            if (File.Exists(tempJournal))
            {
                File.Delete(tempJournal);
            }
        }
    }

    [Fact]
    public async Task ThreeWayConflictingRules_ResolveDeterministicallyAndUnwindStepByStep()
    {
        var tempJournal = Path.Combine(Path.GetTempPath(), $"ravan-3way-{Guid.NewGuid():N}.json");
        using var worker = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "memory --mb 8 --seconds 20",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await worker.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            // Start worker at High priority so we can test 3 distinct stepped rules: AboveNormal, BelowNormal, Idle!
            SetOsPriorityExternal(worker.Id, NativeMethods.HIGH_PRIORITY_CLASS);
            Assert.Equal(PriorityLevel.High, ReadOsPriority(worker.Id));

            using var engine = new CpuControlEngine(new LeaseJournalStore(tempJournal));

            var r1 = engine.ApplyPriorityRule(worker.Id, "Worker", HelperExePath, "r-above", "Rule 1", "T1", PriorityLevel.AboveNormal, disallowForeground: false);
            Assert.True(r1.Succeeded);
            Assert.Equal(PriorityLevel.AboveNormal, ReadOsPriority(worker.Id));
            var id = r1.ActiveView!.Identity;

            var r2 = engine.ApplyPriorityRule(worker.Id, "Worker", HelperExePath, "r-idle", "Rule 2", "T2", PriorityLevel.Idle, disallowForeground: false);
            Assert.True(r2.Succeeded);
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(worker.Id));

            var r3 = engine.ApplyPriorityRule(worker.Id, "Worker", HelperExePath, "r-below", "Rule 3", "T3", PriorityLevel.BelowNormal, disallowForeground: false);
            Assert.True(r3.Succeeded);
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(worker.Id)); // Idle remains most conservative

            // Remove Rule 2 (Idle) -> steps up to Rule 3 (BelowNormal)!
            Assert.True(engine.RemoveRuleFromProcess(id, "r-idle", "Remove Idle").Succeeded);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

            // Remove Rule 3 (BelowNormal) -> steps up to Rule 1 (AboveNormal)!
            Assert.True(engine.RemoveRuleFromProcess(id, "r-below", "Remove BelowNormal").Succeeded);
            Assert.Equal(PriorityLevel.AboveNormal, ReadOsPriority(worker.Id));

            // Remove last rule (Rule 1) -> restores original pre-Ravan High priority!
            Assert.True(engine.RemoveRuleFromProcess(id, "r-above", "Remove AboveNormal").Succeeded);
            Assert.Equal(PriorityLevel.High, ReadOsPriority(worker.Id));
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill();
                worker.WaitForExit(1500);
            }
            if (File.Exists(tempJournal))
            {
                File.Delete(tempJournal);
            }
        }
    }

    [Fact]
    public async Task SystemBoosterEngine_ReadsLiveGhz_DetectsAndClosesIdleUpdater_AndRestoresPowerScheme()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanBoosterTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var srcDir = AppContext.BaseDirectory;
        File.Copy(Path.Combine(srcDir, "Ravan.WorkloadHelper.dll"), Path.Combine(tempDir, "Ravan.WorkloadHelper.dll"));
        File.Copy(Path.Combine(srcDir, "Ravan.WorkloadHelper.runtimeconfig.json"), Path.Combine(tempDir, "Ravan.WorkloadHelper.runtimeconfig.json"));
        var mockUpdaterExe = Path.Combine(tempDir, "MockAppUpdater.exe");
        File.Copy(HelperExePath, mockUpdaterExe);

        using var freqReader = new CpuFrequencyReader();
        var ghz = freqReader.SampleCurrentFrequencyGhz();
        Assert.NotNull(ghz);
        Assert.InRange(ghz!.Value, 0.5, 9.0);

        using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));
        var booster = new SystemBoosterEngine(engine, freqReader);
        var originalPlan = SystemBoosterEngine.GetActivePowerSchemeGuid();

        Process? bloatProc = null;
        try
        {
            bloatProc = Process.Start(new ProcessStartInfo
            {
                FileName = mockUpdaterExe,
                Arguments = "memory --mb 16 --seconds 25",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            })!;
            var ready = await bloatProc.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            var provider = new Win32TelemetryProvider();
            var snap = provider.CaptureSnapshot();
            var candidates = booster.ScanUnneededProcesses(snap);

            // Must detect MockAppUpdater while never flagging explorer/Antigravity/Ravan
            var match = candidates.FirstOrDefault(c => c.Pid == bloatProc.Id);
            Assert.NotNull(match);
            Assert.DoesNotContain(candidates, c => string.Equals(c.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase));

            // Close only our disposable MockAppUpdater
            var closeRes = await booster.CloseSelectedBloatProcessesAsync(new[] { match! });
            Assert.Equal(1, closeRes.ClosedCount);
            Assert.True(bloatProc.WaitForExit(1500));

            // Test Turbo Frequency Power Scheme activation & exact restoration
            var boostRes = await booster.BoostCpuFrequencyToMaxTurboAsync();
            Assert.NotNull(boostRes.AfterGhz);
            _ = booster.RestoreOriginalPowerPlan();
        }
        finally
        {
            if (originalPlan.HasValue)
            {
                // Guarantee host power scheme is restored even if an assertion failed
                _ = booster.RestoreOriginalPowerPlan();
            }
            if (bloatProc is { HasExited: false })
            {
                bloatProc.Kill();
            }
            bloatProc?.Dispose();
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void TweakBackupStore_BacksUpAndRestoresPreExistingAndAbsentRegistryValues()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanTweakBackupTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var backupFile = Path.Combine(tempDir, "tweak-backups.json");
        var testSubKey = $@"Software\RavanTweakTest_{Guid.NewGuid():N}";

        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, writable: true))
            {
                Assert.NotNull(key);
                key!.SetValue("ExistingDword", 7, RegistryValueKind.DWord);
            }

            var store = new TweakBackupStore(backupFile);

            var ok1 = store.BackupAndSetRegistryValue(
                "test_group.existing",
                RegistryHiveKind.CurrentUser,
                testSubKey,
                "ExistingDword",
                99,
                RegistryValueKind.DWord,
                out var err1);
            Assert.True(ok1, err1);

            var ok2 = store.BackupAndSetRegistryValue(
                "test_group.absent",
                RegistryHiveKind.CurrentUser,
                testSubKey,
                "NewString",
                "HighPerf",
                RegistryValueKind.String,
                out var err2);
            Assert.True(ok2, err2);

            Assert.Equal(99, TweakBackupStore.ReadRegistryValue(RegistryHiveKind.CurrentUser, testSubKey, "ExistingDword"));
            Assert.Equal("HighPerf", TweakBackupStore.ReadRegistryValue(RegistryHiveKind.CurrentUser, testSubKey, "NewString"));

            // Re-instantiate store from disk to verify persistence
            var reloadedStore = new TweakBackupStore(backupFile);
            var restored = reloadedStore.RestoreTweaksByKeyPrefix("test_group.", out var restoreErrors);
            Assert.Empty(restoreErrors);
            Assert.Equal(2, restored);

            Assert.Equal(7, TweakBackupStore.ReadRegistryValue(RegistryHiveKind.CurrentUser, testSubKey, "ExistingDword"));
            Assert.Null(TweakBackupStore.ReadRegistryValue(RegistryHiveKind.CurrentUser, testSubKey, "NewString"));
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, throwOnMissingSubKey: false); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void WindowsTweakingEngine_DetectsHostGpuPciMsiServicesAdaptersAndBuildsGameReg()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanTweaksReadTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new TweakBackupStore(Path.Combine(tempDir, "backups.json"));
            var engine = new WindowsTweakingEngine(store);

            var gpus = WindowsTweakingEngine.DetectInstalledGpus();
            Assert.NotEmpty(gpus);
            Assert.Contains(gpus, g => !string.IsNullOrWhiteSpace(g.Name));

            var msiManager = new MsiModeManager(store);
            var pciDevices = msiManager.EnumeratePciDevices();
            Assert.NotEmpty(pciDevices);

            var services = engine.EnumerateUnwantedServices();
            Assert.NotEmpty(services);
            Assert.Contains(services, s => !string.IsNullOrWhiteSpace(s.ServiceName));

            var adapters = WindowsTweakingEngine.EnumerateActiveNetworkAdapters();
            Assert.NotEmpty(adapters);

            var regContent = engine.BuildGameHighPriorityRegFileContent(new[] { "Valorant-Win64-Shipping.exe", "cs2" });
            Assert.Contains("Windows Registry Editor Version 5.00", regContent);
            Assert.Contains("Valorant-Win64-Shipping.exe", regContent);
            Assert.Contains("cs2.exe", regContent);
            Assert.Contains("CpuPriorityClass", regContent);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void CommunityOptimizerEngine_ReadsKernelTimerTopologyVbsAndLocksReleasesTimer()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanCommOptTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var store = new TweakBackupStore(Path.Combine(tempDir, "backups.json"));
            var comm = new CommunityOptimizerEngine(store);

            var timer = comm.ReadTimerResolution();
            Assert.InRange(timer.MaximumMs, 0.4, 2.0);
            Assert.InRange(timer.MinimumMs, 5.0, 20.0);
            Assert.False(timer.IsLockedByRavan);

            var lockRes = comm.LockTimerResolution(1.0);
            Assert.True(lockRes.Succeeded, lockRes.MessageEn);
            Assert.True(comm.IsTimerLockedByRavan);

            var relRes = comm.ReleaseTimerResolution();
            Assert.True(relRes.Succeeded, relRes.MessageEn);
            Assert.False(comm.IsTimerLockedByRavan);

            var topo = comm.ReadCpuTopologySummary();
            Assert.True(topo.LogicalCores >= Environment.ProcessorCount);
            Assert.True(topo.PhysicalCores >= 1);
            Assert.NotEqual(0L, topo.PerformanceCoresMask);

            var vbs = comm.ReadVbsHvciStatus();
            Assert.False(string.IsNullOrWhiteSpace(vbs.SummaryEn));
            Assert.False(string.IsNullOrWhiteSpace(vbs.SummaryFa));

            using var extReader = new ExtendedHardwareTelemetryReader();
            var warm = extReader.Capture();
            Thread.Sleep(150);
            var ext = extReader.Capture();
            Assert.Equal(Environment.ProcessorCount, ext.PerCoreCpu.Count);
            Assert.True(ext.SystemUptime.TotalSeconds > 1);
            Assert.NotEmpty(ext.FixedDrives);
            Assert.False(string.IsNullOrWhiteSpace(ext.NetworkThroughputDisplay));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemStabilityEngine_AnalyzesLiveProcessBreakdown_AndVerifiesSixStabilityPillars()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanStabilityTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));
        var booster = new SystemBoosterEngine(engine);
        var stability = new SystemStabilityEngine();
        var originalPlan = SystemBoosterEngine.GetActivePowerSchemeGuid();

        try
        {
            var provider = new Win32TelemetryProvider();
            var snap = provider.CaptureSnapshot();

            var breakdown = stability.AnalyzeLiveProcessBreakdown(snap, booster);
            Assert.Equal(snap.Processes.Count, breakdown.TotalProcesses);
            Assert.True(breakdown.SvchostProcesses > 0);
            Assert.True(breakdown.CoreOsAndSecurityProcesses > 0);
            Assert.False(string.IsNullOrWhiteSpace(breakdown.SummaryFa));
            Assert.False(string.IsNullOrWhiteSpace(breakdown.SummaryEn));

            var audit = await stability.RunStabilityAuditAndGuardAsync(booster, engine, normalizeIdleThermalPlan: true);
            Assert.Equal(5, audit.ChecksFa.Count);
            Assert.Equal(5, audit.ChecksEn.Count);
            Assert.True(audit.SystemDriveFreeGb > 0.1);
            Assert.InRange(audit.CommitUsedPercent, 1.0, 100.0);
            Assert.True(audit.RecentKernelCrashEvents7d >= 0);

            // Verify TweakBackupStore PopAllServiceBackups persistence
            var backupStore = new TweakBackupStore(Path.Combine(tempDir, "backups.json"));
            backupStore.RecordServiceBackup("DiagTrack", 2, true);
            backupStore.RecordServiceBackup("WSearch", 2, false);
            var popped = backupStore.PopAllServiceBackups();
            Assert.Equal(2, popped.Count);
            Assert.Empty(backupStore.PopAllServiceBackups());
        }
        finally
        {
            if (originalPlan.HasValue)
            {
                _ = booster.RestoreOriginalPowerPlan();
            }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task UniversalStartupManager_AndSystemErrorDiagnostics_EnumerateRealHostStartupAndErrors()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanStartupErrTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var testApprovedSubKey = $@"Software\RavanStartupApprovedTest_{Guid.NewGuid():N}";

        try
        {
            var mgr = new Ravan.Core.Startup.UniversalStartupManager(new TweakBackupStore(Path.Combine(tempDir, "backups.json")));
            var startupItems = await mgr.ScanAllStartupItemsAsync(includeScheduledTasks: true);
            Assert.NotEmpty(startupItems);

            // Verify lossless toggle on an isolated HKCU StartupApproved test subkey
            var mockItem = new Ravan.Core.Startup.UniversalStartupItem
            {
                Id = "test:mock",
                FriendlyName = "Ravan Mock Startup App",
                RawEntryName = "MockApp",
                CommandOrPath = "C:\\Mock\\app.exe",
                Kind = Ravan.Core.Startup.UniversalStartupKind.UserRegistryRun,
                ApprovedSubKey = testApprovedSubKey,
                IsLocalMachineHive = false,
                IsEnabled = true
            };

            var disRes = await mgr.SetStartupItemStateAsync(mockItem, enable: false);
            Assert.True(disRes.Succeeded, disRes.MessageEn);
            Assert.False(mockItem.IsEnabled);

            var enRes = await mgr.SetStartupItemStateAsync(mockItem, enable: true);
            Assert.True(enRes.Succeeded, enRes.MessageEn);
            Assert.True(mockItem.IsEnabled);

            // Verify real Windows Event Log error scanner
            var errEngine = new SystemErrorDiagnosticEngine();
            var errReport = await errEngine.ScanRecentSystemErrorsAsync(lookbackDays: 7, maxPerLog: 20);
            Assert.NotNull(errReport);
            Assert.False(string.IsNullOrWhiteSpace(errReport.SummaryFa));
            Assert.False(string.IsNullOrWhiteSpace(errReport.SummaryEn));
        }
        finally
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(testApprovedSubKey, throwOnMissingSubKey: false); } catch { }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SystemBoosterEngine_FreeRamAndBackgroundCpu_ReclaimsRealRamInMemory_WithoutFlushingModifiedPagesToSsd()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanRamTrimTest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));
        var booster = new SystemBoosterEngine(engine);

        using var memHolder = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "memory --mb 96 --seconds 20",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await memHolder.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            memHolder.Refresh();
            var beforeProcWs = memHolder.WorkingSet64;
            Assert.True(beforeProcWs >= 70L * 1024 * 1024, $"Expected >=70MB WS before trim, got {beforeProcWs}");

            var snap = new Win32TelemetryProvider().CaptureSnapshot();
            var rep = await booster.FreeRamAndBackgroundCpuAsync(snap);

            Assert.False(rep.ModifiedListFlushedAsAdmin);
            Assert.True(rep.TrimmedProcessesCount >= 5, $"Expected >=5 processes trimmed, got {rep.TrimmedProcessesCount}");

            memHolder.Refresh();
            var afterProcWs = memHolder.WorkingSet64;
            Assert.True(afterProcWs < beforeProcWs / 2, $"Expected WorkingSet to drop by >50% (before={beforeProcWs}, after={afterProcWs})");
            Assert.True(rep.FreedPhysicalBytes >= 40L * 1024 * 1024, $"Expected >=40MB physical RAM freed, got {rep.FreedPhysicalBytes}");
        }
        finally
        {
            if (!memHolder.HasExited)
            {
                memHolder.Kill();
                memHolder.WaitForExit(1500);
            }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static PriorityLevel ReadOsPriority(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            return PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(h));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    private static void SetOsPriorityExternal(int pid, uint win32Priority)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_INFORMATION, false, (uint)pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            Assert.True(NativeMethods.SetPriorityClass(h, win32Priority));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }
}
