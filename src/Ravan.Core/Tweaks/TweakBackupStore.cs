using System.Text.Json;
using Microsoft.Win32;

namespace Ravan.Core.Tweaks;

public enum RegistryHiveKind
{
    CurrentUser = 0,
    LocalMachine = 1
}

public sealed class RegistryTweakBackup
{
    public string TweakKey { get; set; } = "";
    public RegistryHiveKind Hive { get; set; }
    public string SubKeyPath { get; set; } = "";
    public string ValueName { get; set; } = "";
    public bool ExistedBefore { get; set; }
    public int ValueKindInt { get; set; }
    public string? SerializedValue { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; }
}

public sealed class ServiceTweakBackup
{
    public string ServiceName { get; set; } = "";
    public int OriginalStartMode { get; set; }
    public bool WasRunning { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; }
}

public sealed class BcdTweakBackup
{
    public string EntryName { get; set; } = "";
    public bool ExistedBefore { get; set; }
    public string? OriginalValue { get; set; }
    public DateTimeOffset SavedAtUtc { get; set; }
}

public sealed class TweakBackupState
{
    public List<RegistryTweakBackup> RegistryBackups { get; set; } = new();
    public List<ServiceTweakBackup> ServiceBackups { get; set; } = new();
    public List<BcdTweakBackup> BcdBackups { get; set; } = new();
    public DateTimeOffset? LastBackupExportUtc { get; set; }
}

