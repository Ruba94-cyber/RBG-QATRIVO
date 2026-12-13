using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// P0 storage-recovery: una transazione abbandonata (marker con lease scaduto) deve poter essere chiusa da QUALUNQUE PC,
/// sulla base degli hash dichiarati nel marker, senza attendere il ritorno del proprietario e senza mai toccare i file di dominio.
/// Usa transazioni reali (WorkflowTransactionService) e file system reale; solo l'orologio è simulato.
/// </summary>
[Collection("SharedGuardStatics")]
public sealed class OwnerIndependentTransactionRecoveryTests : IDisposable
{
    private const string PcAltro = "pc-federico-simulato";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "TestLoom_OwnerIndep_" + Guid.NewGuid().ToString("N"));
    private readonly TestMonotonicClock _clock = new();
    private readonly DataPaths _paths;

    public OwnerIndependentTransactionRecoveryTests()
    {
        Directory.CreateDirectory(_root);
        _paths = new DataPaths(_root);
        _paths.EnsureStructure();
        SharedWorkflowTransactionGuard.Osservatore = _clock.CreateTracker();
        // Il ledger del proprietario simulato è visibile e vuoto: ricevuta "AssenteCertificata".
        WorkflowCommitLedgerService.Publish(_paths, AltraRicevuta());
    }

    public void Dispose()
    {
        SharedWorkflowTransactionGuard.Osservatore = new LockLeaseObservationTracker();
        SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow;
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void Marker_ContieneHashPrimaEDopoPerOgniFileToccato()
    {
        var path = NuovaNc("NC-OI-001");
        using var tx = WorkflowTransactionService.Begin(_paths, "prova");
        JsonIo.WriteAtomic(path, new NonConformita { Uid = Guid.NewGuid(), Id = "NC-OI-001", RevisioneDati = 2 });

        var marker = LeggiMarker(tx.Id);
        Assert.Equal(2, marker.SchemaVersion);
        Assert.Equal("Active", marker.Phase);
        var entry = Assert.Single(marker.Entries!);
        Assert.True(entry.Existed);
        Assert.NotNull(entry.BeforeSha256);
        Assert.NotNull(entry.ExpectedSha256);
        Assert.NotEqual(entry.BeforeSha256, entry.ExpectedSha256);
    }

    [Fact]
    public void SalvataggioAnnullatoSenzaMutazioni_NonTocca_MaiLaCartellaCondivisa()
    {
        // Regressione dell'incidente 2026-12-11: validazione fallita + rollback a zero voci non deve creare alcun marker condiviso.
        var dir = Path.Combine(_root, "_ditm", "transactions");
        var visti = new List<string>();
        using (var tx = WorkflowTransactionService.Begin(_paths, "validazione-fallita"))
        {
            if (Directory.Exists(dir)) visti.AddRange(Directory.GetFiles(dir, "*.pending.json"));
            tx.Rollback();
        }
        if (Directory.Exists(dir)) visti.AddRange(Directory.GetFiles(dir, "*.pending.json"));
        Assert.Empty(visti);
    }

    [Fact]
    public void Rollback_ScriveFaseRolledBackPrimaDiCancellareIlMarker_E_LaCancellazioneNonServe()
    {
        var path = NuovaNc("NC-OI-002");
        Guid id;
        string copia;
        using (var tx = WorkflowTransactionService.Begin(_paths, "prova"))
        {
            id = tx.Id;
            JsonIo.WriteAtomic(path, new NonConformita { Uid = Guid.NewGuid(), Id = "NC-OI-002", RevisioneDati = 9 });
            copia = File.ReadAllText(MarkerPath(id));
        } // Dispose senza Commit = rollback

        Assert.False(File.Exists(MarkerPath(id)));
        // Simula la cancellazione non sincronizzata: il marker "risorge" sul PC remoto con lo stato visto al momento dell'ultimo upload.
        // Qui l'ultimo upload riportava ancora Phase=Active ma il file di dominio è tornato alla before-image: stato dimostrabile.
        RipristinaMarkerComeAltroPc(id, copia);

        // Una prova sullo stato dei file non basta da sola: serve che il marker resti immutato per la finestra di osservazione.
        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        _clock.Advance(TimeSpan.FromMinutes(4));
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test");

        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "_ditm", "quarantine", "transactions"), $"{id:N}.*"));
    }

    [Fact]
    public void FileTuttiAllaBeforeImage_AbortedProven_SbloccaSubito_SenzaToccareIDati()
    {
        var path = NuovaNc("NC-OI-003");
        var prima = File.ReadAllBytes(path);
        var id = CreaMarkerOrfano(path, commit: false);

        // Le LETTURE non sono mai bloccate da un marker scaduto; le scritture attendono la finestra di osservazione.
        Assert.True(SharedWorkflowTransactionGuard.CanReadConsistently(_paths, out _));
        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        _clock.Advance(TimeSpan.FromMinutes(4));
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test");

        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Equal(prima, File.ReadAllBytes(path));
    }

    [Fact]
    public void FileTuttiAlloStatoFinale_AppliedFully_SbloccaSubito_ConservaIDatiNuovi()
    {
        var path = NuovaNc("NC-OI-004");
        var id = CreaMarkerOrfano(path, commit: true);
        var dopo = File.ReadAllBytes(path);

        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        _clock.Advance(TimeSpan.FromMinutes(4));
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test");

        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Equal(dopo, File.ReadAllBytes(path));
    }

    [Fact]
    public void StatoMisto_Partial_BloccaFinoAllaFinestraDiOsservazione_PoiQuarantena_ConEvidenza()
    {
        var path = NuovaNc("NC-OI-005");
        var id = CreaMarkerOrfano(path, commit: true);
        // Un terzo contenuto, né before né finale: stato misto non dimostrabile.
        File.WriteAllText(path, "{\"Id\":\"NC-OI-005\",\"Estraneo\":true}");
        var bytes = File.ReadAllBytes(path);

        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        Assert.True(File.Exists(MarkerPath(id)));

        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));

        _clock.Advance(TimeSpan.FromMinutes(2));
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test");

        Assert.False(File.Exists(MarkerPath(id)));
        Assert.Equal(bytes, File.ReadAllBytes(path)); // nessun dato di dominio toccato
        var evidenza = Directory.GetFiles(Path.Combine(_root, "_ditm", "quarantine", "transactions"), $"{id:N}.*").Single();
        Assert.Contains("Partial", File.ReadAllText(evidenza));
    }

    [Fact]
    public void MarkerLegacySenzaProve_NonSbloccaSuEtaAssoluta_MaSuOsservazioneImmutata()
    {
        var id = Guid.NewGuid();
        ScriviMarkerLegacy(id, DateTime.UtcNow.AddHours(-30), 180);

        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        _clock.Advance(TimeSpan.FromMinutes(6));
        SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test");

        Assert.False(File.Exists(MarkerPath(id)));
    }

    [Fact]
    public void ProprietarioVivo_BattitoCheCambia_NonVieneMaiSbloccato()
    {
        var id = Guid.NewGuid();
        var marker = ScriviMarkerLegacy(id, DateTime.UtcNow.AddHours(-1), 180);
        for (var i = 0; i < 20; i++)
        {
            // Ogni giro il proprietario "batte": l'impronta cambia, l'osservazione riparte.
            var m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(File.ReadAllBytes(marker), JsonIo.Options)!;
            m.HeartbeatUtc = DateTime.UtcNow.AddHours(-1).AddSeconds(i);
            File.WriteAllBytes(marker, JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));
            _clock.Advance(TimeSpan.FromMinutes(9));
            Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(_paths, "test"));
        }
        Assert.True(File.Exists(marker));
    }

    [Fact]
    public void MarkerConLeaseValido_ProprietarioAttivo_NonSiTocca()
    {
        var path = NuovaNc("NC-OI-006");
        var id = CreaMarkerOrfano(path, commit: false, heartbeatFresco: true);
        _clock.Advance(TimeSpan.FromHours(2));

        Assert.False(SharedWorkflowTransactionGuard.CanReadConsistently(_paths, out _));
        Assert.True(File.Exists(MarkerPath(id)));
    }

    [Fact]
    public void RollbackGiaConcluso_RecoverPending_NonRifaIlRollback_EChiudeGliArtefatti()
    {
        var path = NuovaNc("NC-OI-007");
        using (var tx = WorkflowTransactionService.Begin(_paths, "prova"))
        {
            JsonIo.WriteAtomic(path, new NonConformita { Uid = Guid.NewGuid(), Id = "NC-OI-007", RevisioneDati = 5 });
        }
        var prima = File.ReadAllBytes(path);
        // Nessuna directory tx-* residua dopo il rollback: RecoverPending non deve né fallire né toccare i dati.
        WorkflowTransactionService.RecoverPending(_paths);
        Assert.Equal(prima, File.ReadAllBytes(path));
    }

    // ---- helper ----
    private string NuovaNc(string id)
    {
        var path = _paths.NonConformitaFile(id);
        JsonIo.WriteAtomic(path, new NonConformita { Uid = Guid.NewGuid(), Id = id, RevisioneDati = 1 });
        return path;
    }

    /// <summary>Esegue una transazione reale, ne cattura il marker v2 a metà e poi la chiude (rollback o commit): il marker catturato
    /// viene ripubblicato come se appartenesse a un altro PC morto in quel punto.</summary>
    private Guid CreaMarkerOrfano(string path, bool commit, bool heartbeatFresco = false)
    {
        Guid id;
        string copia;
        using (var tx = WorkflowTransactionService.Begin(_paths, "prova-orfano"))
        {
            id = tx.Id;
            JsonIo.WriteAtomic(path, new NonConformita { Uid = Guid.NewGuid(), Id = Path.GetFileNameWithoutExtension(path), RevisioneDati = 7 });
            copia = File.ReadAllText(MarkerPath(id));
            if (commit) tx.Commit();
        }
        RipristinaMarkerComeAltroPc(id, copia, heartbeatFresco);
        return id;
    }

    private void RipristinaMarkerComeAltroPc(Guid id, string json, bool heartbeatFresco = false)
    {
        var m = JsonSerializer.Deserialize<WorkflowTransactionMarker>(json, JsonIo.Options)!;
        m.DeviceId = PcAltro;
        m.Device = "FEDERICO";
        m.HeartbeatUtc = heartbeatFresco ? DateTime.UtcNow : DateTime.UtcNow.AddMinutes(-30);
        File.WriteAllBytes(MarkerPath(id), JsonSerializer.SerializeToUtf8Bytes(m, JsonIo.Options));
    }

    private string ScriviMarkerLegacy(Guid id, DateTime battito, int? lease)
    {
        var marker = new WorkflowTransactionMarker
        {
            Id = id, DeviceId = PcAltro, Device = "FEDERICO", StartedUtc = battito, Description = "legacy",
            HeartbeatUtc = lease == null ? null : battito, LeaseSeconds = lease
        };
        Directory.CreateDirectory(Path.GetDirectoryName(MarkerPath(id))!);
        File.WriteAllBytes(MarkerPath(id), JsonSerializer.SerializeToUtf8Bytes(marker, JsonIo.Options));
        return MarkerPath(id);
    }

    private string MarkerPath(Guid id) => Path.Combine(_root, "_ditm", "transactions", $"{id:N}.pending.json");

    private WorkflowTransactionMarker LeggiMarker(Guid id) =>
        JsonSerializer.Deserialize<WorkflowTransactionMarker>(File.ReadAllBytes(MarkerPath(id)), JsonIo.Options)!;

    private WorkflowTransactionCommitReceipt AltraRicevuta() => new()
    {
        Id = Guid.NewGuid(), StartedUtc = DateTime.UtcNow, CompletedUtc = DateTime.UtcNow, DeviceId = PcAltro, Device = "FEDERICO",
        Description = "altra",
        Entries =
        [
            new WorkflowTransactionCommitEntry
            {
                RelativePath = WorkflowTransactionVisibilityService.NormalizeRelativePath(_root, _paths.NonConformitaFile("NC-ALTRA")),
                FinalSha256 = WorkflowTransactionVisibilityService.Hash(new byte[] { 1 }), LogicallyDeleted = false
            }
        ]
    };
}

[CollectionDefinition("SharedGuardStatics", DisableParallelization = true)]
public sealed class SharedGuardStaticsCollection;
