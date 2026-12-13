using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public sealed class PolarionConflictCleanupTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_EstaCleanup_" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_base, "shared");
    private string Backup => Path.Combine(_base, "backup");
    private DataPaths Paths => new(Root);
    private string Dir => Path.Combine(Paths.PolarionSnapshotDir, "TICKET_Tickets");
    private static readonly DateTimeOffset Updated = new(2026, 10, 1, 9, 0, 0, TimeSpan.Zero);

    public PolarionConflictCleanupTests() => Directory.CreateDirectory(Dir);

    private string Write(string name, string id, DateTimeOffset? updated)
    {
        var path = Path.Combine(Dir, name);
        JsonIo.WriteAtomic(path, new PolarionTicketSnapshot { ProjectId = "TICKET_Tickets", Id = id, Updated = updated });
        return path;
    }

    private string RootFile(string name)
    {
        var path = Path.Combine(Paths.PolarionSnapshotDir, name);
        File.WriteAllText(path, "{}");
        return path;
    }

    [Fact]
    public void PreviewSelectsOnlySafeConflictCopiesAndChangesNothing()
    {
        var original = Write("TICKET-1.json", "TICKET-1", Updated);
        var same = Write("TICKET-1-DESKTOP-AB12.json", "TICKET-1", Updated);
        var older = Write("TICKET-1-PCTRE-2.json", "TICKET-1", Updated.AddDays(-1));
        Write("TICKET-1-NEWER.json", "TICKET-1", Updated.AddDays(1));
        Write("TICKET-2-PC.json", "TICKET-2", Updated);                    // no original
        File.WriteAllText(Path.Combine(Dir, "TICKET-3.json"), "{ broken");
        Write("TICKET-3-PC.json", "TICKET-3", Updated);                    // unreadable original
        Write("TICKET-4.json", "TICKET-4", Updated);
        File.WriteAllText(Path.Combine(Dir, "TICKET-4-PC.json"), "{");   // unreadable copy
        Write("TICKET-4-OTHER.json", "TICKET-9", Updated);                 // not the same ticket
        RootFile("sync-schedule.json");
        var schedule = RootFile("sync-schedule-PCDUE-12.json");
        var before = Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Length;

        var plan = PolarionConflictCleanupService.Analyze(Paths);

        Assert.Equal(new[] { same, older, schedule }.Order(), plan.Files.Order());
        Assert.Equal(5, plan.Skipped);
        Assert.Equal(before, Directory.GetFiles(Root, "*", SearchOption.AllDirectories).Length);
        Assert.True(File.Exists(original));
    }

    [Fact]
    public void ApplyMovesTheCopiesToTheLocalBackup()
    {
        var original = Write("TICKET-1.json", "TICKET-1", Updated);
        var copy = Write("TICKET-1-PC.json", "TICKET-1", Updated);
        var bytes = File.ReadAllBytes(copy);

        var result = PolarionConflictCleanupService.Apply(Paths, PolarionConflictCleanupService.Analyze(Paths), Backup);

        Assert.Equal((1, 0), (result.Moved, result.Errors));
        Assert.False(File.Exists(copy));
        Assert.True(File.Exists(original));
        Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(Backup, "ticketing-snapshots", "TICKET_Tickets", "TICKET-1-PC.json")));
    }

    [Fact]
    public void ApplyNeverMovesMoreThanPreviewedAndRechecksTheRules()
    {
        Write("TICKET-1.json", "TICKET-1", Updated);
        var previewed = Write("TICKET-1-PC.json", "TICKET-1", Updated);
        var plan = PolarionConflictCleanupService.Analyze(Paths);
        var arrivedLater = Write("TICKET-1-PC2.json", "TICKET-1", Updated);
        Write("TICKET-1-PC.json", "TICKET-1", Updated.AddDays(2));         // became newer meanwhile

        Assert.Equal(0, PolarionConflictCleanupService.Apply(Paths, plan, Backup).Moved);
        Assert.True(File.Exists(previewed));
        Assert.True(File.Exists(arrivedLater));
    }

    [Fact]
    public void ApplyRefusesABackupInsideTheSharedFolder()
    {
        Write("TICKET-1.json", "TICKET-1", Updated);
        var copy = Write("TICKET-1-PC.json", "TICKET-1", Updated);
        var plan = PolarionConflictCleanupService.Analyze(Paths);
        Assert.Throws<ArgumentException>(() =>
            PolarionConflictCleanupService.Apply(Paths, plan, Path.Combine(Root, "backup")));
        Assert.True(File.Exists(copy));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true); } catch { }
    }
}
