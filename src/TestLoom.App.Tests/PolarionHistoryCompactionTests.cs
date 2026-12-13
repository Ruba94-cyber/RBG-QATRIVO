using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

public sealed class PolarionHistoryCompactionTests : IDisposable
{
    private const string Project = "TICKET_Tickets";
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_EstaCompact_" + Guid.NewGuid().ToString("N"));
    private string Root => Path.Combine(_base, "shared");
    private string Backup => Path.Combine(_base, "backup");
    private DataPaths Paths => new(Root);
    private static readonly DateTimeOffset T0 = DateTimeOffset.UtcNow.AddDays(-2);

    public PolarionHistoryCompactionTests() => Directory.CreateDirectory(Root);

    private PolarionStatusHistoryService Store(string device) => new(Paths, device);

    private static PolarionTicketSnapshot Snap(string id, string status, int minutes) => new()
    {
        ProjectId = Project, Id = id, Status = status, Updated = T0.AddMinutes(minutes),
        RetrievedAtUtc = T0.AddMinutes(minutes).AddSeconds(5)
    };

    private string DeviceDir(string device) => Path.Combine(Paths.PolarionHistoryDir, Project, device);
    private string Legacy(string device, string id) => Path.Combine(DeviceDir(device), id + ".json");

    /// <summary>A per-ticket file as written by the previous versions.</summary>
    private void WriteLegacy(string device, string id, params (string Status, int Minutes)[] states)
    {
        var history = new PolarionStatusHistoryService.History
        {
            ProjectId = Project, TicketId = id, DeviceId = device,
            PolarionCreatedUtc = T0.AddDays(-30),
            LastObservedUtc = T0.AddMinutes(states[^1].Minutes),
            LastPolarionUpdatedUtc = T0.AddMinutes(states[^1].Minutes),
            Observations = states.Select(s => new PolarionStatusHistoryService.Observation
            {
                Status = s.Status, FirstSeenUtc = T0.AddMinutes(s.Minutes), PolarionUpdatedUtc = T0.AddMinutes(s.Minutes)
            }).ToList()
        };
        Directory.CreateDirectory(DeviceDir(device));
        JsonIo.WriteAtomic(Legacy(device, id), history);
    }

    private string[] Statuses(string id) => Store("reader").ReadMerged(Project, id)!.Observations
        .Select(o => o.Status).ToArray();

    [Fact]
    public void ManyTicketsAreStoredInFarFewerFiles()
    {
        var store = Store("deviceA");
        for (var i = 1; i <= 100; i++) store.Observe(Snap("TICKET-" + i, "testing", 1));
        Assert.True(Directory.GetFiles(DeviceDir("deviceA")).Length <= 16);
        for (var i = 1; i <= 100; i++) Assert.Equal(["testing"], Statuses("TICKET-" + i));
    }

    [Fact]
    public void ObservingATicketWithALegacyFileKeepsItsObservationsAndRevisionBarrier()
    {
        WriteLegacy("deviceA", "TICKET-1", ("assigned", 1), ("testing", 2));
        Store("deviceA").Observe(Snap("TICKET-1", "closed", 3));
        Assert.Equal(["assigned", "testing", "closed"], Statuses("TICKET-1"));
        File.Delete(Legacy("deviceA", "TICKET-1")); // the compacted entry alone is complete
        Assert.Equal(["assigned", "testing", "closed"], Statuses("TICKET-1"));
        Store("deviceA").Observe(Snap("TICKET-1", "assigned", 2)); // stale replica
        Assert.Equal(["assigned", "testing", "closed"], Statuses("TICKET-1"));
    }

