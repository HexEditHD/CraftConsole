using CraftConsole.Core.Models;
using CraftConsole.Web.Services;
using Xunit;

namespace CraftConsole.Tests.Web;

public class AutomationValidatorTests
{
    private static ScheduledTask Task(TriggerType trigger, string value, TaskActionType action = TaskActionType.SendCommand, string actionValue = "save-all")
        => new() { Name = "T", TriggerType = trigger, TriggerValue = value, ActionType = action, ActionValue = actionValue };

    [Theory]
    [InlineData("4:30", "04:30")]
    [InlineData("04:30", "04:30")]
    [InlineData(" 23:05 ", "23:05")]
    public void A_daily_time_is_normalised_to_HH_mm(string input, string expected)
    {
        var task = Task(TriggerType.TimeCron, input);
        Assert.Null(AutomationValidator.ValidateTask(task, []));
        Assert.Equal(expected, task.TriggerValue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("25:00")]
    [InlineData("4:60")]
    [InlineData("4pm")]
    [InlineData("430")]
    public void A_bad_daily_time_is_rejected(string input)
        => Assert.NotNull(AutomationValidator.ValidateTask(Task(TriggerType.TimeCron, input), []));

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("abc")]
    [InlineData("")]
    public void A_non_positive_interval_is_rejected(string input)
        => Assert.NotNull(AutomationValidator.ValidateTask(Task(TriggerType.Interval, input), []));

    [Fact]
    public void A_positive_interval_is_accepted()
        => Assert.Null(AutomationValidator.ValidateTask(Task(TriggerType.Interval, "60"), []));

    [Fact]
    public void A_task_needs_a_name()
    {
        var task = Task(TriggerType.Interval, "60");
        task.Name = "  ";
        Assert.NotNull(AutomationValidator.ValidateTask(task, []));
    }

    [Fact]
    public void A_RunBackup_task_must_name_an_existing_job()
    {
        var id = Guid.NewGuid();
        var ok = Task(TriggerType.Interval, "60", TaskActionType.RunBackup, id.ToString());
        var missing = Task(TriggerType.Interval, "60", TaskActionType.RunBackup, Guid.NewGuid().ToString());
        var junk = Task(TriggerType.Interval, "60", TaskActionType.RunBackup, "not-a-guid");

        Assert.Null(AutomationValidator.ValidateTask(ok, [id]));
        Assert.NotNull(AutomationValidator.ValidateTask(missing, [id]));
        Assert.NotNull(AutomationValidator.ValidateTask(junk, [id]));
    }

    private static BackupJob Job(string name = "World", string[]? sources = null, string dest = "backups")
        => new() { Name = name, SourcePaths = [.. sources ?? ["world"]], DestinationPath = dest };

    [Fact]
    public void A_well_formed_backup_job_is_accepted()
        => Assert.Null(AutomationValidator.ValidateBackupJob(Job()));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:world")]
    [InlineData("na\0me")]
    public void A_bad_backup_name_is_rejected(string name)
        => Assert.NotNull(AutomationValidator.ValidateBackupJob(Job(name)));

    [Fact]
    public void A_backup_job_needs_a_source_and_a_destination()
    {
        Assert.NotNull(AutomationValidator.ValidateBackupJob(Job(sources: [])));
        Assert.NotNull(AutomationValidator.ValidateBackupJob(Job(sources: [" "])));
        Assert.NotNull(AutomationValidator.ValidateBackupJob(Job(dest: " ")));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-50)]
    public void A_negative_KeepLast_is_rejected(int keep)
    {
        var job = Job();
        job.KeepLast = keep;
        Assert.NotNull(AutomationValidator.ValidateBackupJob(job));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(7)]
    public void A_missing_zero_or_positive_KeepLast_is_accepted(int? keep)
    {
        var job = Job();
        job.KeepLast = keep;
        Assert.Null(AutomationValidator.ValidateBackupJob(job));
    }

    [Theory]
    [InlineData("", true)]
    [InlineData("0", true)]
    [InlineData("15", true)]
    [InlineData("3600", true)]
    [InlineData("-1", false)]
    [InlineData("3601", false)]
    [InlineData("soon", false)]
    public void A_restart_warning_must_be_0_to_3600_seconds(string value, bool ok)
    {
        var task = Task(TriggerType.Interval, "60", TaskActionType.RestartServer, value);
        Assert.Equal(ok, AutomationValidator.ValidateTask(task, []) is null);
    }

    [Fact]
    public void Two_backup_jobs_cannot_share_a_name_and_a_folder()
    {
        static BackupJob Job(string name, string folder)
            => new() { Name = name, SourcePaths = ["/srv/world"], DestinationPath = folder };
        var existing = Job("World", Path.Combine(Path.GetTempPath(), "bk"));

        Assert.NotNull(AutomationValidator.ValidateBackupJob(
            Job("world", Path.Combine(Path.GetTempPath(), "bk") + Path.DirectorySeparatorChar), [existing]));
        Assert.Null(AutomationValidator.ValidateBackupJob(Job("Other", existing.DestinationPath), [existing]));
        Assert.Null(AutomationValidator.ValidateBackupJob(
            Job("World", Path.Combine(Path.GetTempPath(), "elsewhere")), [existing]));
    }
}
