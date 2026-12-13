using System.Text.Json;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Marker con operatore/macchina, avvisi non bloccanti per gli altri PC, nota di incidente per il proprietario.</summary>
[Collection("SharedGuardStatics")]
public sealed class IncidentNoticeTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "TestLoom_Incident_" + Guid.NewGuid().ToString("N"));
    private readonly string _root;
    private readonly string _local;
    private readonly DataPaths _paths;
    private readonly List<StorageHealthService> _servizi = new();
    private readonly string _own = DeviceIdentityService.GetOrCreate();

    public IncidentNoticeTests()
    {
        _root = Path.Combine(_base, "shared"); _local = Path.Combine(_base, "local");
        Directory.CreateDirectory(_root); Directory.CreateDirectory(_local);
        _paths = new DataPaths(_root);
        _paths.EnsureStructure();
        SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();
        File.WriteAllText(_paths.VersionManifestFile, "{}");
    }

    public void Dispose()
    {
        foreach (var s in _servizi) s.Dispose();
        WorkflowTransactionService.OperatorNameProvider = null;
        try { Directory.Delete(_base, true); } catch { }
    }

    private StorageHealthService Crea()
    {
        var s = new StorageHealthService(() => new StorageHealthSource(_root), new StorageHealthOptions { LocalBaseDirectory = _local, CatalogRefresh = TimeSpan.Zero });
        _servizi.Add(s);
        return s;
    }

    private string MarkerPath(Guid id) => Path.Combine(_root, "_ditm", "transactions", $"{id:N}.pending.json");

    private Guid ScriviMarker(string deviceId, string? op, string machine, bool lease = true, bool v2 = true)
    {
        var id = Guid.NewGuid();
        var m = new WorkflowTransactionMarker
        {
            Id = id, DeviceId = deviceId, Device = machine, MachineName = machine, OperatorName = op, Description = "salvataggio",
            StartedUtc = DateTime.UtcNow.AddHours(-1), SchemaVersion = v2 ? 2 : 0, Phase = v2 ? "Active" : null, Entries = v2 ? new() : null,
            HeartbeatUtc = lease ? DateTime.UtcNow.AddMinutes(-30) : null, LeaseSeconds = lease ? 60 : null,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(id))!);
        File.WriteAllBytes(MarkerPath(id), JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));
        return id;
    }

    [Fact]
    public void MarkerReale_PortaOperatoreEMacchina_QuandoDisponibile()
    {
        WorkflowTransactionService.OperatorNameProvider = () => "Mario Rossi";
        using var tx = WorkflowTransactionService.Begin(_paths, "prova");
        // Il marker si pubblica alla prima mutazione.
        JsonIo.WriteAtomic(_paths.NonConformitaFile("NC-INC-1"), new TestLoom.App.Models.NonConformita { Uid = Guid.NewGuid(), Id = "NC-INC-1" });
        var file = Directory.GetFiles(Path.Combine(_root, "_ditm", "transactions"), "*.pending.json").Single();
        var m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(File.ReadAllBytes(file), JsonIo.Options)!;
        Assert.Equal("Mario Rossi", m.OperatorName);
        Assert.Equal(Environment.MachineName, m.MachineName);
        Assert.Equal(2, m.SchemaVersion);
    }

    [Fact]
    public void MarkerReale_SenzaOperatore_CampoNull()
    {
        WorkflowTransactionService.OperatorNameProvider = null;
        using var tx = WorkflowTransactionService.Begin(_paths, "prova");
        // Il marker si pubblica alla prima mutazione.
        JsonIo.WriteAtomic(_paths.NonConformitaFile("NC-INC-1"), new TestLoom.App.Models.NonConformita { Uid = Guid.NewGuid(), Id = "NC-INC-1" });
        var file = Directory.GetFiles(Path.Combine(_root, "_ditm", "transactions"), "*.pending.json").Single();
        Assert.Null(JsonSerializer.Deserialize<WorkflowTransactionMarker>(File.ReadAllBytes(file), JsonIo.Options)!.OperatorName);
    }

    [Fact]
    public async Task AltroPc_MarkerLegacyInAttesa_AvvisoNonBloccanteConOperatoreMacchinaEAttesa()
    {
        ScriviMarker("pc-altro", "Federico", "FEDERICO-PC", lease: false, v2: false);
        var snap = await Crea().RunAsync("test");
        var a = Assert.Single(snap.Abandoned);
        Assert.False(a.Resolved);
        Assert.Equal("Federico", a.Operator);
        Assert.Equal("FEDERICO-PC", a.Machine);
        Assert.True(a.RemainingMinutes >= 1);
        var testo = StorageHealthText.AbandonedText(a);
        Assert.Contains("Federico", testo); Assert.Contains("FEDERICO-PC", testo); Assert.Contains("da solo", testo);
        Assert.DoesNotContain("bloccat", testo);
    }

    [Fact]
    public async Task AltroPc_MarkerOrfanoRisolto_AvvisoRisoltoENotaPerIlProprietario()
    {
        // CONTRATTO NUOVO (hotfix): AbortedProven non si risolve alla prima osservazione; il marker deve restare immutato per GraziaConProva (3 min, monotono).
        var clock = new TestMonotonicClock(); SharedWorkflowTransactionGuard.Osservatore = clock.CreateTracker();
        var id = ScriviMarker("pc-altro", "Federico", "FEDERICO-PC");
        await Crea().RunAsync("osserva");
        clock.Advance(TimeSpan.FromMinutes(4));
        await Crea().RunAsync("test");   // risolve: quarantena + nota

        var nota = Path.Combine(_root, "_ditm", "incident-notices", "pc-altro", $"{id:N}.json");
        Assert.True(File.Exists(nota));
        var n = JsonSerializer.Deserialize<IncidentNoticeFile>(File.ReadAllBytes(nota), JsonIo.Options)!;
        Assert.Equal("Federico", n.OperatorName);
        Assert.Equal("FEDERICO-PC", n.MachineName);
        Assert.Equal("AbortedProven", n.Outcome);
        Assert.Contains("DoNotShutDown", n.RecommendedSteps);

        var snap = await Crea().RunAsync("test2");
        var r = Assert.Single(snap.Abandoned);
        Assert.True(r.Resolved);
        Assert.Contains("nessun dato perso", StorageHealthText.AbandonedText(r), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Proprietario_VedeLaNota_LaMarcaLettaInLocale_SenzaToccareIlCondiviso()
    {
        // CONTRATTO NUOVO (hotfix): AbortedProven non si risolve alla prima osservazione; il marker deve restare immutato per GraziaConProva (3 min, monotono).
        var clock = new TestMonotonicClock(); SharedWorkflowTransactionGuard.Osservatore = clock.CreateTracker();
        var id = ScriviMarker(_own, "Io", Environment.MachineName);
        var s = Crea();
        await s.RunAsync("osserva");
        clock.Advance(TimeSpan.FromMinutes(4));
        var snap = await s.RunAsync("test");   // marker proprio scaduto: risolto da guardia (quarantena + nota)
        var nota = Path.Combine(_root, "_ditm", "incident-notices", IncidentNoticeService.SafeDeviceDir(_own), $"{id:N}.json");
        Assert.True(File.Exists(nota));
        snap = await s.RunAsync("test2");
        Assert.Contains(snap.IncidentNotices, n => n.Id == id && n.Resolved);
        Assert.True(snap.NeedsIncidentGuide);
        Assert.Contains("OneDrive", StorageHealthText.IncidentGuide(snap));

        s.MarkIncidentRead(id);
        snap = await s.RunAsync("test3");
        Assert.DoesNotContain(snap.IncidentNotices, n => n.Id == id);
        Assert.True(File.Exists(nota));   // nulla cancellato dal condiviso
    }

    [Fact]
    public async Task BozzaLocalePendente_MostraLaGuida()
    {
        var snap0 = await Crea().RunAsync("test");
        Assert.False(snap0.NeedsIncidentGuide);
        FailedSaveDraftService.Save(_root, "nonconformita", Guid.NewGuid(), 1, "op", new { A = 1 }, "errore");
        var snap = await Crea().RunAsync("test");
        Assert.Equal(1, snap.PendingLocalDrafts);
        Assert.True(snap.NeedsIncidentGuide);
    }

    [Fact]
    public async Task ResiduiLocaliTxPrepare_MostranoLaGuida()
    {
        Directory.CreateDirectory(Path.Combine(WorkflowTransactionService.WorkspaceDirectory(_root), $"tx-{Guid.NewGuid():N}"));
        var snap = await Crea().RunAsync("test");
        Assert.Equal(1, snap.LocalTransactionLeftovers);
        Assert.True(snap.NeedsIncidentGuide);
    }

    [Fact]
    public void Testi_ItEFr_NonVuotiESenzaChiaviGrezze()
    {
        var loc = LocalizationService.Instance; var orig = loc.Lingua;
        try
        {
            foreach (var l in new[] { "it", "fr" })
            {
                loc.Lingua = l;
                var snap = StorageHealthSnapshot.Unchecked with
                {
                    Abandoned = [new AbandonedNotice("", "", default, false, 5), new AbandonedNotice("A", "B", DateTime.UtcNow, true, 0)],
                    IncidentNotices = [new IncidentNotice(Guid.NewGuid(), "A", "B", DateTime.UtcNow, DateTime.UtcNow, "AbortedProven", "", true)],
                };
                foreach (var t in new[] { StorageHealthText.AbandonedBanner(snap), StorageHealthText.IncidentGuide(snap) })
                {
                    Assert.False(string.IsNullOrWhiteSpace(t));
                    Assert.DoesNotContain("Salute", t); Assert.DoesNotContain("Incidente", t);
                }
            }
        }
        finally { loc.Lingua = orig; }
    }
}
