using System.Diagnostics;
using Ravan.Core.Control;
using Ravan.Core.Interop;
using Ravan.Core.Models;
using Ravan.Core.Profiles;
using Ravan.Core.Sampling;
using Xunit;
using Xunit.Abstractions;

namespace Ravan.Tests;

public sealed class Phase4ProfilesAndGamingTests
{
    private readonly ITestOutputHelper _output;

    public Phase4ProfilesAndGamingTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private sealed class ControllablePowerProvider : IPowerStatusProvider
    {
        public bool HasBattery { get; set; } = true;
        public bool OnBattery { get; set; }
        public bool EcoQosSupported { get; set; } = true;

        public PowerEnvironmentState GetCurrentPowerState() =>
            new(
                HasSystemBattery: HasBattery,
                IsOnBatteryPower: OnBattery,
                BatteryLifePercent: OnBattery ? 68 : 100,
                SupportsEcoQosEfficiencyMode: EcoQosSupported,
                StatusSummary: OnBattery ? "Simulated Battery Power (68%)" : "Simulated AC Power");
    }

    private static string PrepareTempExecutableFolder(out string gameExe, out string bgExe, out string companionExe)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanPhase4_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var srcDir = AppContext.BaseDirectory;
        File.Copy(Path.Combine(srcDir, "Ravan.WorkloadHelper.dll"), Path.Combine(tempDir, "Ravan.WorkloadHelper.dll"));
        File.Copy(Path.Combine(srcDir, "Ravan.WorkloadHelper.runtimeconfig.json"), Path.Combine(tempDir, "Ravan.WorkloadHelper.runtimeconfig.json"));

        var hostSrc = Path.Combine(srcDir, "Ravan.WorkloadHelper.exe");
        gameExe = Path.Combine(tempDir, "MockGameTitle.exe");
        bgExe = Path.Combine(tempDir, "MockBgIndexer.exe");
        companionExe = Path.Combine(tempDir, "MockStreamCompanion.exe");

