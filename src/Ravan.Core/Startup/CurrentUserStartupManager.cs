using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace Ravan.Core.Startup;

public enum StartupEntrySource
{
    CurrentUserRegistryRun = 0,
    CurrentUserStartupFolder = 1,
    LocalMachineRegistryRunUnsupported = 2,
    PackagedOrTaskUnsupported = 3
}

public sealed record StartupAppEntry(
    string EntryId,
    string Name,
    string RawCommandAndArguments,
    StartupEntrySource Source,
    bool IsEnabled,
    bool IsSupportedByRavan,
    string LocationDisplay,
    string GuidanceNote);

public sealed class StartupBackupRecord
{
    public string EntryId { get; set; } = "";
    public string Name { get; set; } = "";
    public StartupEntrySource Source { get; set; }
    public string RawCommandAndArguments { get; set; } = "";
    public int RegistryValueKindInt { get; set; } = (int)RegistryValueKind.String;
    public string? OriginalFilePath { get; set; }
    public string? QuarantinedFilePath { get; set; }
    public byte[]? OriginalStartupApprovedBytes { get; set; }
    public DateTimeOffset DisabledAtUtc { get; set; }
}

public sealed record StartupOperationResult(bool Succeeded, string Message);

/// <summary>
/// Manages supported current-user Windows startup entries (HKCU Run &amp; Current-User Startup Folder)
/// with exact command, arguments, RegistryValueKind, and file byte preservation for 100% lossless restoration.
/// Enumerates unsupported machine-wide entries read-only and guides users to Windows Settings (ms-settings:startupapps).
/// </summary>
public sealed class CurrentUserStartupManager
{
    public const string DefaultHkcuRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string DefaultHkcuApprovedRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string HklmRunSubKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string HklmWow64RunSubKey = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _hkcuRunSubKey;
    private readonly string? _hkcuApprovedSubKey;
    private readonly string _userStartupFolderPath;
    private readonly string _backupStorageDir;
    private readonly string _backupManifestPath;
    private readonly bool _includeReadOnlyMachineEntries;
    private readonly object _ioLock = new();

    public CurrentUserStartupManager(
        string? customHkcuRunSubKey = null,
        string? customStartupFolderPath = null,
        string? customBackupStorageDir = null,
        bool includeReadOnlyMachineEntries = true)
    {
        _hkcuRunSubKey = customHkcuRunSubKey ?? DefaultHkcuRunSubKey;
        _hkcuApprovedSubKey = customHkcuRunSubKey is null ? DefaultHkcuApprovedRunSubKey : null;
        _userStartupFolderPath = customStartupFolderPath
                                 ?? Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        _backupStorageDir = customBackupStorageDir
                            ?? Path.Combine(
                                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                                "Ravan",
                                "StartupBackups");

        Directory.CreateDirectory(_backupStorageDir);
        _backupManifestPath = Path.Combine(_backupStorageDir, "startup-backups.json");
        _includeReadOnlyMachineEntries = includeReadOnlyMachineEntries;
    }

