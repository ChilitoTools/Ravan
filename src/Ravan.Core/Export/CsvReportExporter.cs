using System.Globalization;
using System.Text;
using Ravan.Core.Control;
using Ravan.Core.Models;

namespace Ravan.Core.Export;

/// <summary>
/// Exports local UTF-8 CSV telemetry and audit timeline files with explicit ISO-8601 timestamps,
/// column unit suffixes, sampling window metadata, and explicit "Unavailable" values for inaccessible readings.
/// </summary>
public static class CsvReportExporter
{
    public const string UnavailableMarker = "Unavailable";

    public static string BuildTelemetrySnapshotCsv(SystemTelemetrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sb = new StringBuilder(16 * 1024);

        var isoTs = snapshot.TimestampUtc.ToString("O", CultureInfo.InvariantCulture);
        var windowSec = snapshot.SamplingInterval.TotalSeconds > 0
            ? snapshot.SamplingInterval.TotalSeconds.ToString("F3", CultureInfo.InvariantCulture)
            : UnavailableMarker;
        var sysCpu = FormatNullableDouble(snapshot.SystemCpuPercent, "F2");
        var sysAvail = FormatNullableLong(snapshot.Memory.AvailablePhysicalBytes);
        var sysTotal = FormatNullableLong(snapshot.Memory.TotalPhysicalBytes);
        var sysCommit = FormatNullableLong(snapshot.Memory.CommitTotalBytes);
        var sysCommitLimit = FormatNullableLong(snapshot.Memory.CommitLimitBytes);

        sb.AppendLine(
            "Timestamp_UTC_ISO8601,SamplingWindow_Seconds,LogicalProcessors_Count,SystemCpu_PercentOfTotalCapacity," +
            "SystemAvailablePhysical_Bytes,SystemTotalPhysical_Bytes,SystemCommitCharge_Bytes,SystemCommitLimit_Bytes," +
            "Process_PID,Process_Name,ProcessCpu_PercentOfTotalCapacity,WorkingSet_Bytes,PrivateBytes_Bytes," +
            "Priority_Class,Role,Executable_Path");

        foreach (var p in snapshot.Processes)
        {
            var procCpu = p.CpuPercent.HasValue
                ? p.CpuPercent.Value.ToString("F2", CultureInfo.InvariantCulture)
                : UnavailableMarker;
            var ws = FormatNullableLong(p.WorkingSetBytes);
            var priv = FormatNullableLong(p.PrivateBytes);
            var prio = p.Priority == PriorityLevel.Unavailable ? UnavailableMarker : p.Priority.ToString();
            var role = p.IsForeground ? "Foreground" : p.IsProtectedOrCritical ? "Protected" : "Background";
            var path = !string.IsNullOrWhiteSpace(p.ExecutablePath) ? p.ExecutablePath : UnavailableMarker;

            sb.Append(EscapeCsv(isoTs)).Append(',')
              .Append(EscapeCsv(windowSec)).Append(',')
              .Append(snapshot.LogicalProcessorCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(EscapeCsv(sysCpu)).Append(',')
              .Append(EscapeCsv(sysAvail)).Append(',')
              .Append(EscapeCsv(sysTotal)).Append(',')
              .Append(EscapeCsv(sysCommit)).Append(',')
              .Append(EscapeCsv(sysCommitLimit)).Append(',')
              .Append(p.Pid.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(EscapeCsv(p.ProcessName)).Append(',')
              .Append(EscapeCsv(procCpu)).Append(',')
              .Append(EscapeCsv(ws)).Append(',')
              .Append(EscapeCsv(priv)).Append(',')
              .Append(EscapeCsv(prio)).Append(',')
              .Append(EscapeCsv(role)).Append(',')
              .Append(EscapeCsv(path))
              .AppendLine();
        }

        return sb.ToString();
    }

    public static string BuildAuditTimelineCsv(IEnumerable<ActionAuditEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var sb = new StringBuilder(4096);
        sb.AppendLine("Timestamp_UTC_ISO8601,Action_Kind,Target,Process_PID,Trigger,Before_State,After_State,Details");

        foreach (var e in entries)
        {
            sb.Append(EscapeCsv(e.TimestampUtc.ToString("O", CultureInfo.InvariantCulture))).Append(',')
              .Append(EscapeCsv(e.Kind.ToString())).Append(',')
              .Append(EscapeCsv(e.TargetDisplay)).Append(',')
              .Append(e.Pid.HasValue ? e.Pid.Value.ToString(CultureInfo.InvariantCulture) : UnavailableMarker).Append(',')
              .Append(EscapeCsv(e.Trigger)).Append(',')
              .Append(EscapeCsv(e.BeforeState)).Append(',')
              .Append(EscapeCsv(e.AfterState)).Append(',')
              .Append(EscapeCsv(e.Details))
              .AppendLine();
        }

        return sb.ToString();
    }

    public static void WriteUtf8CsvFile(string filePath, string csvContent)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        // Write UTF-8 with BOM so Persian text and columns open cleanly in Excel and editors
        File.WriteAllText(filePath, csvContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static string FormatNullableDouble(double? value, string format) =>
        value.HasValue ? value.Value.ToString(format, CultureInfo.InvariantCulture) : UnavailableMarker;

    private static string FormatNullableLong(long? value) =>
        value.HasValue && value.Value >= 0 ? value.Value.ToString(CultureInfo.InvariantCulture) : UnavailableMarker;

    private static string EscapeCsv(string? field)
    {
        if (string.IsNullOrEmpty(field))
        {
            return UnavailableMarker;
        }

        if (field.Contains(',') || field.Contains('"') || field.Contains('\r') || field.Contains('\n'))
        {
            return "\"" + field.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return field;
    }
}
