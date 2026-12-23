using System.Text.Json;
using Ravan.Core.Models;

namespace Ravan.Core.Control;

public sealed record ActiveRuleGrant(
    string RuleId,
    string RuleLabel,
    string TriggerDescription,
    PriorityLevel TargetPriority,
    bool EnableEfficiencyEcoQos,
    DateTimeOffset AppliedAtUtc,
    DateTimeOffset? ExpiresAtUtc);

/// <summary>
/// Serializable active priority modification lease persisted to disk so Ravan can safely
/// restore owned process settings even after an unexpected crash or forced optimizer restart.
/// </summary>
public sealed class PersistedPriorityLease
{
    public int Pid { get; set; }
    public long CreationTimeFileTime { get; set; }
    public string ProcessName { get; set; } = "";
    public string? ExecutablePath { get; set; }
    public PriorityLevel OriginalPriority { get; set; }
    public PriorityLevel LastAppliedPriority { get; set; }
    public bool AppliedEfficiencyEcoQos { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public List<ActiveRuleGrant> Grants { get; set; } = new();

    public ProcessIdentity Identity => new(Pid, CreationTimeFileTime);
}

public sealed class LeaseJournalStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _filePath;
    private readonly object _ioLock = new();

    public LeaseJournalStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            _filePath = customFilePath;
        }
        else
        {
            var appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Ravan");
            Directory.CreateDirectory(appData);
            _filePath = Path.Combine(appData, "active-leases.json");
        }
    }

    public string FilePath => _filePath;

    public IReadOnlyList<PersistedPriorityLease> Load()
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(_filePath))
                {
                    return Array.Empty<PersistedPriorityLease>();
                }

                var json = File.ReadAllText(_filePath);
                var items = JsonSerializer.Deserialize<List<PersistedPriorityLease>>(json, JsonOptions);
                return items ?? (IReadOnlyList<PersistedPriorityLease>)Array.Empty<PersistedPriorityLease>();
            }
            catch
            {
                return Array.Empty<PersistedPriorityLease>();
            }
        }
    }

    public void Save(IEnumerable<PersistedPriorityLease> leases)
    {
        lock (_ioLock)
        {
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var list = leases.ToList();
            if (list.Count == 0)
            {
                if (File.Exists(_filePath))
                {
                    File.Delete(_filePath);
                }
                return;
            }

            var tempPath = _filePath + ".tmp";
            var json = JsonSerializer.Serialize(list, JsonOptions);
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _filePath, overwrite: true);
        }
    }
}
