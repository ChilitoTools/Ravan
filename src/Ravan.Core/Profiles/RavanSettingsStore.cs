using System.Text.Json;
using Ravan.Core.Models;

namespace Ravan.Core.Profiles;

public enum RavanProfileKind
{
    Everyday = 0,
    Gaming = 1,
    Battery = 2
}

public sealed class SavedProcessRule
{
    public string RuleId { get; set; } = $"rule-{Guid.NewGuid():N}";
    public string Name { get; set; } = "";
    public ExecutableIdentity TargetExecutable { get; set; } = new("", false, "");
    public PriorityLevel TargetPriority { get; set; } = PriorityLevel.BelowNormal;
    public bool EnableEfficiencyEcoQos { get; set; }
    public bool ApplyInEveryday { get; set; } = true;
    public bool ApplyInGaming { get; set; } = true;
    public bool ApplyInBattery { get; set; } = true;
    public bool AcceptedByUser { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RavanUserSettings
{
    public RavanProfileKind ActiveProfile { get; set; } = RavanProfileKind.Everyday;
    public bool IsAdvancedMode { get; set; } = true;
    public int UiSchemaVersion { get; set; }
    public string LanguageCode { get; set; } = "en";
    public bool IsDarkTheme { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; }
    public int MonitoringRefreshIntervalMs { get; set; } = 1000;
    public bool ReducedMotionEnabled { get; set; }
    public bool CompactLayoutMode { get; set; }
    public bool SidebarCollapsed { get; set; }
    public bool AutoRamGuardEnabled { get; set; } = true;

    public List<SavedProcessRule> SavedRules { get; set; } = new();
    public List<ExecutableIdentity> Exclusions { get; set; } = new();

    // Gaming profile lists & manual session activation
    public bool ManualGamingSessionActive { get; set; }
    public List<ExecutableIdentity> GameExecutables { get; set; } = new();
    public List<ExecutableIdentity> GamingEligibleBackgroundApps { get; set; } = new();
    public List<ExecutableIdentity> GamingProtectedCompanionApps { get; set; } = CreateDefaultProtectedCompanions();

    // Battery profile approved efficiency targets & desktop/AC override
    public bool AllowBatteryEfficiencyOnAcPower { get; set; }
    public List<ExecutableIdentity> BatteryApprovedBackgroundApps { get; set; } = new();

    public static List<ExecutableIdentity> CreateDefaultProtectedCompanions() =>
        new()
        {
            ExecutableIdentity.FromProcess("obs64.exe", null),
            ExecutableIdentity.FromProcess("Discord.exe", null),
            ExecutableIdentity.FromProcess("TeamSpeak3.exe", null),
            ExecutableIdentity.FromProcess("nvcontainer.exe", null),
            ExecutableIdentity.FromProcess("ShareX.exe", null)
        };
}

public sealed class RavanSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly bool _isDefaultUserStore;
    private readonly object _ioLock = new();

    public RavanSettingsStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = customFilePath;
            _isDefaultUserStore = false;
        }
        else
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Ravan");
            Directory.CreateDirectory(dir);
            _filePath = Path.Combine(dir, "settings.json");
            _isDefaultUserStore = true;
        }
    }

    public string FilePath => _filePath;

    public RavanUserSettings Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return new RavanUserSettings
                    {
                        UiSchemaVersion = 2,
                        LanguageCode = _isDefaultUserStore ? "fa" : "en"
                    };
                }

                var json = File.ReadAllText(_filePath);
                var settings = JsonSerializer.Deserialize<RavanUserSettings>(json, JsonOptions);
                if (settings is null)
                {
                    return new RavanUserSettings();
                }

                if (settings.GamingProtectedCompanionApps.Count == 0)
                {
                    settings.GamingProtectedCompanionApps = RavanUserSettings.CreateDefaultProtectedCompanions();
                }

                // Upgrade legacy pre-OBSIDIAN X profiles cleanly into the new unified AppShell once
                if (settings.UiSchemaVersion < 2)
                {
                    settings.IsAdvancedMode = true;
                    settings.IsDarkTheme = true;
                    settings.UiSchemaVersion = 2;
                    Save(settings);
                }

                return settings;
            }
            catch
            {
                return new RavanUserSettings();
            }
        }
    }

    public void Save(RavanUserSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tmp, _filePath, overwrite: true);
        }
    }
}
