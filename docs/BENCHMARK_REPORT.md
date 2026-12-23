# Ravan (روان) — Empirical Benchmark & Verification Report

## 1. Test Environment & Conditions

| Parameter | Observed Value |
| :--- | :--- |
| **Operating System** | Microsoft Windows 11 x64 (`10.0.26300.0`) |
| **Processor** | Intel(R) Core(TM) i5-10400F @ 2.90 GHz base (~4.0–4.3 GHz Turbo), 6 Cores / 12 Logical Processors |
| **Physical Memory & Commit Limit** | `15.90 GB` Total Physical RAM / `31.90 GB` System Commit Limit |
| **Runtime & Build Configuration** | .NET 10 LTS (`10.0.16` runtime / SDK `10.0.405`), `Release` `win-x64` self-contained (`publish\win-x64\Ravan.exe`) |
| **Privilege Level** | Standard User (`IsAdmin = False`, manifest `asInvoker`, `PROCESS_QUERY_LIMITED_INFORMATION`) |
| **Power Hardware** | Desktop AC power (`GetSystemPowerStatus`: no physical battery; Windows 11 `EcoQoS` `ProcessPowerThrottling` supported) |
| **Measurement Timestamp (UTC)** | `2026-12-10T13:26:35Z` |

---

## 2. Phase 1 Telemetry Discrepancy Finding: Ravan vs. Windows 11 Task Manager

Under a controlled 3-thread floating-point compute workload (`Ravan.WorkloadHelper.exe cpu --threads 3`, theoretical time-based share `3 / 12 = 25.00%` across 12 logical processors) sampled over an identical 4-second window alongside Windows PDH counters:

- **Ravan Process CPU (`GetProcessTimes` delta / 12 logical cores):** `24.81%` avg (`24.99%` peak)
- **Ravan Total System CPU (`GetSystemTimes` delta):** `31.91%`
- **Windows PDH `\Processor(_Total)\% Processor Time`:** `31.93%` (**0.02 percentage-point difference**)
- **Windows PDH `\Processor Information(_Total)\% Processor Utility` (Windows 11 Task Manager metric):** `43.35%` (**+11.42 percentage points higher**)

**Explanation of Discrepancy:** Windows 11 Task Manager displays `% Processor Utility`, which normalizes active clock cycles against the CPU's nominal `2.90 GHz` base frequency. When Intel Turbo Boost clocks active cores to `~3.95–4.10 GHz`, Task Manager reports `~1.36x` the wall-clock thread residency (clamped to `100%`). Ravan intentionally reports time-based logical-core utilization (`% Processor Time`), keeping **hardware clock speed** and **logical CPU residency** distinct.

---

## 3. Benchmark 1 — Idle Overhead of Ravan (`Release` `win-x64`)

- **Protocol:** `N = 3` independent launches per mode; `2.5s` CLR/WPF startup warmup followed by `4.0s` (`4 x 1.0s` samples) steady-state Win32 measurement of `publish\win-x64\Ravan.exe`.
- **Optimization Note:** Replacing `.NET Process.GetProcesses()` + 1 Hz `CollectionView.Refresh()` with a single Win32 `CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS)` pass and 3-second view sort coalescing reduced open-dashboard idle CPU from `7.31%` to `2.11%` (`-71%`) and Working Set from `180.2 MB` to `159.0 MB`.

