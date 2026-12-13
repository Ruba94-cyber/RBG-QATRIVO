using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public sealed class PolarionSharedWriteReductionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_EstaWrites_" + Guid.NewGuid().ToString("N"));
    public PolarionSharedWriteReductionTests() => Directory.CreateDirectory(_root);
    private DataPaths Paths => new(_root);
    private string SharedFile => Path.Combine(Paths.PolarionSnapshotDir, "TICKET_Tickets", "TICKET-123.json");

    private static PolarionTicketSnapshot Snap(DateTimeOffset retrieved, string status = "testing") => new()
    {
        ProjectId = "TICKET_Tickets", Id = "TICKET-123", Status = status,
        Updated = status == "testing"
            ? new DateTimeOffset(2026, 10, 1, 9, 0, 0, TimeSpan.Zero)
            : new DateTimeOffset(2026, 10, 2, 9, 0, 0, TimeSpan.Zero),
        RetrievedAtUtc = retrieved, Comments = [new PolarionCommentSnapshot { Id = "c1", Text = "x" }]
    };

    [Fact]
    public void UnchangedContentIsNotRewrittenButThisPcSeesTheFreshRetrievalTime()
    {
        var store = new PolarionSnapshotStore(Paths);
        var first = DateTimeOffset.UtcNow.AddHours(-2);
        Assert.True(store.SaveIfNewer(Snap(first)));
        var bytes = File.ReadAllBytes(SharedFile);

        var second = first.AddMinutes(15);
        Assert.True(store.SaveIfNewer(Snap(second))); // accepted, even if nothing is written to the share

        Assert.Equal(bytes, File.ReadAllBytes(SharedFile));
        Assert.Equal(second, new PolarionSnapshotStore(Paths).Load("TICKET_Tickets", "TICKET-123")!.RetrievedAtUtc);
        Assert.False(store.SaveIfNewer(Snap(first.AddMinutes(5))));
    }

    [Fact]
    public void UnchangedContentIsRewrittenOnceTheSharedCopyIsOlderThanTheWindow()
    {
        var store = new PolarionSnapshotStore(Paths);
        var first = DateTimeOffset.UtcNow.AddHours(-20);
        store.SaveIfNewer(Snap(first));
        var later = first + TimeSpan.FromHours(13);
        store.SaveIfNewer(Snap(later));
        Assert.Equal(later, JsonIo.TryRead<PolarionTicketSnapshot>(SharedFile, out _)!.RetrievedAtUtc);
        // Other PCs read only the shared copy: the obsolete badge (24 h) must stay reachable.
        Assert.True(PolarionSnapshotStore.SharedFreshnessWindow <= TimeSpan.FromHours(12));
    }

    [Fact]
    public void ChangedContentIsRewrittenImmediately()
    {
        var store = new PolarionSnapshotStore(Paths);
        var first = DateTimeOffset.UtcNow.AddHours(-2);
        store.SaveIfNewer(Snap(first));
        store.SaveIfNewer(Snap(first.AddMinutes(15), "closed"));
        var shared = JsonIo.TryRead<PolarionTicketSnapshot>(SharedFile, out _)!;
        Assert.Equal("closed", shared.Status);
        Assert.Equal(first.AddMinutes(15), shared.RetrievedAtUtc);
    }

    [Fact]
    public void LocalFreshnessIsIgnoredWhenAnotherPcReplacedTheSharedContent()
    {
        var store = new PolarionSnapshotStore(Paths);
        var first = DateTimeOffset.UtcNow.AddHours(-2);
        store.SaveIfNewer(Snap(first));
        store.SaveIfNewer(Snap(first.AddMinutes(30))); // local freshness only
        JsonIo.WriteAtomic(SharedFile, Snap(first.AddMinutes(10), "closed")); // arrives through sync
        var loaded = store.Load("TICKET_Tickets", "TICKET-123")!;
        Assert.Equal("closed", loaded.Status);
        Assert.Equal(first.AddMinutes(10), loaded.RetrievedAtUtc);
    }

    [Fact]
    public void ScheduleThatIsNotDueDoesNotTouchTheSharedFolder()
    {
        var coordinator = new PolarionSyncCoordinator(Paths);
        var now = DateTimeOffset.UtcNow;
        using (var lease = coordinator.TryBegin(TimeSpan.FromMinutes(15), now)) Assert.NotNull(lease);
        var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Directory.SetLastWriteTimeUtc(Paths.PolarionSnapshotDir, stamp);

        Assert.Null(coordinator.TryBegin(TimeSpan.FromMinutes(15), now.AddMinutes(1)));

        // No lock file created and deleted: every PC polls once a minute.
        Assert.Equal(stamp, Directory.GetLastWriteTimeUtc(Paths.PolarionSnapshotDir));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); } catch { }
    }
}