/// <summary>
/// Atomic JSON backup journal storing exact pre-tweak Windows Registry, Service, and BCD values
/// so every optimization applied by Ravan can be cleanly reversed.
/// </summary>
public sealed class TweakBackupStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly object _gate = new();

    public TweakBackupStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = customFilePath;
        }
        else
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Ravan");
            Directory.CreateDirectory(dir);
            _filePath = Path.Combine(dir, "tweak-backups.json");
        }
    }

    public string FilePath => _filePath;

    public TweakBackupState Load()
    {
        lock (_gate)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return new TweakBackupState();
                }

                var json = File.ReadAllText(_filePath);
                return JsonSerializer.Deserialize<TweakBackupState>(json, JsonOptions) ?? new TweakBackupState();
            }
            catch
            {
                return new TweakBackupState();
            }
        }
    }

    public void Save(TweakBackupState state)
    {
        lock (_gate)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, _filePath, overwrite: true);
        }
    }

    public bool BackupAndSetRegistryValue(
        string tweakKey,
        RegistryHiveKind hive,
        string subKeyPath,
        string valueName,
        object newValue,
        RegistryValueKind valueKind,
        out string error)
    {
        try
        {
            var root = OpenRoot(hive);
            using var key = root.CreateSubKey(subKeyPath, writable: true);
            if (key is null)
            {
                error = $"Could not open registry key '{hive}\\{subKeyPath}'.";
                return false;
            }

            lock (_gate)
            {
                var state = Load();
                var alreadyBackedUp = state.RegistryBackups.Any(b =>
                    b.Hive == hive &&
                    string.Equals(b.SubKeyPath, subKeyPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.ValueName, valueName, StringComparison.OrdinalIgnoreCase));

                if (!alreadyBackedUp)
                {
                    var existing = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    var existed = existing is not null;
                    var existingKind = existed ? key.GetValueKind(valueName) : valueKind;

                    state.RegistryBackups.Add(new RegistryTweakBackup
                    {
                        TweakKey = tweakKey,
                        Hive = hive,
                        SubKeyPath = subKeyPath,
                        ValueName = valueName,
                        ExistedBefore = existed,
                        ValueKindInt = (int)existingKind,
                        SerializedValue = existed ? SerializeRegistryValue(existing!, existingKind) : null,
                        SavedAtUtc = DateTimeOffset.UtcNow
                    });
                    Save(state);
                }
            }

            key.SetValue(valueName, newValue, valueKind);
            error = "";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = $"Administrator access required to modify '{hive}\\{subKeyPath}'.";
            return false;
        }
        catch (Exception ex)
        {
            error = $"Registry write error on '{subKeyPath}\\{valueName}': {ex.Message}";
            return false;
        }
    }

    public bool BackupAndDeleteRegistryValue(
        string tweakKey,
        RegistryHiveKind hive,
        string subKeyPath,
        string valueName,
        out string error)
    {
        try
        {
            var root = OpenRoot(hive);
            using var key = root.OpenSubKey(subKeyPath, writable: true);
            if (key is null)
            {
                error = "";
                return true;
            }

            var existing = key.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (existing is null)
            {
                error = "";
                return true;
            }

            var existingKind = key.GetValueKind(valueName);
            lock (_gate)
            {
                var state = Load();
                var alreadyBackedUp = state.RegistryBackups.Any(b =>
                    b.Hive == hive &&
                    string.Equals(b.SubKeyPath, subKeyPath, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(b.ValueName, valueName, StringComparison.OrdinalIgnoreCase));

                if (!alreadyBackedUp)
                {
                    state.RegistryBackups.Add(new RegistryTweakBackup
                    {
                        TweakKey = tweakKey,
                        Hive = hive,
                        SubKeyPath = subKeyPath,
                        ValueName = valueName,
                        ExistedBefore = true,
                        ValueKindInt = (int)existingKind,
                        SerializedValue = SerializeRegistryValue(existing, existingKind),
                        SavedAtUtc = DateTimeOffset.UtcNow
                    });
                    Save(state);
                }
            }

            key.DeleteValue(valueName, throwOnMissingValue: false);
            error = "";
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            error = $"Administrator access required to delete '{hive}\\{subKeyPath}\\{valueName}'.";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public int RestoreTweaksByKeyPrefix(string keyPrefix, out List<string> errors)
    {
        errors = new List<string>();
        var restored = 0;

        lock (_gate)
        {
            var state = Load();
            var matchingReg = state.RegistryBackups
                .Where(b => b.TweakKey.StartsWith(keyPrefix, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var backup in matchingReg)
            {
                try
                {
                    var root = OpenRoot(backup.Hive);
                    using var key = root.OpenSubKey(backup.SubKeyPath, writable: true);
                    if (!backup.ExistedBefore)
                    {
                        key?.DeleteValue(backup.ValueName, throwOnMissingValue: false);
                    }
                    else
                    {
                        using var writableKey = key ?? root.CreateSubKey(backup.SubKeyPath, writable: true);
                        var kind = Enum.IsDefined(typeof(RegistryValueKind), backup.ValueKindInt)
                            ? (RegistryValueKind)backup.ValueKindInt
                            : RegistryValueKind.DWord;
                        var val = DeserializeRegistryValue(backup.SerializedValue, kind);
                        if (val is not null)
                        {
                            writableKey.SetValue(backup.ValueName, val, kind);
                        }
                    }

                    state.RegistryBackups.Remove(backup);
                    restored++;
                }
                catch (Exception ex)
                {
                    errors.Add($"{backup.SubKeyPath}\\{backup.ValueName}: {ex.Message}");
                }
            }

            Save(state);
        }

        return restored;
    }

    public void RecordServiceBackup(string serviceName, int originalStartMode, bool wasRunning)
    {
        lock (_gate)
        {
            var state = Load();
            if (!state.ServiceBackups.Any(s => string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase)))
            {
                state.ServiceBackups.Add(new ServiceTweakBackup
                {
                    ServiceName = serviceName,
                    OriginalStartMode = originalStartMode,
                    WasRunning = wasRunning,
                    SavedAtUtc = DateTimeOffset.UtcNow
                });
                Save(state);
            }
        }
    }

    public ServiceTweakBackup? PopServiceBackup(string serviceName)
    {
        lock (_gate)
        {
            var state = Load();
            var match = state.ServiceBackups.FirstOrDefault(s =>
                string.Equals(s.ServiceName, serviceName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                state.ServiceBackups.Remove(match);
                Save(state);
            }
            return match;
        }
    }

    public IReadOnlyList<ServiceTweakBackup> PopAllServiceBackups()
    {
        lock (_gate)
        {
            var state = Load();
            var items = state.ServiceBackups.ToList();
            state.ServiceBackups.Clear();
            Save(state);
            return items;
        }
    }

    public void RecordBcdBackup(string entryName, bool existedBefore, string? originalValue)
    {
        lock (_gate)
        {
            var state = Load();
            if (!state.BcdBackups.Any(b => string.Equals(b.EntryName, entryName, StringComparison.OrdinalIgnoreCase)))
            {
                state.BcdBackups.Add(new BcdTweakBackup
                {
                    EntryName = entryName,
                    ExistedBefore = existedBefore,
                    OriginalValue = originalValue,
                    SavedAtUtc = DateTimeOffset.UtcNow
                });
                Save(state);
            }
        }
    }

    public IReadOnlyList<BcdTweakBackup> PopAllBcdBackups()
    {
        lock (_gate)
        {
            var state = Load();
            var items = state.BcdBackups.ToList();
            state.BcdBackups.Clear();
            Save(state);
            return items;
        }
    }

    public static object? ReadRegistryValue(RegistryHiveKind hive, string subKeyPath, string valueName)
    {
        try
        {
            using var key = OpenRoot(hive).OpenSubKey(subKeyPath, writable: false);
            return key?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch
        {
            return null;
        }
    }

    private static RegistryKey OpenRoot(RegistryHiveKind hive) =>
        hive == RegistryHiveKind.CurrentUser
            ? RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64)
            : RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);

    private static string SerializeRegistryValue(object value, RegistryValueKind kind) =>
        kind switch
        {
            RegistryValueKind.Binary when value is byte[] bytes => Convert.ToBase64String(bytes),
            RegistryValueKind.MultiString when value is string[] arr => JsonSerializer.Serialize(arr),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? ""
        };

    private static object? DeserializeRegistryValue(string? raw, RegistryValueKind kind)
    {
        if (raw is null)
        {
            return null;
        }

        return kind switch
        {
            RegistryValueKind.DWord => int.TryParse(raw, out var d) ? d : 0,
            RegistryValueKind.QWord => long.TryParse(raw, out var q) ? q : 0L,
            RegistryValueKind.Binary => Convert.FromBase64String(raw),
            RegistryValueKind.MultiString => JsonSerializer.Deserialize<string[]>(raw) ?? Array.Empty<string>(),
            _ => raw
        };
    }
}
