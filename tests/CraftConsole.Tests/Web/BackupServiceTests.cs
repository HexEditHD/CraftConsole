using System.IO.Compression;
using System.Text;
using CraftConsole.Core.Models;
using CraftConsole.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace CraftConsole.Tests.Web;

public class BackupServiceTests : IDisposable
{
    private readonly string _root;
    private readonly EventBroker _broker = new();
    private readonly BackupService _backups;

    public BackupServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "cc-backup-test-" + Guid.NewGuid());
        Directory.CreateDirectory(_root);
        _backups = new BackupService(
            _broker, new SettingsHolder(DataDir), NullLogger<BackupService>.Instance);
    }

    private string DataDir => Path.Combine(_root, "appdata");
    private string SourceDir => Path.Combine(_root, "server");
    private string DestDir => Path.Combine(_root, "backups");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private void SeedSource()
    {
        Directory.CreateDirectory(Path.Combine(SourceDir, "world", "region"));
        File.WriteAllText(Path.Combine(SourceDir, "server.properties"), "max-players=20\n");
        File.WriteAllText(Path.Combine(SourceDir, "world", "level.dat"), "level");
        File.WriteAllText(Path.Combine(SourceDir, "world", "region", "r.0.0.mca"), "region");
    }

    private BackupJob NewJob(string name = "World") => new()
    {
        Name = name,
        SourcePaths = [Path.Combine(SourceDir, "world"), Path.Combine(SourceDir, "server.properties")],
        DestinationPath = DestDir,
        Compression = CompressionLevel.Fastest,
    };

    // ── CRUD and persistence ──────────────────────────────────────────────

    [Fact]
    public async Task Jobs_round_trip_through_disk()
    {
        var job = await _backups.AddAsync(NewJob());

        // A second instance over the same folder must see it.
        var reloaded = new BackupService(
            _broker, new SettingsHolder(DataDir), NullLogger<BackupService>.Instance);

        var jobs = await reloaded.SnapshotAsync();

        Assert.Single(jobs);
        Assert.Equal(job.Id, jobs[0].Id);
        Assert.Equal("World", jobs[0].Name);
    }

    [Fact]
    public async Task Update_and_delete_report_whether_the_job_existed()
    {
        var job = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.UpdateAsync(job.Id, NewJob("Renamed")));
        Assert.False(await _backups.UpdateAsync(Guid.NewGuid(), NewJob()));

        Assert.Equal("Renamed", (await _backups.SnapshotAsync())[0].Name);

        Assert.True(await _backups.DeleteAsync(job.Id));
        Assert.False(await _backups.DeleteAsync(job.Id));
        Assert.Empty(await _backups.SnapshotAsync());
    }

    [Fact]
    public async Task Update_persists_the_enabled_flag()
    {
        var job = await _backups.AddAsync(NewJob());
        Assert.True(job.IsEnabled);

        var updated = NewJob();
        updated.IsEnabled = false;
        await _backups.UpdateAsync(job.Id, updated);

        Assert.False((await _backups.SnapshotAsync())[0].IsEnabled);
    }

    // ── Retention, partial files, locked files ────────────────────────────

    private void SeedOldArchives(string name, int count)
    {
        Directory.CreateDirectory(DestDir);
        for (var i = 0; i < count; i++)
        {
            var path = Path.Combine(DestDir, $"{name}_2020-01-0{i + 1}_00-00-00.zip");
            File.WriteAllText(path, "x");
            // Older index = older file, all well before the run about to happen.
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-(count - i)));
        }
    }

    [Fact]
    public async Task KeepLast_prunes_the_oldest_archives_after_a_successful_run()
    {
        SeedSource();
        SeedOldArchives("World", 4);
        var job = NewJob();
        job.KeepLast = 3;
        var added = await _backups.AddAsync(job);

        Assert.True(await _backups.RunAsync(added.Id));

        var names = Directory.GetFiles(DestDir, "World_*.zip").Select(Path.GetFileName).ToList();
        Assert.Equal(3, names.Count);
        // The two oldest seeded archives are gone; the two newest seeded ones and the fresh one stay.
        Assert.DoesNotContain("World_2020-01-01_00-00-00.zip", names);
        Assert.DoesNotContain("World_2020-01-02_00-00-00.zip", names);
        Assert.Contains("World_2020-01-04_00-00-00.zip", names);
        Assert.Contains("World_2020-01-03_00-00-00.zip", names);
    }

    [Fact]
    public async Task Without_KeepLast_every_archive_is_kept()
    {
        SeedSource();
        SeedOldArchives("World", 4);
        var added = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.RunAsync(added.Id));

        Assert.Equal(5, Directory.GetFiles(DestDir, "World_*.zip").Length);
    }

    [Fact]
    public async Task A_successful_run_leaves_no_partial_file()
    {
        SeedSource();
        var added = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.RunAsync(added.Id));

        Assert.Single(Directory.GetFiles(DestDir, "*.zip"));
        Assert.Empty(Directory.GetFiles(DestDir, "*.partial"));
    }

    [Fact]
    public async Task A_failed_run_removes_its_partial_file_and_keeps_no_zip()
    {
        SeedSource();
        Directory.CreateDirectory(DestDir);
        // Occupy the final archive name (this second and the next two) with a
        // directory, so the closing rename fails after the partial was written.
        for (var s = 0; s < 3; s++)
            Directory.CreateDirectory(Path.Combine(
                DestDir, $"World_{DateTimeOffset.Now.AddSeconds(s):yyyy-MM-dd_HH-mm-ss}.zip"));
        var added = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.RunAsync(added.Id));

        Assert.Empty(Directory.GetFiles(DestDir, "*.partial"));
        Assert.Empty(Directory.GetFiles(DestDir, "*.zip"));
    }

    [Fact]
    public async Task A_second_concurrent_run_of_the_same_job_is_rejected()
    {
        SeedSource();
        // Enough data that the first run is still going when the second starts.
        File.WriteAllBytes(Path.Combine(SourceDir, "world", "big.bin"), new byte[64 * 1024 * 1024]);
        var job = NewJob();
        job.Compression = CompressionLevel.Optimal;
        var added = await _backups.AddAsync(job);

        var first = _backups.RunAsync(added.Id);
        await Assert.ThrowsAsync<BackupService.BackupAlreadyRunningException>(
            () => _backups.RunAsync(added.Id));
        await first;

        // Once finished, the job can run again.
        Assert.True(await _backups.RunAsync(added.Id));
    }

    [Fact]
    public async Task A_file_the_OS_will_not_release_is_skipped_not_fatal()
    {
        // Share-mode locking is a Windows behaviour; elsewhere an open file is
        // still readable.
        if (!OperatingSystem.IsWindows()) return;

        SeedSource();
        var locked = Path.Combine(SourceDir, "world", "locked.dat");
        File.WriteAllText(locked, "held open");
        var added = await _backups.AddAsync(NewJob());

        var (reader, subscription) = _broker.Subscribe();
        using var _ = subscription;

        using (new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(await _backups.RunAsync(added.Id));

        var archive = Directory.GetFiles(DestDir, "*.zip").Single();
        using var zip = ZipFile.OpenRead(archive);
        var entries = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("world/level.dat", entries);
        Assert.DoesNotContain("world/locked.dat", entries);

        string? done = null;
        while (reader.TryRead(out var payload))
            if (payload.Event == "backup-run" && payload.Json.Contains("\"done\"")) done = payload.Json;
        Assert.NotNull(done);
        Assert.Contains("world/locked.dat", done);
    }

    [Fact]
    public async Task A_destination_the_panel_cannot_write_reports_a_plain_explanation()
    {
        // root bypasses permission bits, so this only means something as an ordinary user.
        if (OperatingSystem.IsWindows() || Environment.UserName == "root") return;

        SeedSource();
        Directory.CreateDirectory(DestDir);
        File.SetUnixFileMode(DestDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var added = await _backups.AddAsync(NewJob());
            var (reader, subscription) = _broker.Subscribe();
            using var _ = subscription;

            await _backups.RunAsync(added.Id);

            string? error = null;
            while (reader.TryRead(out var payload))
                if (payload.Event == "backup-run" && payload.Json.Contains("\"error\"")) error = payload.Json;
            Assert.NotNull(error);
            // The broker's JSON escapes apostrophes and quotes; read the decoded message.
            var message = System.Text.Json.JsonDocument.Parse(error).RootElement.GetProperty("message").GetString();
            Assert.Contains("can't write to", message);
            Assert.Contains($"\"{DestDir}\"", message);
            Assert.Contains(Environment.UserName, message);
        }
        finally
        {
            File.SetUnixFileMode(DestDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task session_lock_is_left_out_of_the_archive()
    {
        SeedSource();
        File.WriteAllText(Path.Combine(SourceDir, "world", "session.lock"), "lock");
        var added = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.RunAsync(added.Id));

        using var zip = ZipFile.OpenRead(Directory.GetFiles(DestDir, "*.zip").Single());
        Assert.DoesNotContain(zip.Entries, e => e.Name == "session.lock");
    }

    [Fact]
    public async Task Update_persists_server_and_retention()
    {
        var job = await _backups.AddAsync(NewJob());
        var updated = NewJob();
        updated.ServerId = Guid.NewGuid();
        updated.KeepLast = 5;

        await _backups.UpdateAsync(job.Id, updated);

        var stored = (await _backups.SnapshotAsync())[0];
        Assert.Equal(updated.ServerId, stored.ServerId);
        Assert.Equal(5, stored.KeepLast);
    }

    // ── Running a backup ──────────────────────────────────────────────────

    [Fact]
    public async Task Disabled_jobs_refuse_to_run()
    {
        SeedSource();
        var job = NewJob();
        job.IsEnabled = false;
        var added = await _backups.AddAsync(job);

        var ex = await Assert.ThrowsAsync<BackupService.BackupDisabledException>(
            () => _backups.RunAsync(added.Id));

        Assert.Contains("disabled", ex.Message);
        Assert.Empty(Directory.Exists(DestDir) ? Directory.GetFiles(DestDir, "*.zip") : []);
    }

    [Fact]
    public async Task Running_a_job_writes_an_archive_containing_every_source()
    {
        SeedSource();
        var job = await _backups.AddAsync(NewJob());

        Assert.True(await _backups.RunAsync(job.Id));
        await WaitForArchiveAsync();

        var archive = Directory.GetFiles(DestDir, "*.zip").Single();
        using var zip = ZipFile.OpenRead(archive);
        var entries = zip.Entries.Select(e => e.FullName).ToList();

        Assert.Contains("server.properties", entries);
        Assert.Contains("world/level.dat", entries);
        // Nested directories keep forward slashes regardless of host separator.
        Assert.Contains("world/region/r.0.0.mca", entries);
        Assert.DoesNotContain(entries, e => e.Contains('\\'));
    }

    [Fact]
    public async Task Sources_that_do_not_exist_are_skipped_rather_than_failing_the_run()
    {
        SeedSource();
        var job = NewJob();
        job.SourcePaths = [.. job.SourcePaths, Path.Combine(SourceDir, "does-not-exist")];
        var added = await _backups.AddAsync(job);

        Assert.True(await _backups.RunAsync(added.Id));
        await WaitForArchiveAsync();

        Assert.Single(Directory.GetFiles(DestDir, "*.zip"));
    }

    // ── Backups that would lose data ──────────────────────────────────────

    private async Task<BackupJob> AddJobAsync(string name, int? keepLast, params string[] sources)
        => await _backups.AddAsync(new BackupJob
        {
            Name = name, SourcePaths = [.. sources], DestinationPath = DestDir, KeepLast = keepLast,
            Compression = CompressionLevel.Fastest,
        });

    private string SeedWorld(string server, string content)
    {
        var world = Path.Combine(_root, server, "world");
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "level.dat"), content);
        return world;
    }

    [Fact]
    public async Task Retention_leaves_a_job_with_a_longer_name_alone()
    {
        SeedOldArchives("world_nether", 2);
        var job = await AddJobAsync("world", keepLast: 1, SeedWorld("a", "A"));

        await _backups.RunAsync(job.Id);

        Assert.Equal(2, Directory.GetFiles(DestDir, "world_nether_*.zip").Length);
        Assert.Single((await _backups.ListArchivesAsync(job.Id))!);
    }

    [Fact]
    public async Task An_archive_the_user_renamed_is_listed_but_never_deleted()
    {
        Directory.CreateDirectory(DestDir);
        File.WriteAllText(Path.Combine(DestDir, "world_before-update.zip"), "x");
        var job = await AddJobAsync("world", keepLast: 1, SeedWorld("a", "A"));

        await _backups.RunAsync(job.Id);

        Assert.Contains(await _backups.ListArchivesAsync(job.Id) ?? [], a => a.FileName == "world_before-update.zip");
    }

    [Fact]
    public async Task A_missing_world_fails_the_run_and_keeps_the_last_good_archive()
    {
        var world = SeedWorld("a", "A");
        var job = await AddJobAsync("world", keepLast: 1, world);
        await _backups.RunAsync(job.Id);
        var good = Assert.Single(Directory.GetFiles(DestDir));
        Directory.Move(world, world + "-moved");
        var (reader, subscription) = _broker.Subscribe();
        using var _ = subscription;

        await _backups.RunAsync(job.Id);

        Assert.Equal(good, Assert.Single(Directory.GetFiles(DestDir)));
        var phases = new List<string>();
        while (reader.TryRead(out var e)) if (e.Event == "backup-run") phases.Add(e.Json);
        Assert.Contains(phases, p => p.Contains("Nothing was backed up"));
    }

    [Fact]
    public async Task Old_archives_are_kept_while_one_source_is_missing()
    {
        SeedOldArchives("world", 2);
        var job = await AddJobAsync("world", keepLast: 1, SeedWorld("a", "A"), Path.Combine(_root, "gone"));

        await _backups.RunAsync(job.Id);

        Assert.Equal(3, Directory.GetFiles(DestDir, "*.zip").Length);
    }

    [Fact]
    public async Task Two_worlds_with_the_same_folder_name_both_come_back()
    {
        var job = await AddJobAsync("both", null, SeedWorld("survival", "S"), SeedWorld("creative", "C"));
        await _backups.RunAsync(job.Id);
        var archive = Assert.Single((await _backups.ListArchivesAsync(job.Id))!);
        var target = Path.Combine(_root, "restored");

        await _backups.RestoreAsync(job.Id, archive.FileName, target);

        Assert.Equal("S", File.ReadAllText(Path.Combine(target, "survival", "world", "level.dat")));
        Assert.Equal("C", File.ReadAllText(Path.Combine(target, "creative", "world", "level.dat")));
    }

    [Fact]
    public async Task Earlier_archives_inside_the_source_are_left_out()
    {
        SeedWorld("backups", "W"); // DestDir is _root/backups, which is also the source here
        SeedOldArchives("all", 2);
        var job = await AddJobAsync("all", null, DestDir);

        await _backups.RunAsync(job.Id);

        var newest = (await _backups.ListArchivesAsync(job.Id))![0].FileName;
        using var zip = ZipFile.OpenRead(Path.Combine(DestDir, newest));
        Assert.Equal("backups/world/level.dat", Assert.Single(zip.Entries).FullName);
    }

    [Fact]
    public async Task Settings_changed_at_the_same_moment_are_all_saved()
    {
        var settings = new SettingsHolder(DataDir);

        await Task.WhenAll(Enumerable.Range(0, 40).Select(_ => Task.Run(
            () => settings.UpdateAsync(s => s.MaxConsoleLines++))));

        Assert.Equal(2040, new SettingsHolder(DataDir).Current.MaxConsoleLines);
    }

    // ── Listing archives ──────────────────────────────────────────────────

    [Fact]
    public async Task Listing_archives_returns_null_for_an_unknown_job_and_empty_before_any_run()
    {
        Assert.Null(await _backups.ListArchivesAsync(Guid.NewGuid()));

        var job = await _backups.AddAsync(NewJob());
        Assert.Empty((await _backups.ListArchivesAsync(job.Id))!);
    }

    [Fact]
    public async Task Listing_archives_reports_name_and_size()
    {
        SeedSource();
        var job = await _backups.AddAsync(NewJob());
        await _backups.RunAsync(job.Id);
        await WaitForArchiveAsync();

        var archives = (await _backups.ListArchivesAsync(job.Id))!;

        Assert.Single(archives);
        Assert.StartsWith("World_", archives[0].FileName);
        Assert.EndsWith(".zip", archives[0].FileName);
        Assert.True(archives[0].SizeBytes > 0);
    }

    // ── Restore ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Restore_puts_the_files_back()
    {
        SeedSource();
        var job = await _backups.AddAsync(NewJob());
        await _backups.RunAsync(job.Id);
        await WaitForArchiveAsync();

        // Lose the world, then restore it.
        Directory.Delete(Path.Combine(SourceDir, "world"), recursive: true);
        Assert.False(File.Exists(Path.Combine(SourceDir, "world", "level.dat")));

        var archive = (await _backups.ListArchivesAsync(job.Id))![0].FileName;
        await _backups.RestoreAsync(job.Id, archive, SourceDir);

        Assert.Equal("level", File.ReadAllText(Path.Combine(SourceDir, "world", "level.dat")));
        Assert.Equal("region", File.ReadAllText(Path.Combine(SourceDir, "world", "region", "r.0.0.mca")));
    }

    [Fact]
    public async Task Restore_overwrites_matching_files_but_leaves_others_alone()
    {
        SeedSource();
        var job = await _backups.AddAsync(NewJob());
        await _backups.RunAsync(job.Id);
        await WaitForArchiveAsync();

        File.WriteAllText(Path.Combine(SourceDir, "world", "level.dat"), "modified");
        File.WriteAllText(Path.Combine(SourceDir, "world", "unrelated.txt"), "keep me");

        var archive = (await _backups.ListArchivesAsync(job.Id))![0].FileName;
        await _backups.RestoreAsync(job.Id, archive, SourceDir);

        Assert.Equal("level", File.ReadAllText(Path.Combine(SourceDir, "world", "level.dat")));
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(SourceDir, "world", "unrelated.txt")));
    }

    [Theory]
    [InlineData("../escape.zip")]
    [InlineData("sub/escape.zip")]
    [InlineData("sub\\escape.zip")]
    public async Task Restore_rejects_archive_names_that_try_to_leave_the_job_folder(string name)
    {
        var job = await _backups.AddAsync(NewJob());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _backups.RestoreAsync(job.Id, name, SourceDir));

        Assert.Contains("Invalid archive name", ex.Message);
    }

    [Fact]
    public async Task Restore_reports_a_missing_archive_clearly()
    {
        var job = await _backups.AddAsync(NewJob());

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _backups.RestoreAsync(job.Id, "nope.zip", SourceDir));

        Assert.Contains("was not found", ex.Message);
    }

    [Fact]
    public void Extract_refuses_an_entry_that_would_escape_the_target_directory()
    {
        // Zip slip: an entry named ../../pwned lands outside the target when a
        // naive extractor joins it to the destination path.
        var malicious = Path.Combine(_root, "malicious.zip");
        using (var zip = ZipFile.Open(malicious, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("../../pwned.txt");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("owned");
        }

        var target = Path.Combine(_root, "extract-here");

        var ex = Assert.Throws<InvalidOperationException>(
            () => new WorldRestore(malicious, target, new RestoreLeftovers(DataDir, NullLogger.Instance)));

        Assert.Contains("outside the target directory", ex.Message);
        Assert.False(File.Exists(Path.Combine(_root, "pwned.txt")));
        Assert.False(File.Exists(Path.GetFullPath(Path.Combine(_root, "..", "pwned.txt"))));
    }

    /// <summary>RunAsync reports completion over the broker, not by awaiting.</summary>
    private async Task WaitForArchiveAsync(int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (Directory.Exists(DestDir) && Directory.GetFiles(DestDir, "*.zip").Length > 0)
            {
                await Task.Delay(60); // let the handle close before reading
                return;
            }
            await Task.Delay(25);
        }

        throw new TimeoutException($"No archive appeared in {DestDir}.");
    }
}
