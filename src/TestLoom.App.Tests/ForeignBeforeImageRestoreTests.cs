using System.Text.Json;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// D4: se il proprietario non torna, un altro PC ripristina lo stato PRECEDENTE di uno stato misto usando le before-image pubblicate nel marker,
/// solo se gli hash provano che nessuno ha toccato i file dopo la transazione. Mai sovrascrittura di contenuti con hash diverso dall'atteso.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class ForeignBeforeImageRestoreTests
{
    private static string Hash(byte[] b) => WorkflowTransactionVisibilityService.Hash(b);

    private static (Guid Id, byte[] TcBefore, byte[] NcBefore) TornPair(ChaosEnv env, string phase = "afterCapture2")
    {
        env.SeedForeignLedger();
        var tcBefore = File.ReadAllBytes(env.TcPath(0)); var ncBefore = File.ReadAllBytes(env.NcPath(0));
        var id = ChaosCrashTests.Fabricate(env, phase);
        env.MakeOwnerForeign(id, 30);
        return (id, tcBefore, ncBefore);
    }

    [Fact]
    public void Marker_CarriesVerifiableBeforeImages_ForExistingFiles()
    {
        using var env = new ChaosEnv(21, 1);
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        var marker = env.ReadMarker(id);
        Assert.Equal(2, marker.SchemaVersion);
        Assert.NotNull(marker.Entries);
        Assert.All(marker.Entries!, e =>
        {
            Assert.True(e.Existed);
            Assert.False(string.IsNullOrEmpty(e.BeforeImageBase64));
            Assert.Equal(e.BeforeSha256, Hash(Convert.FromBase64String(e.BeforeImageBase64!)), ignoreCase: true);
        });
    }

    [Fact]
    public void MixedState_IsRestoredOnlyAfterTheObservationWindow_AndTheReplacedContentIsKept()
    {
        using var env = new ChaosEnv(22, 1);
        var (id, tcBefore, ncBefore) = TornPair(env);
        var tcTorn = File.ReadAllBytes(env.TcPath(0));
        Assert.NotEqual(tcBefore, tcTorn);

        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(11);                                   // oltre la grazia ordinaria (10 min) ma non oltre quella di ripristino (60)
        Assert.True(env.GuardBlocks(out _), "il ripristino sovrascrive file: finestra di osservazione piu' lunga");
        Assert.Equal(tcTorn, File.ReadAllBytes(env.TcPath(0)));

        env.DriveGuardUntilClear(125);
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
        Assert.Equal(ncBefore, File.ReadAllBytes(env.NcPath(0)));
        var kept = Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions", $"{id:N}.restored"));
        Assert.Contains(kept, f => File.ReadAllBytes(f).SequenceEqual(tcTorn));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void FileModifiedByAnotherPcAfterTheTransaction_IsNeverOverwritten()
    {
        using var env = new ChaosEnv(23, 1);
        var (id, _, _) = TornPair(env);
        var altrui = System.Text.Encoding.UTF8.GetBytes("{ \"lavoro\": \"di un altro PC\" }");
        File.WriteAllBytes(env.TcPath(0), altrui);

        var marker = env.ReadMarker(id);
        var r = ForeignTransactionResolver.TryRestoreBeforeImages(env.Paths, marker, () => true);
        Assert.False(r.Restored);
        Assert.False(r.Attempted);
        Assert.Equal(altrui, File.ReadAllBytes(env.TcPath(0)));

        env.DriveGuardUntilClear(125);                            // sblocco come prima (quarantena senza ripristino)
        Assert.Equal(altrui, File.ReadAllBytes(env.TcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void MarkerWithoutBeforeImage_KeepsTheExistingBehavior_QuarantineWithoutRestore()
    {
        using var env = new ChaosEnv(24, 1);
        var (id, _, _) = TornPair(env);
        var marker = env.ReadMarker(id);
        foreach (var e in marker.Entries!) e.BeforeImageBase64 = null;     // marker schema 2 di una versione precedente
        env.WriteMarker(marker);
        var torn = File.ReadAllBytes(env.TcPath(0));

        var minutes = env.DriveGuardUntilClear(125);
        Assert.InRange(minutes, 0, 15);                                    // grazia ordinaria, non quella lunga
        Assert.Equal(torn, File.ReadAllBytes(env.TcPath(0)));
        Assert.Single(Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));
    }

    [Fact]
    public void TamperedBeforeImage_IsRejectedByHash()
    {
        using var env = new ChaosEnv(25, 1);
        var (id, _, _) = TornPair(env);
        var marker = env.ReadMarker(id);
        var e = Voce(marker, env.TcPath(0)); // il file gia' scritto, quello da ripristinare
        e.BeforeImageBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{}"));
        var torn = File.ReadAllBytes(env.TcPath(0));
        var r = ForeignTransactionResolver.TryRestoreBeforeImages(env.Paths, marker, () => true);
        Assert.False(r.Restored);
        Assert.Equal(torn, File.ReadAllBytes(env.TcPath(0)));
    }

    /// <summary>Il file dichiarato in anticipo e mai scritto e' gia' alla versione precedente: la sua copia, anche alterata, non va mai scritta.</summary>
    [Fact]
    public void TamperedBeforeImage_DelFileMaiScritto_NonFinisceNeiDati()
    {
        using var env = new ChaosEnv(27, 1);
        var (id, _, _) = TornPair(env);
        var marker = env.ReadMarker(id);
        Voce(marker, env.NcPath(0)).BeforeImageBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{}"));
        var nc = File.ReadAllBytes(env.NcPath(0));
        ForeignTransactionResolver.TryRestoreBeforeImages(env.Paths, marker, () => true);
        Assert.Equal(nc, File.ReadAllBytes(env.NcPath(0)));
    }

    private static WorkflowTransactionMarkerEntry Voce(WorkflowTransactionMarker marker, string path) =>
        marker.Entries!.Single(x => x.RelativePath.EndsWith(Path.GetFileName(path), StringComparison.OrdinalIgnoreCase));

    [Fact]
    public void ReceiptPresent_MeansCommitted_NothingIsRestored()
    {
        using var env = new ChaosEnv(26, 1);
        var (id, _, _) = TornPair(env);
        var torn = File.ReadAllBytes(env.TcPath(0));
        var receipt = new WorkflowTransactionCommitReceipt
        {
            Id = id, StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = ChaosEnv.Foreign, Device = "FEDERICO", Description = "d",
            Entries = [new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(env.Root, env.TcPath(0)), FinalSha256 = Hash(torn)
            }]
        };
        File.AppendAllText(Path.Combine(env.LedgerDir(ChaosEnv.Foreign), "current.ndjson"), JsonSerializer.Serialize(receipt, JsonIo.CompactOptions) + "\n");
        env.DriveGuardUntilClear(125);
        Assert.Equal(torn, File.ReadAllBytes(env.TcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void OwnerReturningAfterThePeerRestored_IsIdempotent_AndNotBlocked()
    {
        using var env = new ChaosEnv(27, 1);
        env.SeedForeignLedger();
        var id = ChaosCrashTests.Fabricate(env, "afterCapture2");
        var saved = Directory.GetDirectories(env.LocalTxDir, "tx-*").Single();
        var files = Directory.GetFiles(saved).ToDictionary(Path.GetFileName, File.ReadAllBytes);
        var name = Path.GetFileName(saved);
        env.MakeOwnerForeign(id, 30);
        env.DriveGuardUntilClear(125);                            // un altro PC ripristina e chiude il marker
        var restored = (Tc: File.ReadAllBytes(env.TcPath(0)), Nc: File.ReadAllBytes(env.NcPath(0)));

        var dir = Path.Combine(env.LocalTxDir, name); Directory.CreateDirectory(dir);   // il proprietario torna con le sue before-image
        foreach (var (n, b) in files) File.WriteAllBytes(Path.Combine(dir, n!), b);
        env.AdvanceMinutes(60 * 24);
        WorkflowTransactionService.RecoverPending(env.Paths);

        Assert.Equal(restored.Tc, File.ReadAllBytes(env.TcPath(0)));
        Assert.Equal(restored.Nc, File.ReadAllBytes(env.NcPath(0)));
        env.AssertIntegrity("proprietario dopo il ripristino di un altro PC");
        Assert.True(env.PairSave(0, "owner-ok", env.ReadTc(0)!.RevisioneDati).Committed);
    }
}