| Mode | Run 1 | Run 2 | Run 3 | Mean | SD | Min–Max | Outcome |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: | :--- |
| **Dashboard Open (1.0s cadence) — CPU %** | `2.265%` | `2.189%` | `1.873%` | **`2.11%`** | `0.21%` | `1.87%–2.27%` | **Improvement** (after Toolhelp32 optimization) |
| **Dashboard Open — Working Set** | `160.4 MB` | `158.5 MB` | `157.9 MB` | **`158.96 MB`** | `1.33 MB` | `157.9–160.5 MB` | Baseline WPF self-contained footprint |
| **Dashboard Open — Private Bytes** | `104.3 MB` | `102.4 MB` | `103.4 MB` | **`103.39 MB`** | `0.95 MB` | `102.4–104.3 MB` | Bounded ring-buffer memory |
| **Hidden to Tray (`--start-hidden`, 3.5s) — CPU %** | `0.289%` | `0.322%` | `0.260%` | **`0.29%`** | `0.03%` | `0.26%–0.32%` | **Improvement** (`-86%` CPU vs open UI) |
| **Hidden to Tray — Working Set** | `137.3 MB` | `136.9 MB` | `137.5 MB` | **`137.23 MB`** | `0.30 MB` | `136.9–137.5 MB` | **Improvement** (`-21.7 MB` vs open UI) |
| **Hidden to Tray — Private Bytes** | `84.8 MB` | `78.5 MB` | `83.6 MB` | **`82.32 MB`** | `3.32 MB` | `78.5–84.8 MB` | **Improvement** (`-21.1 MB` vs open UI) |

---

## 4. Benchmark 2 — CPU Contention: Baseline vs. Lower Priority vs. Explicit 25% Job Cap

- **Protocol:** `N = 3` runs per condition (`9` runs total). Background workload executes a deterministic 12-thread compute job (`65,000,000` floating-point `Math.Sqrt` operations per thread across all 12 logical cores). Simultaneously, a `Normal`-priority foreground interactive probe executes `15 ms` sleep/compute bursts (`180,000` sqrt ops per wakeup) and records wakeup + execution latency above the nominal `15 ms` period.

### Individual Runs

| Condition | Run | Target CPU Share (Wall-Time) | Background Completion Time | Foreground Median Latency | Foreground P95 Latency | Foreground P99 Latency |
| :--- | :---: | :---: | :---: | :---: | :---: | :---: |
| **Baseline (`Normal`)** | 1 | `100.0%` | `872 ms` | `18.26 ms` | `24.99 ms` | `25.01 ms` |
| **Baseline (`Normal`)** | 2 | `100.0%` | `871 ms` | `13.83 ms` | `20.42 ms` | `20.79 ms` |
| **Baseline (`Normal`)** | 3 | `100.0%` | `871 ms` | `16.67 ms` | `23.85 ms` | `25.49 ms` |
| **Lower Priority (`BelowNormal`)** | 1 | `94.6%` | `757 ms` | `11.68 ms` | `12.79 ms` | `16.83 ms` |
| **Lower Priority (`BelowNormal`)** | 2 | `90.2%` | `646 ms` | `11.64 ms` | `12.80 ms` | `13.40 ms` |
| **Lower Priority (`BelowNormal`)** | 3 | `85.8%` | `650 ms` | `11.74 ms` | `12.91 ms` | `13.03 ms` |
| **Explicit 25% Job Cap (`2500/10000`)** | 1 | `36.7%` | `2,022 ms` | `11.68 ms` | `25.00 ms` | `29.91 ms` |
| **Explicit 25% Job Cap (`2500/10000`)** | 2 | `45.9%` | `1,875 ms` | `11.63 ms` | `19.33 ms` | `39.46 ms` |
| **Explicit 25% Job Cap (`2500/10000`)** | 3 | `72.2%` | `1,676 ms` | `11.73 ms` | `24.97 ms` | `26.03 ms` |

### Summary Statistics & Engineering Outcome Labels

