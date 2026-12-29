using System.Text;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>
/// Revisione di secondo giro, punti 2, 3, 4, 9, 10, 12: soglia senza altri peer + azione guidata del Master, placeholder/radice irraggiungibile,
/// marker perso solo con conferma, seconda istanza dello stesso PC, hash pre-commit economico, before-image non cachata su errore transitorio.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class WorkflowRevisioneSecondoGiroTests : IDisposable
{
    public void Dispose()
    {
        SharedWorkflowTransactionGuard.ProvaSincronizzazione = SharedWorkflowTransactionGuard.ProvaSincronizzazionePredefinita;
        SharedWorkflowTransactionGuard.MarkerMaxAge = TimeSpan.FromMinutes(15);
        SharedWorkflowTransactionGuard.GraziaMarkerIllegibile = TimeSpan.FromMinutes(10);
        SharedWorkflowTransactionGuard.MtimeRecenteMinimo = TimeSpan.FromMinutes(2);
        SharedWorkflowTransactionGuard.EtaMarkerSenzaAltriPeer = TimeSpan.FromMinutes(45);
        SharedWorkflowTransactionGuard.EtaMarkerSenzaHandshake = TimeSpan.FromHours(12);
        WorkflowTransactionService.MarkerWriteTestHook = null;
        WorkflowTransactionService.WorkflowTransaction.AttesaConfermaAssenzaMarker = TimeSpan.FromSeconds(1);
        WorkflowTransactionService.WorkflowTransaction.LeggiBackupPerMarker = File.ReadAllBytes;
        SyncHandshake.ImpostaReportPerTest(null, null);
    }

    private static WorkflowTransactionMarker MarkerGrezzo(Guid id, string deviceId, DateTime startedUtc, DateTime heartbeatUtc) => new()
    {
        Id = id, DeviceId = deviceId, Device = "ALTRO-PC", MachineName = "ALTRO-PC", Description = "salvataggio",
        StartedUtc = startedUtc, HeartbeatUtc = heartbeatUtc, LeaseSeconds = 180, SchemaVersion = 2, Phase = "Active",
        Entries = new List<WorkflowTransactionMarkerEntry>()
    };

    private static (Guid Id, byte[] TcBefore, byte[] NcBefore) TornPair(ChaosEnv env)
    {
        env.SeedForeignLedger();
        var tcBefore = File.ReadAllBytes(env.TcPath(0)); var ncBefore = File.ReadAllBytes(env.NcPath(0));
        var id = ChaosCrashTests.Fabricate(env, "afterCapture2");
        env.MakeOwnerForeign(id, 30);
        return (id, tcBefore, ncBefore);
    }

    // ------------------------------------------------------------------ punto 2: soglia senza altri peer

    // Fix D1: il vecchio contratto (3 parametri) ammetteva la soglia ridotta con il solo "nessun altro peer"; ora serve anche lo stato OneDrive
    // locale sano (quinta colonna: statoLocaleSano). Con stato locale NON sano resta sempre la soglia di 12 h.
    [Theory]
    [InlineData(10, true, false, true, false)]       // 10 min: troppo presto in ogni caso
    [InlineData(60, true, false, true, true)]        // nessun altro PC, nessun upload pendente, stato locale sano: basta ~45 min
    [InlineData(60, true, false, false, false)]      // OneDrive in pausa/offline qui: "Attive == 0" non prova nulla -> si resta a 12 h
    [InlineData(60, false, false, true, false)]      // altri PC attivi: l'handshake potrebbe ancora arrivare -> si resta a 12 h
    [InlineData(60, true, true, true, false)]        // upload pendente: non si accorcia
    [InlineData(13 * 60, false, true, true, true)]   // oltre 12 h vale sempre
    [InlineData(13 * 60, false, true, false, true)]  // ... anche con stato locale non sano
    public void P2_SogliaRidottaSoloSenzaAltriPeerENessunUploadPendenteEStatoLocaleSano(int minuti, bool nessunPeer, bool pendenti, bool statoSano, bool atteso) =>
        Assert.Equal(atteso, SharedWorkflowTransactionGuard.EtaSufficienteSenzaHandshake(TimeSpan.FromMinutes(minuti), nessunPeer, pendenti, statoSano));

    [Fact]
    public void P2_NessunAltroPeerAttivo_SoloConHandshakeRecenteSenzaPostazioniAttive()
    {
        SyncHandshake.ImpostaReportPerTest(null, null);   // un altro test dello stesso processo puo' aver lasciato un report
        Assert.False(SharedWorkflowTransactionGuard.NessunAltroPeerAttivo());   // nessun report: non si sa

        SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.NessunaPostazione, 3, []), DateTime.UtcNow);
        Assert.True(SharedWorkflowTransactionGuard.NessunAltroPeerAttivo());

        SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.NessunaPostazione, 3, []), DateTime.UtcNow.AddHours(-1));
        Assert.False(SharedWorkflowTransactionGuard.NessunAltroPeerAttivo());   // report vecchio

        var attiva = new HandshakePostazione("pc-b", "B", DateTime.UtcNow, Attiva: true, HaConfermatoMiaSequenza: false, HoRicevutoSuaSequenza: true);
        SyncHandshake.ImpostaReportPerTest(new HandshakeReport(StatoHandshake.InAttesa, 3, [attiva]), DateTime.UtcNow);
        Assert.False(SharedWorkflowTransactionGuard.NessunAltroPeerAttivo());   // un altro PC e' attivo
    }

    private static StorageHealthService Servizio(ChaosEnv env, string local) =>
        new(() => new StorageHealthSource(env.Root), new StorageHealthOptions { LocalBaseDirectory = local, CatalogRefresh = TimeSpan.Zero });

    [Fact]
    public async Task P2_AzioneGuidata_Master_RipristinaLaTransazioneAbbandonata_ConHashAuditEEvidenza()
    {
        using var env = new ChaosEnv(901, 1);
        var (id, tcBefore, ncBefore) = TornPair(env);
        env.AdvanceMinutes(10);   // marker fermo da > lease e mtime non piu' "recente"
        var local = Path.Combine(Path.GetTempPath(), "TestLoom_SG_" + Guid.NewGuid().ToString("N"));
        using var s = Servizio(env, local);
        try
        {
            var elenco = await s.ListAbandonedTransactionsAsync();
            var info = Assert.Single(elenco);
            Assert.Equal(id, info.Id);
            Assert.Equal("Partial", info.Verdict);

            var audit = new List<(string Azione, string Target, string Dettagli)>();
            var rifiutata = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => false, (a, t, d) => audit.Add((a, t, d)));
            Assert.False(rifiutata.Restored);                       // non Master: nulla
            Assert.Empty(audit);
            Assert.True(File.Exists(env.MarkerPath(id)));

            var r = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => true, (a, t, d) => audit.Add((a, t, d)));

            Assert.True(r.Restored, r.Message);
            Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
            Assert.Equal(ncBefore, File.ReadAllBytes(env.NcPath(0)));
            Assert.False(File.Exists(env.MarkerPath(id)));
            Assert.True(File.Exists(Path.Combine(env.Root, "_ditm", "quarantine", "transactions", $"{id:N}.json")));
            var (azione, target, dettagli) = Assert.Single(audit);
            Assert.Equal("RipristinaTransazioneAbbandonata", azione);
            Assert.Equal(id.ToString("N"), target);
            Assert.Contains("ripristinati", dettagli);
        }
        finally { try { Directory.Delete(local, true); } catch { } }
    }

    [Fact]
    public async Task P2_AzioneGuidata_MaiForzata_MarkerVivoFileModificatiDaAltriORicevutaNonCertificata()
    {
        using var env = new ChaosEnv(902, 1);
        var (id, _, _) = TornPair(env);
        var local = Path.Combine(Path.GetTempPath(), "TestLoom_SG_" + Guid.NewGuid().ToString("N"));
        using var s = Servizio(env, local);
        try
        {
            // 1) battito fresco (proprietario vivo): rifiutato.
            var m = env.ReadMarker(id); m.HeartbeatUtc = DateTime.UtcNow; env.WriteMarker(m);
            var viva = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => true);
            Assert.False(viva.Restored);

            // 2) un altro PC ha toccato un file dopo la transazione: nessuna sovrascrittura.
            m.HeartbeatUtc = DateTime.UtcNow.AddMinutes(-30); env.WriteMarker(m);
            env.AdvanceMinutes(10);
            var altrui = Encoding.UTF8.GetBytes("{ \"lavoro\": \"di un altro PC\" }");
            File.WriteAllBytes(env.TcPath(0), altrui);
            var r = await s.RestoreAbandonedTransactionAsync(id, "Mario", () => true);
            Assert.False(r.Restored);
            Assert.Equal(altrui, File.ReadAllBytes(env.TcPath(0)));
            Assert.True(File.Exists(env.MarkerPath(id)), "senza prova il marker non viene toccato");
        }
        finally { try { Directory.Delete(local, true); } catch { } }
    }

    // ------------------------------------------------------------------ punto 3: placeholder / radice non raggiungibile

    [Fact]
    public void P3_MarkerPlaceholderNonIdratato_NonVieneMessoInQuarantena_FinoAIdratazione()
    {
        using var env = new ChaosEnv(911, 1);
        env.SeedForeignLedger();
        Directory.CreateDirectory(env.MarkersDir);
        var id = Guid.NewGuid();
        var file = env.MarkerPath(id);
        File.WriteAllBytes(file, []);                                  // contenuto non leggibile come marker
        File.SetAttributes(file, FileAttributes.Offline);               // placeholder non idratato

        Assert.True(env.GuardBlocks(out var msg));
        Assert.Contains("segnaposto", msg);                              // l'utente sa che si sta aspettando il download
        env.AdvanceMinutes(30);                                          // ben oltre GraziaMarkerIllegibile (10 min)
        Assert.True(env.GuardBlocks(out _));
        Assert.True(File.Exists(file), "un placeholder non idratato non va cancellato: la cancellazione si propagherebbe al cloud");
        Assert.Empty(Directory.GetFiles(Path.Combine(env.Root, "_ditm"), "unreadable-*", SearchOption.AllDirectories));

        // Idratato (ma ancora illeggibile): l'osservazione riparte da zero e solo DOPO la finestra scatta la quarantena con evidenza.
        File.SetAttributes(file, FileAttributes.Normal);
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(5);
        Assert.True(env.GuardBlocks(out _));
        env.AdvanceMinutes(12);
        Assert.False(env.GuardBlocks(out var dopo), dopo);
        Assert.False(File.Exists(file));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(env.Root, "_ditm", "quarantine", "transactions"), "unreadable-*"));
    }

    [Fact]
    public void P3_QuarantenaDiretta_DiUnPlaceholder_ERifiutataAnchePerUnChiamanteDirettoDelResolver()
    {
        using var env = new ChaosEnv(912, 1);
        Directory.CreateDirectory(env.MarkersDir);
        var file = env.MarkerPath(Guid.NewGuid());
        File.WriteAllBytes(file, []);
        File.SetAttributes(file, FileAttributes.Offline);

        var ok = ForeignTransactionResolver.QuarantineUnreadableMarker(env.Paths, file, ForeignTransactionResolver.ImprontaFile(file), "test");

        Assert.False(ok);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void P3_RadiceNonRaggiungibile_ENonUnMarkerIllegibileDaCancellare()
    {
        var inesistente = new DataPaths(Path.Combine(Path.GetTempPath(), "TestLoom_inesistente_" + Guid.NewGuid().ToString("N")));
        var motivo = SharedWorkflowTransactionGuard.MotivoAttesaMarkerIllegibile(inesistente, Path.Combine(inesistente.Root, "_ditm", "transactions", "x.pending.json"));
        Assert.NotNull(motivo);
    }

    [Fact]
    public void P3_FileDellaTransazioneNonIdratati_NessunRipristinoNeQuarantena_FinoAIdratazione()
    {
        using var env = new ChaosEnv(913, 1);
        var (id, tcBefore, _) = TornPair(env);
        File.SetAttributes(env.NcPath(0), FileAttributes.Offline);       // un file coinvolto e' un placeholder da scaricare

        env.AdvanceMinutes(125);
        Assert.True(env.GuardBlocks(out var msg));
        Assert.True(File.Exists(env.MarkerPath(id)), "stato dei file non valutabile: il marker resta, nessuna cancellazione verso il cloud");
        Assert.NotEqual(tcBefore, File.ReadAllBytes(env.TcPath(0)));       // nessun ripristino parziale

        File.SetAttributes(env.NcPath(0), FileAttributes.Normal);
        env.DriveGuardUntilClear(125);
        Assert.False(File.Exists(env.MarkerPath(id)));
        Assert.Equal(tcBefore, File.ReadAllBytes(env.TcPath(0)));
    }

    // ------------------------------------------------------------------ punto 4: marker perso solo con conferma e radice raggiungibile

    [Fact]
    public void P4_RadiceTemporaneamenteIrraggiungibile_NonDichiaraIlMarkerPerso()
    {
        using var env = new ChaosEnv(921, 1);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "disconnessione-smb");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        var spostata = env.Root + "_away";

        Directory.Move(env.Root, spostata);                               // la share sparisce per un attimo
        try { tx.EseguiBattitoPeriodico(); }
        finally { Directory.Move(spostata, env.Root); }

        Assert.False(tx.MarkerPerso);                                      // prima del fix: File.Exists=false -> _markerLost
        Assert.True(File.Exists(env.MarkerPath(id)));
        tx.EseguiBattitoPeriodico();
        Assert.False(tx.MarkerPerso);
        tx.Commit();
    }

    [Fact]
    public void P4_AssenzaTransitoria_ChesiRisolveDuranteLaConferma_NonDichiaraIlMarkerPerso()
    {
        using var env = new ChaosEnv(922, 1);
        WorkflowTransactionService.WorkflowTransaction.AttesaConfermaAssenzaMarker = TimeSpan.FromMilliseconds(600);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "sostituzione-onedrive");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();
        var bytes = File.ReadAllBytes(env.MarkerPath(id));
        File.Delete(env.MarkerPath(id));
        var ripristino = Task.Run(async () => { await Task.Delay(150); File.WriteAllBytes(env.MarkerPath(id), bytes); });

        tx.EseguiBattitoPeriodico();
        ripristino.Wait();

        Assert.False(tx.MarkerPerso);
        Assert.True(File.Exists(env.MarkerPath(id)));
    }

    [Fact]
    public void P4_AssenzaConfermataDueVolteConRadiceRaggiungibile_E_MarkerPerso()
    {
        using var env = new ChaosEnv(923, 1);
        WorkflowTransactionService.WorkflowTransaction.AttesaConfermaAssenzaMarker = TimeSpan.FromMilliseconds(50);
        using var tx = WorkflowTransactionService.Begin(env.Paths, "cancellato-davvero");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        File.Delete(env.MarkerPath(env.CurrentMarkerId()));

        tx.EseguiBattitoPeriodico();

        Assert.True(tx.MarkerPerso);
        Assert.Throws<WorkspaceRootChangedException>(() => tx.Commit());
    }

    // ------------------------------------------------------------------ punto 9: seconda istanza dello stesso PC

    [Fact]
    public void P9_StessoDeviceConBattitoFresco_NonEScaduto_NeBloccaLaRecovery_AnchePassatoIlLimiteAssoluto()
    {
        using var env = new ChaosEnv(931, 1);
        env.SeedForeignLedger();
        var id = Guid.NewGuid();
        var locale = DeviceIdentityService.GetOrCreate();
        // Altra istanza dello stesso PC (stesso DeviceId, p.es. RDP): non e' in _attive qui, battito fresco, avviata 20 min fa.
        env.WriteMarker(MarkerGrezzo(id, locale, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow));

        Assert.True(env.ReadBlocks(out _), "transazione viva dell'altra istanza: la lettura resta nella breve finestra di commit");
        var ex = Assert.Throws<IOException>(() => SharedWorkflowTransactionGuard.EnsureRecoveryMarkerNotLive(env.Paths, id, locale));
        Assert.Contains("ancora attivo", ex.Message);                     // RecoverPending non deve fare rollback della tx dell'altra istanza

        // Battito fermo (oltre il lease): scaduto come sempre.
        env.WriteMarker(MarkerGrezzo(id, locale, DateTime.UtcNow.AddMinutes(-60), DateTime.UtcNow.AddMinutes(-30)));
        SharedWorkflowTransactionGuard.EnsureRecoveryMarkerNotLive(env.Paths, id, locale);
    }

    [Fact]
    public void P9_AltroDeviceConBattitoFresco_OltreIlLimiteAssoluto_RestaScaduto()
    {
        using var env = new ChaosEnv(932, 1);
        env.SeedForeignLedger();
        var id = Guid.NewGuid();
        env.WriteMarker(MarkerGrezzo(id, ChaosEnv.Foreign, DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow));
        Assert.False(env.ReadBlocks(out _));                              // il limite assoluto vale ancora per i PC diversi
    }

    // ------------------------------------------------------------------ punto 10: pre-commit economico

    [Fact]
    public void P10_PreCommit_NonRifaGliHash_SeLunghezzaEMtimeSonoQuelliDellaNostraScrittura()
    {
        using var env = new ChaosEnv(941, 1);
        var tx = WorkflowTransactionService.Begin(env.Paths, "hash-economico");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = env.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "nuovo", RevisioneDati = 2 });
        var prima = WorkflowTransactionService.WorkflowTransaction.VerificheHashAnteCommit;

        tx.Commit();
        tx.Dispose();

        Assert.Equal(prima, WorkflowTransactionService.WorkflowTransaction.VerificheHashAnteCommit);
        Assert.Equal("nuovo", env.ReadTc(0)!.Descrizione);
    }

    [Fact]
    public void P10_PreCommit_SeIlFileEStatoRiscritto_RifaLHash_ERifiutaIlContenutoDiverso()
    {
        using var env = new ChaosEnv(942, 1);
        var tx = WorkflowTransactionService.Begin(env.Paths, "hash-rifatto");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        JsonIo.WriteAtomic(env.TcPath(0), new TestCase { Uid = env.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "nuovo", RevisioneDati = 2 });
        var scritto = File.ReadAllBytes(env.TcPath(0));

        // Stessi byte riscritti da un altro PC (mtime diverso): l'hash viene rifatto e coincide -> commit ok.
        Thread.Sleep(30);
        File.WriteAllBytes(env.TcPath(0), scritto);
        var prima = WorkflowTransactionService.WorkflowTransaction.VerificheHashAnteCommit;
        tx.Commit();
        tx.Dispose();
        Assert.Equal(prima + 1, WorkflowTransactionService.WorkflowTransaction.VerificheHashAnteCommit);

        // Contenuto diverso: commit rifiutato.
        using var env2 = new ChaosEnv(943, 1);
        var tx2 = WorkflowTransactionService.Begin(env2.Paths, "hash-diverso");
        WorkflowTransactionService.ProtectFile(env2.TcPath(0));
        JsonIo.WriteAtomic(env2.TcPath(0), new TestCase { Uid = env2.ReadTc(0)!.Uid, Id = ChaosEnv.TcId(0), Componente = "ECM", Descrizione = "nuovo", RevisioneDati = 2 });
        Thread.Sleep(30);
        File.WriteAllBytes(env2.TcPath(0), Encoding.UTF8.GetBytes("{ \"altro\": true }"));
        Assert.Throws<IOException>(() => tx2.Commit());
        try { tx2.Dispose(); } catch (IOException) { /* rollback bloccato: il file e' di un altro PC, non si sovrascrive */ }
    }

    // ------------------------------------------------------------------ punto 12: before-image non cachata su errore transitorio

    [Fact]
    public void P12_ErroreTransitorioNellaLetturaDelBackup_NonOmetteLaBeforeImagePerTuttaLaTransazione()
    {
        using var env = new ChaosEnv(951, 1);
        var chiamate = 0;
        WorkflowTransactionService.WorkflowTransaction.LeggiBackupPerMarker = p =>
        {
            if (Interlocked.Increment(ref chiamate) == 1) throw new IOException("sharing violation simulata");
            return File.ReadAllBytes(p);
        };
        using var tx = WorkflowTransactionService.Begin(env.Paths, "before-image-transitoria");
        WorkflowTransactionService.ProtectFile(env.TcPath(0));
        var id = env.CurrentMarkerId();

        var primo = env.ReadMarker(id).Entries!.Single();
        Assert.Equal(true, primo.BeforeImageOmitted);                      // questo giro e' fallito
        Assert.Null(primo.BeforeImageBase64);

        tx.EseguiBattitoPeriodico();                                       // prossimo aggiornamento: ritenta

        var dopo = env.ReadMarker(id).Entries!.Single();
        Assert.False(string.IsNullOrEmpty(dopo.BeforeImageBase64));         // prima del fix: null cachato -> omessa per sempre
        Assert.Null(dopo.BeforeImageOmitted);
    }
}