    public IReadOnlyList<StartupAppEntry> EnumerateEntries()
    {
        lock (_ioLock)
        {
            var results = new List<StartupAppEntry>();
            var backups = LoadBackupsLocked();
            var backedUpIds = backups.ToDictionary(b => b.EntryId, StringComparer.OrdinalIgnoreCase);

            // 1. Active HKCU\...\Run entries
            using (var runKey = Registry.CurrentUser.OpenSubKey(_hkcuRunSubKey, writable: false))
            using (var approvedKey = _hkcuApprovedSubKey is not null
                       ? Registry.CurrentUser.OpenSubKey(_hkcuApprovedSubKey, writable: false)
                       : null)
            {
                if (runKey is not null)
                {
                    foreach (var valueName in runKey.GetValueNames())
                    {
                        if (string.IsNullOrWhiteSpace(valueName))
                        {
                            continue;
                        }

                        var rawVal = runKey.GetValue(
                            valueName,
                            defaultValue: null,
                            options: RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

                        if (rawVal is null)
                        {
                            continue;
                        }

                        var id = $"hkcu-run::{valueName}";
                        var isApprovedDisabled = IsStartupApprovedDisabled(approvedKey, valueName);

                        results.Add(new StartupAppEntry(
                            EntryId: id,
                            Name: valueName,
                            RawCommandAndArguments: rawVal,
                            Source: StartupEntrySource.CurrentUserRegistryRun,
                            IsEnabled: !isApprovedDisabled,
                            IsSupportedByRavan: !isApprovedDisabled,
                            LocationDisplay: $@"HKCU\{_hkcuRunSubKey}",
                            GuidanceNote: isApprovedDisabled
                                ? "Currently disabled by Windows Task Manager / Settings (StartupApproved). Re-enable in Windows Startup Apps Settings."
                                : "Current-user registry entry — Ravan can disable and restore exact command and arguments."));
                    }
                }
            }

            // 2. Active Current-User Startup Folder entries
            if (Directory.Exists(_userStartupFolderPath))
            {
                foreach (var file in Directory.EnumerateFiles(_userStartupFolderPath))
                {
                    var fileName = Path.GetFileName(file);
                    if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var id = $"startup-folder::{fileName}";
                    results.Add(new StartupAppEntry(
                        EntryId: id,
                        Name: fileName,
                        RawCommandAndArguments: file,
                        Source: StartupEntrySource.CurrentUserStartupFolder,
                        IsEnabled: true,
                        IsSupportedByRavan: true,
                        LocationDisplay: _userStartupFolderPath,
                        GuidanceNote: "Current-user Startup folder item — Ravan preserves the exact file for restoration."));
                }
            }

            // 3. Entries disabled by Ravan (available for 1-click exact restoration!)
            foreach (var b in backedUpIds.Values)
            {
                if (results.Any(r => string.Equals(r.EntryId, b.EntryId, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                results.Add(new StartupAppEntry(
                    EntryId: b.EntryId,
                    Name: b.Name,
                    RawCommandAndArguments: b.RawCommandAndArguments,
                    Source: b.Source,
                    IsEnabled: false,
                    IsSupportedByRavan: true,
                    LocationDisplay: b.Source == StartupEntrySource.CurrentUserRegistryRun
                        ? $@"HKCU\{_hkcuRunSubKey} (Disabled by Ravan)"
                        : $"{_userStartupFolderPath} (Disabled by Ravan)",
                    GuidanceNote: $"Disabled by Ravan on {b.DisabledAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}. Original command & arguments preserved for exact restoration."));
            }

            // 4. Unsupported machine-wide HKLM entries (read-only guidance -> open Windows Startup Settings)
            if (_includeReadOnlyMachineEntries)
            {
                AppendReadOnlyHklmEntries(results, HklmRunSubKey, @"HKLM\...\Run");
                AppendReadOnlyHklmEntries(results, HklmWow64RunSubKey, @"HKLM\...\WOW6432Node\...\Run");
            }

            return results
                .OrderByDescending(e => e.IsSupportedByRavan)
                .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public StartupOperationResult DisableEntry(string entryId)
    {
        lock (_ioLock)
        {
            var backups = LoadBackupsLocked();
            if (backups.Any(b => string.Equals(b.EntryId, entryId, StringComparison.OrdinalIgnoreCase)))
            {
                return new StartupOperationResult(false, "Startup entry is already disabled by Ravan.");
            }

            if (entryId.StartsWith("hkcu-run::", StringComparison.OrdinalIgnoreCase))
            {
                var valueName = entryId["hkcu-run::".Length..];
                using var runKey = Registry.CurrentUser.OpenSubKey(_hkcuRunSubKey, writable: true);
                if (runKey is null)
                {
                    return new StartupOperationResult(false, $@"Registry key HKCU\{_hkcuRunSubKey} does not exist.");
                }

                var rawCommand = runKey.GetValue(
                    valueName,
                    defaultValue: null,
                    options: RegistryValueOptions.DoNotExpandEnvironmentNames) as string;

                if (rawCommand is null)
                {
                    return new StartupOperationResult(false, $"Startup registry entry '{valueName}' was not found.");
                }

                var valueKind = runKey.GetValueKind(valueName);
                byte[]? approvedBytes = null;
                if (_hkcuApprovedSubKey is not null)
                {
                    using var appKey = Registry.CurrentUser.OpenSubKey(_hkcuApprovedSubKey, writable: false);
                    approvedBytes = appKey?.GetValue(valueName) as byte[];
                }

                var record = new StartupBackupRecord
                {
                    EntryId = entryId,
                    Name = valueName,
                    Source = StartupEntrySource.CurrentUserRegistryRun,
                    RawCommandAndArguments = rawCommand,
                    RegistryValueKindInt = (int)valueKind,
                    OriginalStartupApprovedBytes = approvedBytes,
                    DisabledAtUtc = DateTimeOffset.UtcNow
                };

                // Persist backup BEFORE deleting registry value so crash safety is guaranteed
                backups.Add(record);
                SaveBackupsLocked(backups);

                runKey.DeleteValue(valueName, throwOnMissingValue: false);
                return new StartupOperationResult(
                    true,
                    $"Disabled startup entry '{valueName}'. Exact command ({rawCommand}) preserved for restoration.");
            }

            if (entryId.StartsWith("startup-folder::", StringComparison.OrdinalIgnoreCase))
            {
                var fileName = entryId["startup-folder::".Length..];
                var originalPath = Path.Combine(_userStartupFolderPath, fileName);
                if (!File.Exists(originalPath))
                {
                    return new StartupOperationResult(false, $"Startup file '{originalPath}' was not found.");
                }

                var quarantineDir = Path.Combine(_backupStorageDir, "Files");
                Directory.CreateDirectory(quarantineDir);
                var quarantinedPath = Path.Combine(quarantineDir, $"{Guid.NewGuid():N}_{fileName}");

                File.Copy(originalPath, quarantinedPath, overwrite: true);

                var record = new StartupBackupRecord
                {
                    EntryId = entryId,
                    Name = fileName,
                    Source = StartupEntrySource.CurrentUserStartupFolder,
                    RawCommandAndArguments = originalPath,
                    OriginalFilePath = originalPath,
                    QuarantinedFilePath = quarantinedPath,
                    DisabledAtUtc = DateTimeOffset.UtcNow
                };

                backups.Add(record);
                SaveBackupsLocked(backups);

                File.Delete(originalPath);
                return new StartupOperationResult(
                    true,
                    $"Disabled Startup folder item '{fileName}'. Exact file preserved for restoration.");
            }

            return new StartupOperationResult(
                false,
                "This startup entry type requires Administrator privileges or Windows Settings. Click 'Open Windows Startup Settings' to manage it in Windows 11.");
        }
    }

    public StartupOperationResult RestoreEntry(string entryId)
    {
        lock (_ioLock)
        {
            var backups = LoadBackupsLocked();
            var record = backups.FirstOrDefault(b => string.Equals(b.EntryId, entryId, StringComparison.OrdinalIgnoreCase));
            if (record is null)
            {
                return new StartupOperationResult(false, "No Ravan backup record found for this startup entry.");
            }

            if (record.Source == StartupEntrySource.CurrentUserRegistryRun)
            {
                using var runKey = Registry.CurrentUser.CreateSubKey(_hkcuRunSubKey, writable: true);
                var kind = Enum.IsDefined(typeof(RegistryValueKind), record.RegistryValueKindInt)
                    ? (RegistryValueKind)record.RegistryValueKindInt
                    : RegistryValueKind.String;

                runKey.SetValue(record.Name, record.RawCommandAndArguments, kind);

                if (record.OriginalStartupApprovedBytes is { Length: > 0 } bytes && _hkcuApprovedSubKey is not null)
                {
                    using var appKey = Registry.CurrentUser.CreateSubKey(_hkcuApprovedSubKey, writable: true);
                    appKey.SetValue(record.Name, bytes, RegistryValueKind.Binary);
                }

                backups.Remove(record);
                SaveBackupsLocked(backups);
                return new StartupOperationResult(
                    true,
                    $"Restored startup entry '{record.Name}' with exact original command and arguments: {record.RawCommandAndArguments}");
            }

            if (record.Source == StartupEntrySource.CurrentUserStartupFolder)
            {
                if (string.IsNullOrWhiteSpace(record.QuarantinedFilePath) || !File.Exists(record.QuarantinedFilePath))
                {
                    return new StartupOperationResult(false, "Quarantined startup file backup is missing.");
                }

                var targetPath = record.OriginalFilePath ?? Path.Combine(_userStartupFolderPath, record.Name);
                var parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    Directory.CreateDirectory(parent);
                }

                File.Copy(record.QuarantinedFilePath, targetPath, overwrite: true);
                File.Delete(record.QuarantinedFilePath);

                backups.Remove(record);
                SaveBackupsLocked(backups);
                return new StartupOperationResult(
                    true,
                    $"Restored Startup folder item '{record.Name}' to '{targetPath}'.");
            }

            return new StartupOperationResult(false, "Unsupported backup record type.");
        }
    }

    public static StartupOperationResult OpenWindowsStartupSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "ms-settings:startupapps",
                UseShellExecute = true
            });
            return new StartupOperationResult(
                true,
                "Opened Windows 11 Startup Apps Settings (ms-settings:startupapps). There you can toggle Store/MSIX StartupTask apps and machine-wide entries.");
        }
        catch (Exception ex)
        {
            return new StartupOperationResult(false, $"Could not launch ms-settings:startupapps: {ex.Message}");
        }
    }

    private static bool IsStartupApprovedDisabled(RegistryKey? approvedKey, string valueName)
    {
        if (approvedKey?.GetValue(valueName) is not byte[] bytes || bytes.Length < 4)
        {
            return false;
        }

        // Per Windows StartupApproved format: low byte 0x02 or 0x06 = enabled; 0x03 or odd values = disabled
        return (bytes[0] & 0x01) == 1;
    }

    private static void AppendReadOnlyHklmEntries(List<StartupAppEntry> list, string subKey, string displayRoot)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(subKey, writable: false);
            if (key is null)
            {
                return;
            }

            foreach (var name in key.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var val = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
                if (val is null)
                {
                    continue;
                }

                list.Add(new StartupAppEntry(
                    EntryId: $"hklm-readonly::{subKey}::{name}",
                    Name: name,
                    RawCommandAndArguments: val,
                    Source: StartupEntrySource.LocalMachineRegistryRunUnsupported,
                    IsEnabled: true,
                    IsSupportedByRavan: false,
                    LocationDisplay: displayRoot,
                    GuidanceNote: "Machine-wide (HKLM) startup entry — read-only for standard users. Use 'Open Windows Startup Settings' to toggle safely without modifying HKLM."));
            }
        }
        catch
        {
            // Standard user read ignored if key restricted
        }
    }

    private List<StartupBackupRecord> LoadBackupsLocked()
    {
        try
        {
            if (!File.Exists(_backupManifestPath))
            {
                return new List<StartupBackupRecord>();
            }

            var json = File.ReadAllText(_backupManifestPath);
            return JsonSerializer.Deserialize<List<StartupBackupRecord>>(json, JsonOptions)
                   ?? new List<StartupBackupRecord>();
        }
        catch
        {
            return new List<StartupBackupRecord>();
        }
    }

    private void SaveBackupsLocked(List<StartupBackupRecord> records)
    {
        if (records.Count == 0)
        {
            if (File.Exists(_backupManifestPath))
            {
                File.Delete(_backupManifestPath);
            }
            return;
        }

        var tmp = _backupManifestPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(records, JsonOptions));
        File.Move(tmp, _backupManifestPath, overwrite: true);
    }
}