| Metric | Baseline (`Normal`) Mean ± SD | Temporary `BelowNormal` Mean ± SD | `BelowNormal` Outcome | Explicit 25% Job Cap Mean ± SD | 25% Job Cap Outcome |
| :--- | :---: | :---: | :--- | :---: | :--- |
| **Target CPU Share (Wall-Time)** | `100.00% ± 0.00%` | `90.23% ± 4.38%` | Uses spare cores freely | `51.58% ± 18.44%` (`25%` cycle quota) | **Improvement** (CPU/thermal headroom) |
| **Background Task Completion** | `871.39 ± 0.27 ms` | `684.09 ± 62.91 ms` | **Improvement** (less quantum thrash) | `1,857.40 ± 173.70 ms` (`+113.2%`) | **Regression** (expected cap tradeoff) |
| **Foreground Median Latency** | `16.26 ± 2.24 ms` | `11.69 ± 0.05 ms` (`-28.1%`) | **Improvement** | `11.68 ± 0.05 ms` (`-28.2%`) | **Improvement** |
| **Foreground P95 Latency** | `23.09 ± 2.38 ms` | `12.83 ± 0.07 ms` (`-44.4%`) | **Improvement** | `23.10 ± 3.26 ms` (`0.0%`) | **Inconclusive** |
| **Foreground P99 Latency** | `23.77 ± 2.59 ms` | `14.42 ± 2.10 ms` (`-39.3%`) | **Improvement** | `31.80 ± 6.91 ms` (`+33.8%`) | **Regression** (P-state downclocking) |

**Key Kernel Finding:**
1. **Temporary `BelowNormal` Priority** delivered the best interactive responsiveness (**-44.4% P95 latency** and **-39.3% P99 latency** with near-zero jitter `SD = 0.07 ms`) without penalizing background completion time.
2. **Windows Job Object `CpuRate` (`25%` = `2,500 / 10,000` cycles)** budgets **reference processor cycles**, not fixed clock-independent time. Because hard-capping a 12-thread workload causes Windows power management to drop CPU cores into lower P-states (lower GHz), executing `25%` of reference cycles occupies `~37%–72%` of wall-clock `GetProcessTimes` residency while more than doubling background completion time (`871 ms -> 1,857 ms`) and introducing occasional P-state wakeup tail latency (`P99 = 31.80 ms`).

---

## 5. Benchmark 3 — Memory Before & After Targeted Graceful Close (`WM_CLOSE`)

- **Protocol:** `N = 3` runs. Each run launches a windowed process (`Ravan.WorkloadHelper.exe window --mb 200`) that commits and faults `200 MiB` (`209,715,200` bytes) of private pages into physical RAM, sends a documented `PostMessageW(..., WM_CLOSE)`, waits for clean exit + `0.70s` settle interval (~`0.87s` total sampling window), and records system **Available Physical Memory** and **System Commit Charge** separately.

| Run | Outcome | Sampling Window | Available Physical RAM (Before → After) | Available RAM Delta | System Commit Charge (Before → After) | System Commit Delta |
| :---: | :---: | :---: | :---: | :---: | :---: | :---: |
| 1 | `Exited` | `0.88s` | `6,109.3 MB -> 6,317.0 MB` | **`+207.8 MB`** | `15,796.9 MB -> 15,584.9 MB` | **`-212.0 MB`** |
| 2 | `Exited` | `0.88s` | `6,108.7 MB -> 6,308.2 MB` | **`+199.5 MB`** | `15,797.8 MB -> 15,578.8 MB` | **`-219.1 MB`** |
| 3 | `Exited` | `0.86s` | `6,102.7 MB -> 6,306.3 MB` | **`+203.6 MB`** | `15,795.1 MB -> 15,579.8 MB` | **`-215.3 MB`** |
| **Summary** | `3/3 Exited` | **`0.87s` mean** | — | **`+203.64 ± 4.11 MB`** (**Improvement**) | — | **`-215.45 ± 3.51 MB`** (**Improvement**) |

- Close-decline verification (`--decline-close` test): Confirmed `Outcome = RemainedOpenOrDeclined` after timeout without force-terminating the application.

---

## 6. Benchmark 4 — Gaming Frame-Time Telemetry