    [Fact]
    public void CompactionMovesOwnLegacyFilesToTheBackupWithoutLosingObservations()
    {
        for (var i = 1; i <= 40; i++) WriteLegacy("deviceA", "TICKET-" + i, ("assigned", 1), ("testing", 2));
        WriteLegacy("deviceB", "TICKET-1", ("closed", 3));
        var original = File.ReadAllBytes(Legacy("deviceA", "TICKET-7"));

        var result = Store("deviceA").CompactLegacyFiles(Backup);

        Assert.Equal((40, 0), (result.Compacted, result.Skipped));
        Assert.True(Directory.GetFiles(DeviceDir("deviceA")).Length <= 16);
        Assert.False(File.Exists(Legacy("deviceA", "TICKET-7")));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(Backup, "ticketing-history", Project, "deviceA", "TICKET-7.json")));
        Assert.True(File.Exists(Legacy("deviceB", "TICKET-1"))); // each PC compacts only its own folder
        Assert.Equal(["assigned", "testing", "closed"], Statuses("TICKET-1"));
        Assert.Equal(["assigned", "testing"], Statuses("TICKET-40"));
        Assert.Equal(T0.AddDays(-30), Store("reader").ReadMerged(Project, "TICKET-40")!.PolarionCreatedUtc);
        Assert.Equal(0, Store("deviceA").CompactLegacyFiles(Backup).Compacted);
    }

    [Fact]
    public void CompactionRepeatedAfterAnInterruptionDoesNotDuplicateObservations()
    {
        WriteLegacy("deviceA", "TICKET-1", ("assigned", 1), ("testing", 2), ("assigned", 3));
        var legacy = File.ReadAllBytes(Legacy("deviceA", "TICKET-1"));
        Store("deviceA").CompactLegacyFiles(Backup);
        File.WriteAllBytes(Legacy("deviceA", "TICKET-1"), legacy); // written to the shard but not yet moved

        Assert.Equal(1, Store("deviceA").CompactLegacyFiles(Backup).Compacted);

        Assert.Equal(["assigned", "testing", "assigned"], Statuses("TICKET-1"));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(Backup, "ticketing-history", Project, "deviceA")).Length);
    }

    [Fact]
    public void CompactionLeavesUnreadableAndForeignFilesWhereTheyAre()
    {
        WriteLegacy("deviceA", "TICKET-1", ("assigned", 1));
        File.WriteAllText(Legacy("deviceA", "TICKET-2"), "{\"ProjectId\":\"TICKET_Tick"); // partial download
        File.Copy(Legacy("deviceA", "TICKET-1"), Legacy("deviceA", "TICKET-3"));          // identity mismatch
        File.WriteAllText(Legacy("deviceA", "TICKET-1-PC-2"), "conflict copy");

        var result = Store("deviceA").CompactLegacyFiles(Backup);

        Assert.Equal((1, 2), (result.Compacted, result.Skipped));
        Assert.True(File.Exists(Legacy("deviceA", "TICKET-2")));
        Assert.True(File.Exists(Legacy("deviceA", "TICKET-3")));
        Assert.True(File.Exists(Legacy("deviceA", "TICKET-1-PC-2")));
    }

    [Fact]
    public void ACorruptCompactedFileIsNeverOverwrittenAndItsLegacyFilesStay()
    {
        var store = Store("deviceA");
        store.Observe(Snap("TICKET-1", "assigned", 1));
        var shard = Assert.Single(Directory.GetFiles(DeviceDir("deviceA")));
        File.WriteAllText(shard, "{ broken");
        WriteLegacy("deviceA", "TICKET-1", ("assigned", 1));

        Assert.Throws<InvalidDataException>(() => store.Observe(Snap("TICKET-1", "closed", 5)));
        var result = store.CompactLegacyFiles(Backup);

        Assert.Equal((0, 1), (result.Compacted, result.Skipped));
        Assert.Equal("{ broken", File.ReadAllText(shard));
        Assert.True(File.Exists(Legacy("deviceA", "TICKET-1")));
        Assert.Throws<InvalidDataException>(() => store.ReadMerged(Project, "TICKET-1"));
    }

    [Fact]
    public void CompactionRefusesABackupInsideTheSharedFolder()
    {
        WriteLegacy("deviceA", "TICKET-1", ("assigned", 1));
        Assert.Throws<ArgumentException>(() => Store("deviceA").CompactLegacyFiles(Path.Combine(Root, "old")));
        Assert.True(File.Exists(Legacy("deviceA", "TICKET-1")));
    }

    [Fact]
    public void AutomaticStorageMaintenanceCompactsThisPcsHistory()
    {
        var device = DeviceIdentityService.GetOrCreate();
        WriteLegacy(device, "TICKET-1", ("assigned", 1));
        var local = Path.Combine(_base, "workspace");

        var result = StorageMaintenanceService.Run(Paths, new LockService("test"), new NotificaRepository(Paths),
            DateTime.Now, local, vacuumLocalSqlite: false);

        Assert.Equal(0, result.Errori);
        Assert.False(File.Exists(Legacy(device, "TICKET-1")));
        Assert.Single(Directory.GetFiles(local, "TICKET-1.json", SearchOption.AllDirectories));
        Assert.Equal(["assigned"], Statuses("TICKET-1"));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_base)) Directory.Delete(_base, recursive: true); } catch { }
    }
}