        File.Copy(hostSrc, gameExe);
        File.Copy(hostSrc, bgExe);
        File.Copy(hostSrc, companionExe);
        return tempDir;
    }

    private static async Task<Process> StartQuietProcessAsync(string exePath, int seconds = 30)
    {
        var proc = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = $"memory --mb 8 --seconds {seconds}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;
        var line = await proc.StandardOutput.ReadLineAsync();
        Assert.Contains("READY", line);
        return proc;
    }

    [Fact]
    public async Task GamingProfile_LaunchTwoSimultaneousGames_ProtectsGameAndCompanion_RestoresOnlyWhenLastGameExits()
    {
        var tempDir = PrepareTempExecutableFolder(out var gameExe, out var bgExe, out var companionExe);
        var journalPath = Path.Combine(tempDir, "leases.json");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        Process? bgProc = null;
        Process? companionProc = null;
        Process? game1 = null;
        Process? game2 = null;

        try
        {
            using var cpuEngine = new CpuControlEngine(new LeaseJournalStore(journalPath));
            var coordinator = new ProfileRuleCoordinator(cpuEngine, new RavanSettingsStore(settingsPath));

            coordinator.AddGameExecutable(ExecutableIdentity.FromProcess("MockGameTitle", gameExe));
            coordinator.AddGamingBackgroundTarget(ExecutableIdentity.FromProcess("MockBgIndexer", bgExe));
            coordinator.AddGamingProtectedCompanion(ExecutableIdentity.FromProcess("MockStreamCompanion", companionExe));
            coordinator.SwitchProfile(RavanProfileKind.Gaming);

            bgProc = await StartQuietProcessAsync(bgExe);
            companionProc = await StartQuietProcessAsync(companionExe);

            var telemetry = new Win32TelemetryProvider();

            // 1. Before any game launches: Gaming session inactive, bgProc stays Normal
            coordinator.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.False(coordinator.GetGamingSessionStatus().IsSessionActive);
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(bgProc.Id));

            // 2. Game #1 launches -> Gaming session starts, bgProc lowered to BelowNormal, game1 & companion protected at Normal!
            game1 = await StartQuietProcessAsync(gameExe);
            coordinator.EvaluateTick(telemetry.CaptureSnapshot());

            var gs1 = coordinator.GetGamingSessionStatus();
            Assert.True(gs1.IsSessionActive);
            Assert.Single(gs1.RunningGameDescriptions);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(bgProc.Id));
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(game1.Id));
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(companionProc.Id));

            // 3. Game #2 (second matching game!) launches simultaneously -> 2 running games tracked
            game2 = await StartQuietProcessAsync(gameExe);
            coordinator.EvaluateTick(telemetry.CaptureSnapshot());
            var gs2 = coordinator.GetGamingSessionStatus();
            Assert.True(gs2.IsSessionActive);
            Assert.Equal(2, gs2.RunningGameDescriptions.Count);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(bgProc.Id));

            // 4. Game #1 exits while Game #2 is STILL running -> session MUST remain active and bgProc stays BelowNormal!
            game1.Kill();
            game1.WaitForExit(2000);
            coordinator.EvaluateTick(telemetry.CaptureSnapshot());

            var gsAfterFirstExit = coordinator.GetGamingSessionStatus();
            Assert.True(gsAfterFirstExit.IsSessionActive);
            Assert.Single(gsAfterFirstExit.RunningGameDescriptions);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(bgProc.Id));

            // 5. Game #2 (the LAST matching game) exits -> session ends and bgProc restores to Normal!
            game2.Kill();
            game2.WaitForExit(2000);
            coordinator.EvaluateTick(telemetry.CaptureSnapshot());

            Assert.False(coordinator.GetGamingSessionStatus().IsSessionActive);
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(bgProc.Id));
            _output.WriteLine("[Phase4 Gaming Exit Gate] Verified single game, 2 simultaneous games, protected companion, and restore on last game exit.");
        }
        finally
        {
            foreach (var p in new[] { game1, game2, bgProc, companionProc })
            {
                if (p is { HasExited: false })
                {
                    p.Kill();
                    p.WaitForExit(1500);
                }
                p?.Dispose();
            }

            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task BatteryProfile_PowerSourceTransitions_ManualOverride_AndInterruptedSessionRestart()
    {
        var tempDir = PrepareTempExecutableFolder(out _, out var bgExe, out var bgExe2);
        var journalPath = Path.Combine(tempDir, "leases.json");
        var settingsPath = Path.Combine(tempDir, "settings.json");

        // Verify real Win32PowerStatusProvider executes cleanly on host hardware
        var realPower = new Win32PowerStatusProvider().GetCurrentPowerState();
        _output.WriteLine($"[Phase4 Real Host Power] HasBattery={realPower.HasSystemBattery} OnBattery={realPower.IsOnBatteryPower} EcoQoS={realPower.SupportsEcoQosEfficiencyMode} '{realPower.StatusSummary}'");

        var powerMock = new ControllablePowerProvider { OnBattery = false, EcoQosSupported = true };
        Process? workerA = null;
        Process? workerB = null;

        try
        {
            workerA = await StartQuietProcessAsync(bgExe);
            workerB = await StartQuietProcessAsync(bgExe2);
            var telemetry = new Win32TelemetryProvider();

            var engine1 = new CpuControlEngine(new LeaseJournalStore(journalPath));
            var coord1 = new ProfileRuleCoordinator(engine1, new RavanSettingsStore(settingsPath), powerMock);

            coord1.AddBatteryTarget(ExecutableIdentity.FromProcess("MockBgIndexer", bgExe));
            coord1.AddBatteryTarget(ExecutableIdentity.FromProcess("MockStreamCompanion", bgExe2));
            coord1.SwitchProfile(RavanProfileKind.Battery);

            // 1. On AC power -> Battery efficiency rules remain inactive
            coord1.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(workerB.Id));

            // 2. Switch to Battery power during session -> both targets switch to Idle + EcoQoS!
            powerMock.OnBattery = true;
            coord1.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(workerB.Id));

            // 3. Switch back to AC power -> both restore to Normal; then switch to Battery again
            powerMock.OnBattery = false;
            coord1.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(workerB.Id));

            // Also add an Everyday/Battery accepted SavedProcessRule (BelowNormal) for workerB only
            coord1.AddOrUpdateSavedRule(new SavedProcessRule
            {
                RuleId = "saved-workerB-below",
                Name = "WorkerB BelowNormal",
                TargetExecutable = ExecutableIdentity.FromProcess("MockStreamCompanion", bgExe2),
                TargetPriority = PriorityLevel.BelowNormal,
                ApplyInEveryday = true,
                ApplyInBattery = true,
                AcceptedByUser = true,
                IsEnabled = true
            });

            powerMock.OnBattery = true;
            coord1.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(workerB.Id)); // Overlapping Battery(Idle) + SavedRule(BelowNormal) -> Idle

            // 4. User manually overrides workerA externally to High priority!
            SetOsPriorityExternal(workerA.Id, NativeMethods.HIGH_PRIORITY_CLASS);
            Assert.Equal(PriorityLevel.High, ReadOsPriority(workerA.Id));

            // 5. Simulate interrupted session (do NOT dispose engine1! Restart fresh engine2 & coord2 on AC power!)
            powerMock.OnBattery = false;
            using var engine2 = new CpuControlEngine(new LeaseJournalStore(journalPath));
            var recovered = engine2.RecoverOrphanedLeasesOnStartup();
            // workerB was still owned by Ravan (restored to Normal), while workerA was manually overridden to High (preserved!)
            Assert.Equal(1, recovered);
            Assert.Equal(PriorityLevel.High, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(workerB.Id));

            var coord2 = new ProfileRuleCoordinator(engine2, new RavanSettingsStore(settingsPath), powerMock);
            // Re-evaluate tick on AC power: Battery rule is off, SavedRule(BelowNormal) applies to workerB, and workerA keeps user's High override!
            coord2.EvaluateTick(telemetry.CaptureSnapshot());
            Assert.Equal(PriorityLevel.High, ReadOsPriority(workerA.Id));
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(workerB.Id));

            _output.WriteLine("[Phase4 Battery & Recovery Exit Gate] Final effective state matched user manual override (workerA=High) and remaining active rule (workerB=BelowNormal).");
        }
        finally
        {
            foreach (var p in new[] { workerA, workerB })
            {
                if (p is { HasExited: false })
                {
                    p.Kill();
                    p.WaitForExit(1500);
                }
                p?.Dispose();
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
