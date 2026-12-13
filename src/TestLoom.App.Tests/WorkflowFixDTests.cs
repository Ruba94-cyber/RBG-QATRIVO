using System.Reflection;
using System.Security.Cryptography;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Fix D (hotfix P0 storage/recovery): D1 soglia ridotta solo con stato OneDrive locale sano, D2 azione Master con le stesse prove dell'automatico e
/// conferma esplicita sotto i 10 minuti, D3 conferma di assenza del marker fuori da _markerLock, D4 marker illeggibile segnaposto oltre il timeout.
/// File system reale, nessun OneDrive reale (fake IOneDriveAccesso dove serve).
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class WorkflowFixDTests : IDisposable
{
    private readonly OneDriveSyncService _servizioPrecedente = OneDriveSync.Servizio;
    private readonly string _radiceOd = Path.Combine(Path.GetTempPath(), "TestLoom_FixD_" + Guid.NewGuid().ToString("N"));

    public WorkflowFixDTests() => Directory.CreateDirectory(_radiceOd);

    public void Dispose()
    {
        SharedWorkflowTransactionGuard.ProvaSincronizzazione = SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita;
        SharedWorkflowTransactionGuard.StatoOneDriveLocaleSano = SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito;
        SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow;
        SharedWorkflowTransactionGuard.MarkerMaxAge = TimeSpan.FromMinutes(15);
        SharedWorkflowTransactionGuard.GraziaMarkerIllegibile = TimeSpan.FromMinutes(10);
        SharedWorkflowTransactionGuard.GraziaPlaceholderIllegibile = TimeSpan.FromMinutes(60);
        SharedWorkflowTransactionGuard.MtimeRecenteMinimo = TimeSpan.FromMinutes(2);
        SharedWorkflowTransactionGuard.EtaMinimaMarkerSenzaConferma = TimeSpan.FromMinutes(10);
        WorkflowTransactionService.WorkflowTransaction.AttesaConfermaAssenzaMarker = TimeSpan.FromSeconds(1);
        SyncHandshake.ImpostaReportPerTest(null, null);
        SyncHandshake.ImpostaImpulsoLocalePerTest(null);
        OneDriveSync.ImpostaMonitorPerTest(null, null);
        OneDriveSyncGate.AzzeraTutto();
        OneDriveSync.Servizio = _servizioPrecedente;
        try { Directory.Delete(_radiceOd, true); } catch (IOException) { }
    }

    private static WorkflowTransactionMarker MarkerVecchio(DataPaths p, int minutiFa) => new()
    {
        Id = Guid.NewGuid(), DeviceId = "pc-altro", Device = "ALTRO-PC", MachineName = "ALTRO-PC", Description = "salvataggio",
        StartedUtc = DateTime.UtcNow.AddMinutes(-minutiFa - 1), HeartbeatUtc = DateTime.UtcNow.AddMinutes(-minutiFa), LeaseSeconds = 180,
        SchemaVersion = 2, Phase = "Active", Entries = new List<WorkflowTransactionMarkerEntry>()
    };

    // ------------------------------------------------------------------ D1: soglia ridotta solo con stato OneDrive locale sano

    /// <summary>OneDrive "gestito" (fake), monitor della coda attivo e misurato (coda 0), nessun gate, ultimo impulso locale recente: stato sano.</summary>
    private void OneDriveLocaleSano()
    {
        var od = new FinoOneDriveAccesso();
        OneDriveSync.Servizio = new OneDriveSyncService(od, new PendenteStoreInMemoria());
        OneDriveSync.ImpostaMonitorPerTest(new OneDriveMonitorContinuo(od, new OneDriveMonitorOptions(), () => DateTime.UtcNow), _radiceOd);
        OneDriveSync.ImpostaCodaPerTest(_radiceOd, 0);
        SyncHandshake.ImpostaImpulsoLocalePerTest(DateTime.UtcNow);
        // Nessun altro PC attivo secondo l'ultimo handshake (cio' che sul PC con OneDrive in pausa si vede comunque).
        SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.NessunaPostazione, 3, []), DateTime.UtcNow);
    }

    [Fact]
    public void D1_StatoLocaleSano_NessunAltroPeer_UsaLaSogliaRidotta()
    {
        OneDriveLocaleSano();
        var paths = new DataPaths(_radiceOd);
        var marker = MarkerVecchio(paths, 60);

        Assert.True(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));
        Assert.Null(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, marker));   // 60 min > 45 min: via libera
        Assert.NotNull(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, MarkerVecchio(paths, 30)));   // sotto soglia: attesa
    }

    [Fact]
    public void D1_OneDriveInPausaOOfflineQui_AttiveZeroNonBasta_RestaLaSoglia12Ore()
    {
        OneDriveLocaleSano();
        var paths = new DataPaths(_radiceOd);
        var marker = MarkerVecchio(paths, 60);

        // Pausa/offline/client fermo su QUESTO PC = gate attivo: gli impulsi degli altri PC non arrivano, Attive == 0 e' un'illusione.
        OneDriveSyncGate.Blocca(_radiceOd, "OneDrive in pausa");
        Assert.False(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));
        Assert.True(SharedWorkflowTransactionGuard.NessunAltroPeerAttivo());   // il vecchio criterio avrebbe sbloccato
        Assert.NotNull(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, marker));
        OneDriveSyncGate.Sblocca(_radiceOd);
        Assert.Null(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, marker));

        // Oltre 12 h vale comunque.
        OneDriveSyncGate.Blocca(_radiceOd, "OneDrive in pausa");
        Assert.Null(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, MarkerVecchio(paths, 13 * 60)));
    }

    [Fact]
    public void D1_CodaPendenteRetePeggiorataOHandshakeLocaleVecchio_NonSonoStatoSano()
    {
        OneDriveLocaleSano();
        var paths = new DataPaths(_radiceOd);

        OneDriveSync.ImpostaCodaPerTest(_radiceOd, 3);                       // modifiche ancora in coda di caricamento
        Assert.False(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));
        OneDriveSync.ImpostaCodaPerTest(_radiceOd, 0);
        Assert.True(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));

        SyncHandshake.ImpostaImpulsoLocalePerTest(DateTime.UtcNow.AddMinutes(-30));   // nessun impulso nostro riuscito di recente
        Assert.False(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));
        SyncHandshake.ImpostaImpulsoLocalePerTest(null);                              // mai
        Assert.False(SharedWorkflowTransactionGuard.StatoOneDriveLocaleSanoPredefinito(paths));
        Assert.NotNull(SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita(paths, MarkerVecchio(paths, 60)));
    }

    // ------------------------------------------------------------------ D2: azione guidata Master

    private static (Guid Id, byte[] TcBefore, byte[] NcBefore) TornPair(ChaosEnv env)
    {
        env.SeedForeignLedger();
        var tcBefore = File.ReadAllBytes(env.TcPath(0)); var ncBefore = File.ReadAllBytes(env.NcPath(0));
        var id = ChaosCrashTests.Fabricate(env, "afterCapture2");
        env.MakeOwnerForeign(id, 30);
        return (id, tcBefore, ncBefore);
    }

    [Fact]
    public void D2_AzioneMaster_ApplicaLaProvaDiSincronizzazioneDelPercorsoAutomatico()
    {
        using var env = new ChaosEnv(951, 1);
        var (id, tcBefore, _) = TornPair(env);
        env.AdvanceMinutes(20);
        var chiamate = 0;
        SharedWorkflowTransactionGuard.ProvaSincronizzazione = (_, _) => { chiamate++; return "handshake non confermato"; };

        var rifiutato = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario");

        Assert.False(rifiutato.Eseguito);
        Assert.False(rifiutato.RichiedeConferma);
        Assert.Equal(1, chiamate);
        Assert.Contains("handshake non confermato", rifiutato.Messaggio);
        Assert.True(File.Exists(env.MarkerPath(id)), "senza prova di sincronizzazione fresca il marker non si tocca");

        SharedWorkflowTransactionGuard.ProvaSincronizzazione = (_, _) => null;
        var ok = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario");
        Assert.True(ok.Eseguito, ok.Messaggio);
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    /// <summary>Marker scaduto ma toccato da pochi minuti (2-10): heartbeat 8 min fa, mtime 3 min fa; operatore e PC noti.</summary>
    private static (Guid Id, byte[] TcBefore) MarkerFermoDaPochiMinuti(ChaosEnv env)
    {
        var (id, tcBefore, _) = TornPair(env);
        var m = env.ReadMarker(id);
        m.OperatorName = "Federica"; m.Device = "PC-FEDERICA"; m.HeartbeatUtc = DateTime.UtcNow.AddMinutes(-5);
        env.WriteMarker(m);
        env.AdvanceMinutes(3);
        return (id, tcBefore);
    }

    [Fact]
    public void D2_MarkerFermoDaMenoDi10Minuti_RichiedeConfermaEsplicita_ConEtaOperatoreEPc_ENonTocaNulla()
    {
        using var env = new ChaosEnv(952, 1);
        var (id, tcBefore) = MarkerFermoDaPochiMinuti(env);

        var r = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario");

        Assert.False(r.Eseguito);
        Assert.True(r.RichiedeConferma);
        Assert.Contains("Federica", r.Messaggio);
        Assert.Contains("PC-FEDERICA", r.Messaggio);
        Assert.Contains("3", r.Messaggio);   // eta' del marker in minuti
        Assert.True(File.Exists(env.MarkerPath(id)));
        Assert.NotEqual(tcBefore, File.ReadAllBytes(env.TcPath(0)));   // stato misto ancora com'era

        var conferma = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario", confermaMarkerRecente: true);
        Assert.True(conferma.Eseguito, conferma.Messaggio);
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
        Assert.False(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void D2_MarkerVivoOToccatoDaPochissimo_MaiRipristinato_NemmenoConLaConferma()
    {
        using var env = new ChaosEnv(953, 1);
        var (id, _, _) = TornPair(env);
        var m = env.ReadMarker(id); m.HeartbeatUtc = DateTime.UtcNow; env.WriteMarker(m);   // proprietario vivo
        var tcPrima = File.ReadAllBytes(env.TcPath(0));

        var viva = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario", confermaMarkerRecente: true);
        Assert.False(viva.Eseguito);
        Assert.False(viva.RichiedeConferma);

        // Lease scaduto ma file marker modificato meno di MtimeRecenteMinimo fa: rinvio dell'automatico, non una conferma.
        m.HeartbeatUtc = DateTime.UtcNow.AddMinutes(-30); env.WriteMarker(m);
        var recente = SharedWorkflowTransactionGuard.RipristinaTransazioneAbbandonata(env.Paths, id, "Mario", confermaMarkerRecente: true);
        Assert.False(recente.Eseguito);
        Assert.False(recente.RichiedeConferma);
        Assert.Equal(tcPrima, File.ReadAllBytes(env.TcPath(0)));
        Assert.True(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public async Task D2_Pannello_PrimaRichiestaConferma_SenzaAudit_PoiEsitoAuditato()
    {
        using var env = new ChaosEnv(954, 1);
        var (id, tcBefore) = MarkerFermoDaPochiMinuti(env);
        var local = Path.Combine(Path.GetTempPath(), "TestLoom_SG_" + Guid.NewGuid().ToString("N"));
        using var s = new StorageHealthService(() => new StorageHealthSource(env.Root),
            new StorageHealthOptions { LocalBaseDirectory = local, CatalogRefresh = TimeSpan.Zero });
        try
        {
            var audit = new List<(string Azione, string Target, string Dettagli)>();
            var prima = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => true, (a, t, d) => audit.Add((a, t, d)));
            Assert.False(prima.Restored);
            Assert.True(prima.NeedsConfirmation);
            Assert.Contains("Federica", prima.Message);
            Assert.Empty(audit);

            var dopo = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => true, (a, t, d) => audit.Add((a, t, d)), confermaMarkerRecente: true);
            Assert.True(dopo.Restored, dopo.Message);
            Assert.False(dopo.NeedsConfirmation);
            Assert.Equal("RipristinaTransazioneAbbandonata", Assert.Single(audit).Azione);
            Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
        }
        finally { try { Directory.Delete(local, true); } catch { } }
    }

    // ------------------------------------------------------------------ D3: conferma di assenza del marker fuori da _markerLock

    [Fact]
    public void D3_ConfermaDiAssenzaDelMarker_NonTieneIlLock_ECapturaRecordNonSiBloccano()
    {
        using var env = new ChaosEnv(961, 1);
        WorkflowTransactionService.WorkflowTransaction.AttesaConfermaAssenzaMarker = TimeSpan.FromMilliseconds(1500);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "lock-libero-durante-conferma");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        File.Delete(env.MarkerPath(env.CurrentMarkerId()));

        var scope = tx.GetType();
        var inner = scope.GetField("_tx", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(tx)!;
        var lockObj = inner.GetType().GetField("_markerLock", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(inner)!;

        var battito = Task.Run(() => tx.EseguiBattitoPeriodico());   // sta confermando l'assenza: dorme ~1,5 s
        Thread.Sleep(400);
        Assert.False(battito.IsCompleted, "il battito deve essere ancora nell'attesa di conferma");
        var preso = Monitor.TryEnter(lockObj);                       // prima del fix il lock era tenuto per tutta l'attesa
        if (preso) Monitor.Exit(lockObj);
        Assert.True(preso, "_markerLock non deve essere tenuto durante l'attesa di conferma dell'assenza");

        battito.Wait();
        Assert.True(tx.MarkerPerso, "la semantica non cambia: assenza confermata due volte = marker perso");
    }

    // ------------------------------------------------------------------ D4: marker illeggibile segnaposto oltre il timeout

    private static string MarkerPlaceholderIllegibile(ChaosEnv env)
    {
        env.SeedForeignLedger();
        Directory.CreateDirectory(env.MarkersDir);
        var file = env.MarkerPath(Guid.NewGuid());
        File.WriteAllBytes(file, []);                        // idratato ma illeggibile
        File.SetAttributes(file, FileAttributes.Offline);    // RECALL_ON_DATA_ACCESS residuo: ancora "placeholder" per CloudPlaceholder
        return file;
    }

    [Fact]
    public void D4_PlaceholderIllegibileOltreLaFinestra_NonVieneMessoInQuarantena_MaLeScrittureNonRestanoBloccatePerSempre()
    {
        using var env = new ChaosEnv(971, 1);
        var file = MarkerPlaceholderIllegibile(env);

        Assert.True(env.GuardBlocks(out _));                 // inizia l'osservazione
        env.AdvanceMinutes(30);
        Assert.True(env.GuardBlocks(out _));                 // dentro la finestra (60 min) si attende l'idratazione come prima
        Assert.False(SharedWorkflowTransactionGuard.CanWriteConsistently(env.Paths, out _));
        Assert.Empty(SharedWorkflowTransactionGuard.MarkerPlaceholderIgnorati());

        env.AdvanceMinutes(31);                              // oltre 60 min con impronta immutata
        Assert.False(env.GuardBlocks(out var msg), msg);     // scrittura NON bloccata (non si puo' provare nulla)
        Assert.True(SharedWorkflowTransactionGuard.CanWriteConsistently(env.Paths, out _));
        Assert.True(File.Exists(file), "mai cancellato/quarantena: la cancellazione si propagherebbe al cloud");
        Assert.Empty(Directory.GetFiles(Path.Combine(env.Root, "_ditm"), "unreadable-*", SearchOption.AllDirectories));
        var segnalato = Assert.Single(SharedWorkflowTransactionGuard.MarkerPlaceholderIgnorati());   // segnalato al Master
        Assert.Equal(file, segnalato.File, ignoreCase: true);
    }

    [Fact]
    public void D4_ImprontaCambiataOMarkerIdratato_AzzeraLaFinestraDelSegnaposto()
    {
        using var env = new ChaosEnv(972, 1);
        var file = MarkerPlaceholderIllegibile(env);
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(50);
        File.SetAttributes(file, FileAttributes.Normal);
        File.WriteAllBytes(file, [0x7B]);                    // il client ha scritto qualcosa (impronta diversa), ancora illeggibile
        File.SetAttributes(file, FileAttributes.Offline);
        Assert.True(env.GuardBlocks(out _));                 // l'osservazione riparte da zero
        env.AdvanceMinutes(30);
        Assert.True(env.GuardBlocks(out _));                 // 30 < 60 dall'ultimo cambio
        env.AdvanceMinutes(31);
        Assert.False(env.GuardBlocks(out _));

        // Non e' piu' un segnaposto: l'avviso sparisce e vale la quarantena con evidenza dopo la finestra normale.
        File.SetAttributes(file, FileAttributes.Normal);
        Assert.Empty(SharedWorkflowTransactionGuard.MarkerPlaceholderIgnorati());
    }

    [Fact]
    public void D4_AvvisoMaster_LocalizzatoItEnFr_ConIndicazioneMantieniSempreSuQuestoDispositivo()
    {
        var loc = LocalizationService.Instance;
        var originale = loc.Lingua;
        try
        {
            loc.Lingua = "it"; Assert.Contains("Mantieni sempre su questo dispositivo", string.Format(loc.Traduci("TxMarkerPlaceholderIgnoratoFmt"), "x.pending.json"));
            loc.Lingua = "en"; Assert.Contains("Always keep on this device", string.Format(loc.Traduci("TxMarkerPlaceholderIgnoratoFmt"), "x.pending.json"));
            loc.Lingua = "fr"; Assert.Contains("Toujours conserver sur cet appareil", string.Format(loc.Traduci("TxMarkerPlaceholderIgnoratoFmt"), "x.pending.json"));
            foreach (var lingua in new[] { "it", "en", "fr" })
            {
                loc.Lingua = lingua;
                Assert.Contains("Federica", string.Format(loc.Traduci("TxRipConfermaMarkerRecenteFmt"), "3", "Federica", "PC-F"));
                Assert.DoesNotContain("TxRipConfermaMarkerRecenteFmt", loc.Traduci("SaluteDiagRipristinaTxRiconfermaTesto"));
            }
        }
        finally { loc.Lingua = originale; }
    }
}

/// <summary>Fix D5: solo CryptographicException (e dati corrotti) rende la chiave locale illeggibile; ogni altro errore DPAPI e' transitorio.</summary>
[Collection("OneDriveStatico")]
public sealed class OperatoriFixDTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_OpFixD_" + Guid.NewGuid().ToString("N"));

    public OperatoriFixDTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        OperatorProfileCacheService.LocalKeyStore.DecifraPerTest = null;
        try { Directory.Delete(WorkspaceLocalPaths.GetWorkspaceDirectory(_dir), recursive: true); } catch { }
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static Operatore Op(string nome)
    {
        var op = TestOperatori.Crea(nome, RuoloOperatore.Standard);
        MasterEntityIdentityService.GetOrCreate(op);
        return op;
    }

    [Fact]
    public void D5_ErroreDpapiTransitorio_NonSostituisceLaChiave_NeCancellaLaCache()
    {
        if (!OperatingSystem.IsWindows()) return;   // DPAPI esiste solo su Windows
        OperatorProfileCacheService.Salva(_dir, Op("Standard Due"));
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);
        var cache = OperatorProfileCacheService.PercorsoCache(_dir);
        var prima = File.ReadAllBytes(chiave);
        Assert.True(File.Exists(cache));

        foreach (Exception transitoria in new Exception[] { new InvalidOperationException("servizio DPAPI non pronto"), new OutOfMemoryException(), new IOException("blocco") })
        {
            OperatorProfileCacheService.LocalKeyStore.DecifraPerTest = _ => throw transitoria;
            Assert.Throws<IOException>(() => OperatorProfileCacheService.LocalKeyStore.GetOrCreate(chiave));
            Assert.Null(OperatorProfileCacheService.LocalKeyStore.TryRead(chiave));
            Assert.Equal(prima, File.ReadAllBytes(chiave));        // chiave intatta
            Assert.True(File.Exists(cache), "la cache firmata non va cancellata per un errore passeggero");
        }

        OperatorProfileCacheService.LocalKeyStore.DecifraPerTest = null;
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));   // tutto ancora utilizzabile
    }

    [Fact]
    public void D5_CryptographicException_RestaIlleggibile_ELaChiaveVieneSostituita()
    {
        if (!OperatingSystem.IsWindows()) return;
        OperatorProfileCacheService.Salva(_dir, Op("Standard Due"));
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);
        var cache = OperatorProfileCacheService.PercorsoCache(_dir);
        var prima = File.ReadAllBytes(chiave);

        OperatorProfileCacheService.LocalKeyStore.DecifraPerTest = _ => throw new CryptographicException("blob non valido");
        // La rilettura di verifica dentro GetOrCreate vede ancora l'errore crittografico: la sostituzione procede.
        var nuova = OperatorProfileCacheService.LocalKeyStore.GetOrCreate(chiave);

        Assert.Equal(32, nuova.Length);
        Assert.NotEqual(prima, File.ReadAllBytes(chiave));
        Assert.False(File.Exists(cache));
    }
}
