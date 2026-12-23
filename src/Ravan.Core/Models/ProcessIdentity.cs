namespace Ravan.Core.Models;

/// <summary>
/// Uniquely identifies a live OS process instance by combining its PID with its kernel creation timestamp (100-ns FILETIME).
/// Prevents misattributing telemetry or applying restorations when Windows recycles a PID.
/// </summary>
public readonly record struct ProcessIdentity(int Pid, long CreationTimeFileTime)
{
    public bool IsValid => Pid > 0 && CreationTimeFileTime > 0;

    public DateTimeOffset? CreationTimeUtc =>
        CreationTimeFileTime > 0
            ? DateTimeOffset.FromFileTime(CreationTimeFileTime).ToUniversalTime()
            : null;

    public override string ToString() => $"{Pid}@{CreationTimeFileTime}";
}

/// <summary>
/// Stable executable identity used for saved rules across process restarts.
/// Prefers normalized full executable path when available, falling back to normalized executable file name.
/// </summary>
public sealed record ExecutableIdentity(string NormalizedKey, bool IsFullPath, string DisplayName)
{
    public static ExecutableIdentity FromProcess(string processName, string? executablePath)
    {
        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var normalizedPath = executablePath.Trim().Replace('/', '\\');
            return new ExecutableIdentity(
                normalizedPath.ToUpperInvariant(),
                IsFullPath: true,
                DisplayName: Path.GetFileName(normalizedPath));
        }

        var cleanName = processName.Trim();
        if (!cleanName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            cleanName += ".exe";
        }

        return new ExecutableIdentity(
            cleanName.ToUpperInvariant(),
            IsFullPath: false,
            DisplayName: cleanName);
    }

    public bool Matches(string processName, string? executablePath)
    {
        if (IsFullPath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            return string.Equals(
                executablePath.Trim().Replace('/', '\\'),
                NormalizedKey,
                StringComparison.OrdinalIgnoreCase);
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            var fileName = Path.GetFileName(executablePath);
            if (string.Equals(fileName, NormalizedKey, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var candidate = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName
            : processName + ".exe";

        return string.Equals(candidate, NormalizedKey, StringComparison.OrdinalIgnoreCase);
    }
}
