using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Outbox locale del batch master di Unisci/Rinomina/Dividi: errore o crash dopo il commit, replay ripetuto,
/// rollback e modifica remota prima del commit.</summary>
public sealed class MasterBatchOutboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_MasterOutbox_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        PhaseDMasterPendingBatchOutbox.PrimaDellaVerificaTestHook = null;
        PhaseDMasterPendingBatchOutbox.DopoPreparazioneTestHook = null;
        PhaseDMasterPendingBatchOutbox.PrimaDellaPubblicazioneTestHook = null;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private AppState CreaStato()
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Op Prova", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234") });
        state.Master.Operatori.Save(new List<Operatore> { op });
        Assert.True(state.ImpostaOperatore(op.Nome, "1234"));
        state.Master.Componente.Save(new List<Componente> { new() { Nome = "BCM" } });
        state.NonConformita.Save(new NonConformita { Id = "NC-1", EcuSegnalate = new EcuSelection(new[] { "BCM" }) });
        return state;
    }

    private static List<string> Rinomina(AppState state)
    {
        var avvisi = new List<string>();
        MasterUnioneService.Rinomina(state, state.Master.Componente, "Componente", "BCM", "BCM2", e => e.Nome, avvisi);
        return avvisi;
    }

    private void FallisciAppend(AppState state) => PhaseDMasterPendingBatchOutbox.PrimaDellaPubblicazioneTestHook = root =>
    {
        if (root == state.Paths.Root) throw new IOException("guasto iniettato");
    };

    private static string[] InOutbox(AppState state) =>
        Directory.Exists(PhaseDMasterPendingBatchOutbox.Cartella(state.Paths.Root))
            ? Directory.GetFiles(PhaseDMasterPendingBatchOutbox.Cartella(state.Paths.Root), "*.json")
            : Array.Empty<string>();

    private static string NomeEcu(AppState state) => Assert.Single(state.Master.Componente.Load()).Nome;

    private static string EcuDellaNc(AppState state) => state.NonConformita.GetAll().Single().EcuSegnalate.Single();

    [Fact]
    public void AppendFallitoDopoCommit_AvvisaSenzaErrore_ESiCompletaAlRiavvio()
    {
        var state = CreaStato();
        FallisciAppend(state);

        var avvisi = Rinomina(state);

        Assert.Contains(avvisi, a => a.Contains("guasto iniettato"));
        Assert.Equal("BCM2", EcuDellaNc(state));
        Assert.Equal("BCM", NomeEcu(state));
        Assert.Single(InOutbox(state));

        PhaseDMasterPendingBatchOutbox.PrimaDellaPubblicazioneTestHook = null;
        var riavvio = TestStateFactory.Create();
        riavvio.InizializzaCartella(_dir);

        Assert.Equal("BCM2", NomeEcu(riavvio));
        Assert.Empty(InOutbox(riavvio));
    }

    [Fact]
    public void IdentitaDelPcCambiata_MetteDaParteConAvviso_ENonBloccaLeOperazioniSuccessive()
    {
        var state = CreaStato();
        FallisciAppend(state);
        Rinomina(state);
        PhaseDMasterPendingBatchOutbox.PrimaDellaPubblicazioneTestHook = null;
        var file = Assert.Single(InOutbox(state));
        var batch = JsonIo.TryRead<PhaseDMasterPendingBatch>(file, out _)!;
        batch.DeviceId = "identita-precedente";
        JsonIo.WriteAtomic(file, batch);

        // L'operazione successiva riesce: ripete la rinomina rimasta a meta'.
        Rinomina(state);

        Assert.Equal("BCM2", NomeEcu(state));
        Assert.Empty(InOutbox(state));
        Assert.True(File.Exists(Path.ChangeExtension(file, ".da-verificare")), "il batch si conserva");
        var avviso = Assert.Single(state.Notifiche.GetAll("Op Prova"), n => n.Uid == batch.TransactionId);
        Assert.Contains("BCM2", avviso.Messaggio);
    }

    /// <summary>D4: dopo la PRIMA scrittura di un'operazione su piu' record il marker deve gia' mostrare uno stato misto.</summary>
    [Fact]
    public void OperazioniSuPiuFile_DopoLaPrimaScritturaIlMarkerRisultaMisto()
    {
        var state = CreaStato();
        state.NonConformita.Save(new NonConformita { Id = "NC-2", EcuSegnalate = new EcuSelection(new[] { "BCM" }) });
        var nc = state.NonConformita.GetAll().Single(n => n.Id == "NC-2");
        state.Segnalazioni.Save(new SegnalazioneDaClassificare { Uid = Guid.NewGuid(), Stato = StatoSegnalazione.Classificata, AnomaliaUid = nc.Uid });
        var markers = Path.Combine(state.Paths.Root, "_ditm", "transactions");
        var esiti = new List<ForeignTransactionOutcome>();
        JsonIo.DopoScritturaRiuscita = path =>
        {
            var nome = Path.GetFileName(path);
            if (!nome.StartsWith("nc_", StringComparison.Ordinal) && !nome.StartsWith("segnalazione_", StringComparison.Ordinal)) return;
            if (!path.StartsWith(state.Paths.Root, StringComparison.OrdinalIgnoreCase)) return;
            foreach (var m in Directory.Exists(markers) ? Directory.GetFiles(markers, "*.pending.json") : Array.Empty<string>())
                if (JsonIo.TryRead<WorkflowTransactionMarker>(m, out _) is { } marker) esiti.Add(ForeignTransactionResolver.Evaluate(state.Paths.Root, marker).Outcome);
        };
        try
        {
            Rinomina(state);
            Assert.Equal(2, esiti.Count);
            Assert.Equal(ForeignTransactionOutcome.Partial, esiti[0]);
            esiti.Clear();
            AnomaliaAzioniService.Elimina(state, state.NonConformita.GetAll().Single(n => n.Id == "NC-2"));
            Assert.Equal(ForeignTransactionOutcome.Partial, esiti[0]);
        }
        finally { JsonIo.DopoScritturaRiuscita = null; }
    }

    [Fact]
    public void CrashPrimaDiRegistrareIlCommit_DecideLaRicevuta_EIlReplayEIdempotente()
    {
        var state = CreaStato();
        FallisciAppend(state);
        Rinomina(state);
        PhaseDMasterPendingBatchOutbox.PrimaDellaPubblicazioneTestHook = null;

        // Come se il processo fosse morto fra la ricevuta e la marcatura dell'outbox.
        var file = Assert.Single(InOutbox(state));
        var batch = JsonIo.TryRead<PhaseDMasterPendingBatch>(file, out _)!;
        batch.Committata = false;
        JsonIo.WriteAtomic(file, batch);
        var copia = File.ReadAllBytes(file);

        Assert.Single(PhaseDMasterPendingBatchOutbox.PubblicaPendenti(state.Paths).Pubblicati);
        var dopoPrimo = PhaseDMasterJournalService.ReadAllMutations(state.Paths.Root).Count;

        // Doppio replay: append riuscito ma file rimasto (crash prima della rimozione).
        File.WriteAllBytes(file, copia);
        PhaseDMasterPendingBatchOutbox.PubblicaPendenti(state.Paths);

        Assert.Equal(dopoPrimo, PhaseDMasterJournalService.ReadAllMutations(state.Paths.Root).Count);
        Assert.Equal("BCM2", NomeEcu(state));
        Assert.Empty(InOutbox(state));
    }

    [Fact]
    public void Rollback_NonLasciaBatchInAttesa()
    {
        var state = CreaStato();
        PhaseDMasterPendingBatchOutbox.DopoPreparazioneTestHook = root =>
        {
            if (root != state.Paths.Root) return;
            Assert.Single(InOutbox(state));
            throw new InvalidOperationException("guasto prima del commit");
        };

        Assert.Throws<InvalidOperationException>(() => Rinomina(state));

        Assert.Empty(InOutbox(state));
        Assert.Equal("BCM", NomeEcu(state));
        Assert.Equal("BCM", EcuDellaNc(state));
    }

    [Fact]
    public void ModificaRemotaPrimaDelCommit_AnnullaTuttoConConflitto()
    {
        var state = CreaStato();
        PhaseDMasterPendingBatchOutbox.PrimaDellaVerificaTestHook = root =>
        {
            if (root != state.Paths.Root) return;
            // Un altro PC modifica la stessa voce e la sua riga di journal arriva durante l'operazione.
            var mia = PhaseDMasterJournalService.ReadAllMutations(root).Last(m => m.Catalog.Contains("componente", StringComparison.OrdinalIgnoreCase));
            var payload = mia.PayloadJson.Replace("\"BCM\"", "\"BCM-remota\"");
            var remota = new PhaseDMasterMutation
            {
                Catalog = mia.Catalog, EntityUid = mia.EntityUid, Operation = PhaseDMasterMutationOperation.Upsert,
                VersionVector = PhaseDVersionVector.Increment(mia.VersionVector, "PC-REMOTO"),
                PayloadJson = payload, PayloadSha256 = PhaseDMasterMutation.HashPayload(payload), BusinessKey = "BCM-remota"
            };
            var riga = new PhaseDMasterMutationBatch { DeviceId = "PC-REMOTO", DeviceSequence = 1, Mutations = { remota } };
            riga.Validate();
            Directory.CreateDirectory(PhaseDMasterJournalService.DeviceDirectory(root, "PC-REMOTO"));
            File.WriteAllText(PhaseDMasterJournalService.CurrentPath(root, "PC-REMOTO"),
                JsonSerializer.Serialize(riga, new JsonSerializerOptions(JsonIo.Options) { WriteIndented = false }) + "\n");
        };

        Assert.Throws<MasterModificatoPrimaDelCommitException>(() => Rinomina(state));

        Assert.Empty(InOutbox(state));
        Assert.Equal("BCM", EcuDellaNc(state));
        Assert.Equal("BCM-remota", NomeEcu(state));
    }

    [Fact]
    public void LoadSnapshot_DentroLoScopeVedeLeRigheStaged()
    {
        var state = CreaStato();
        using var scope = PhaseDMasterDeferredBatchScope.Begin();
        var componente = state.Master.Componente.Load();
        var atteso = EntityStateFingerprint.Clone(componente);
        componente[0].Nome = "BCM-staged";
        state.Master.Componente.Save(componente, atteso);

        Assert.Equal("BCM-staged", Assert.Single(state.Master.Componente.LoadSnapshot()).Nome);
    }

    [Fact]
    public void Ticketing_LetturaPartitaPrimaDiInvalidate_NonRipopolaLaCache()
    {
        var generazione = new CacheGeneration();
        var cache = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        var partenza = generazione.Current;
        generazione.Next();

        Assert.False(generazione.TryStore(cache, "k", "vecchio", partenza));
        Assert.Empty(cache);
        Assert.True(generazione.TryStore(cache, "k", "nuovo", generazione.Current));
    }
}
