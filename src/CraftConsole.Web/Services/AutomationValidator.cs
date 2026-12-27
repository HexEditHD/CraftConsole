using System.Globalization;
using CraftConsole.Core.Models;
using CraftConsole.Core.Servers;

namespace CraftConsole.Web.Services;

/// <summary>
/// Server-side validation for scheduled tasks and backup jobs. The UI checks some
/// of this too, but the API is the only gate a hand-written request goes through.
/// Each method returns an error message, or null when the input is acceptable.
/// </summary>
public static class AutomationValidator
{
    // Path.GetInvalidFileNameChars() differs by OS (on Linux it is just '/' and
    // NUL), so the separators and drive colon are rejected explicitly too — a
    // name built here on one OS must still be a plain file name on any other.
    private static readonly char[] InvalidNameChars =
        [.. Path.GetInvalidFileNameChars(), '/', '\\', ':'];

    /// <summary>
    /// Validates a task and normalises it in place (a daily time such as "4:30"
    /// becomes "04:30", the form the scheduler compares against).
    /// </summary>
    public static string? ValidateTask(ScheduledTask task, IReadOnlyCollection<Guid> backupJobIds)
    {
        if (string.IsNullOrWhiteSpace(task.Name))
            return "A task needs a name.";

        switch (task.TriggerType)
        {
            case TriggerType.Interval:
                if (!int.TryParse(task.TriggerValue?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var secs) || secs <= 0)
                    return "An interval task needs a whole number of seconds greater than 0.";
                task.TriggerValue = secs.ToString(CultureInfo.InvariantCulture);
                break;

            case TriggerType.TimeCron:
                if (!TimeOnly.TryParseExact(task.TriggerValue?.Trim(), ["H:mm", "HH:mm"],
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
                    return "A daily task needs a time of day in HH:mm format, e.g. 04:30.";
                task.TriggerValue = time.ToString("HH:mm", CultureInfo.InvariantCulture);
                break;
        }

        if (task.ActionType == TaskActionType.RunBackup
            && !(Guid.TryParse(task.ActionValue, out var jobId) && backupJobIds.Contains(jobId)))
            return "Choose an existing backup job for this task.";

        // ActionValue of a restart is the optional "warn players N seconds before".
        if (task.ActionType == TaskActionType.RestartServer
            && !string.IsNullOrWhiteSpace(task.ActionValue)
            && !(int.TryParse(task.ActionValue.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var warn) && warn <= 3600))
            return "The restart warning must be a whole number of seconds from 0 to 3600.";

        return null;
    }

    public static string? ValidateBackupJob(BackupJob job, IEnumerable<BackupJob>? otherJobs = null)
    {
        var name = job.Name?.Trim();
        if (string.IsNullOrEmpty(name))
            return "A backup job needs a name.";
        if (name.IndexOfAny(InvalidNameChars) >= 0)
            return "The backup name can't contain / \\ : or other characters that are invalid in a file name.";
        if (job.SourcePaths is null || !job.SourcePaths.Any(p => !string.IsNullOrWhiteSpace(p)))
            return "Add at least one source folder to back up.";
        if (string.IsNullOrWhiteSpace(job.DestinationPath))
            return "A backup job needs a destination folder.";
        if (job.KeepLast is < 0)
            return "Keep-last must be 0 (keep all) or a positive number.";

        // Archives are told apart by name alone, so each job would delete the other's.
        if (otherJobs?.Any(o => string.Equals(o.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)
                && SameFolder(o.DestinationPath, job.DestinationPath)) == true)
            return $"Another backup job named \"{name}\" already saves to this folder. Use a different name or folder.";
        return null;
    }

    private static bool SameFolder(string a, string b)
    {
        try { return RunningServerDetector.SameDirectory(a, b); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}