- **Status:** **Unverified** in this environment.
- **Reason:** Reliable DXGI/D3D frame-present ETW capture (`PresentMon`) is not installed on this machine, starting a kernel/DXGI PresentMon ETW trace requires Administrator or `Performance Log Users` privileges (this test environment runs strictly non-elevated `IsAdmin = False`), and no repeatable 3D game benchmark scene is installed/active.
- **Exact Verification Procedure for Hardware with PresentMon & a 3D Game:**
  1. Add your game executable (e.g., `Cyberpunk2077.exe`) to Ravan's **Gaming → Game Executables** list and your background contender (e.g., `7z.exe` or `Ravan.WorkloadHelper.exe cpu --threads 8 --seconds 120`) to **Gaming Background Apps**.
  2. Run `PresentMon` (from an account in `Performance Log Users` or elevated terminal) for 60 seconds across the exact same repeatable in-game benchmark scene under two conditions (**Everyday Advisory / Unthrottled** vs. **Ravan Gaming Profile Active**):
     ```powershell
     PresentMon.exe -process_name YourGame.exe -timed 60 -terminate_after_timed -output_file baseline_frames.csv
     PresentMon.exe -process_name YourGame.exe -timed 60 -terminate_after_timed -output_file ravan_gaming_frames.csv
     ```
  3. From the `msBetweenPresents` column in both CSVs, compute:
     - **Median frame time (`P50` ms)**,
     - **99th-percentile frame time (`P99` ms)**, and
     - **Stutter frame count** (`count(msBetweenPresents > 16.67)` for 60 Hz stutter and `count(msBetweenPresents > 33.33)` for severe multi-frame hitching).

---

## 7. Benchmark 5 — Recovery & Ownership Verification Matrix

All 5 recovery scenarios were executed automatically against real disposable Windows x64 processes in `Ravan.Tests` (`Release` configuration, `21/21` passing):

| Scenario | Automated Test | Observed Result | Status |
| :--- | :--- | :--- | :---: |
| **1. Normal Optimizer Exit** | `Phase2CpuControlTests.JobObjectCpuCap_LaunchModifyRemove_AndNormalExitLeavesTargetAlive` & `CpuControlEngine.Dispose` | Priority leases restored to `Normal`; Job Object rate limits cleared and handles closed without terminating running target (`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` never set). | **Verified (Pass)** |
| **2. Forced Optimizer Termination (`Process.Kill`)** | `Phase6RecoveryAndEdgeUnitTests.ForcedOptimizerProcessTermination_RealProcessKill_RestoresTargetOnNextStartup` | Separate optimizer process applied `BelowNormal`, wrote `%LOCALAPPDATA%\Ravan\active-leases.json`, and was terminated via `Process.Kill()`. Fresh engine startup verified `(PID, CreationTimeFileTime)` + ownership and restored `Normal` in `197 ms`. | **Verified (Pass)** |
| **3. Target Process Exit** | `Phase4ProfilesAndGamingTests.GamingProfile_LaunchTwoSimultaneousGames...` | Multi-game session stayed active when Game #1 exited while Game #2 still ran; restored background priorities immediately when Game #2 (last game) exited; pruned dead PIDs from ring buffers and lease maps. | **Verified (Pass)** |
| **4. Process Identity Change / PID Reuse** | `Phase1TelemetryTests.CpuDeltaCalculator_DetectsPidReuseAndResetsBaseline` & `Phase6RecoveryAndEdgeUnitTests.PidReuseProtection...` | Forged orphaned lease with matching live `PID` but older `CreationTimeFileTime` was rejected (`0` modifications); live process kept its `AboveNormal` priority untouched. | **Verified (Pass)** |
| **5. Overlapping Rules & Manual Override** | `Phase6RecoveryAndEdgeUnitTests.ThreeWayConflictingRules...` & `Phase4ProfilesAndGamingTests.BatteryProfile...` | 3-way rule stack (`AboveNormal` + `Idle` + `BelowNormal` on a `High` baseline process) resolved to `Idle`, unwound step-by-step (`Idle -> BelowNormal -> AboveNormal -> High`), and preserved external manual overrides (`High`) across session restarts. | **Verified (Pass)** |
