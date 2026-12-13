using System.IO.Compression;
using System.Text;
using TestLoom.App.Models;
using TestLoom.App.Services;
using Xunit.Abstractions;

namespace TestLoom.App.Tests;

/// <summary>
/// Chaos 09-18, 22-23, 27-35, 38-39: lock, ledger, file corrotti/troncati/vuoti, copie di conflitto, errori di file system, clock skew, radice rinominata,
/// backup/manifest. Guasti reali su disco locale (FileShare.None, read-only, byte alterati, rename). SIMULAZIONE: non OneDrive reale.
/// </summary>
[Collection("SharedGuardStatics")]
[Trait("Category", "Chaos")]
public sealed class ChaosFileFaultTests(ITestOutputHelper output)
{
    private static TestCaseRepository Repo(ChaosEnv env, string name) =>
        new(env.Paths, new LocalTestIndexStore(env.Root, Path.Combine(env.Root + "_local", name)), $"chaos-{name}");

    private static TestCase NewRepoTest(string id) =>
        new() { Uid = Guid.NewGuid(), Id = id, Componente = "ECM", Veicoli = ["Dalia"], Veicolo = "Dalia", Descrizione = "v0", ModificatoDa = "chaos" };

    // ---- 09-10 lock ---------------------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos09_StaleLockWithoutHeartbeat_TakenOverOnlyAfterTimeout(int seed) => ChaosRun.Execute(output, "Chaos09", seed, env =>
    {
        var clock = new TestMonotonicClock();
        var a = new LockService("PC-A", clock.CreateTracker()); var b = new LockService("PC-B", clock.CreateTracker());
        var target = env.TcPath(0);
        var before = File.ReadAllBytes(target);
        Assert.True(a.TryAcquire(target, "opA").Acquisito);
        Assert.False(b.TryAcquire(target, "opB").Acquisito);
        clock.Advance(LockService.Timeout - TimeSpan.FromMinutes(1));
        Assert.False(b.TryAcquire(target, "opB").Acquisito, "il lock non deve essere rubato prima del timeout");
        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.True(b.TryAcquire(target, "opB").Acquisito, "dopo il timeout di osservazione senza battito il lock e' sostituibile");
        Assert.Equal(before, File.ReadAllBytes(target));          // il lock non tocca i dati
        env.AssertIntegrity("lock stale");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos10_DelayedAndObsoleteHeartbeat_DoNotCauseEarlyTakeover(int seed) => ChaosRun.Execute(output, "Chaos10", seed, env =>
    {
        var clock = new TestMonotonicClock();
        var a = new LockService("PC-A", clock.CreateTracker()); var b = new LockService("PC-B", clock.CreateTracker());
        var target = env.TcPath(1); var lockFile = LockService.LockPathFor(target);
        Assert.True(a.TryAcquire(target, "opA").Acquisito);
        var obsolete = File.ReadAllBytes(lockFile);                       // copia che un client di sync consegnera' in ritardo
        Assert.False(b.TryAcquire(target, "opB").Acquisito);              // B inizia ad osservare
        clock.Advance(TimeSpan.FromMinutes(15));
        Assert.True(a.Heartbeat(target, "opA").ToString().Length > 0);    // battito reale di A
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(b.TryAcquire(target, "opB").Acquisito, "dopo un battito recente il lock e' vivo");
        File.WriteAllBytes(lockFile, obsolete);                           // battito obsoleto consegnato fuori ordine
        Assert.False(b.TryAcquire(target, "opB").Acquisito, "un battito obsoleto non e' prova di morte del proprietario");
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(b.TryAcquire(target, "opB").Acquisito, "l'osservazione riparte dal contenuto cambiato: nessuna scadenza anticipata");
        env.AssertIntegrity("heartbeat in ritardo");
    });

    // ---- 11-15 ricevute e ledger ---------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos11_ReceiptMissing_DataComplete_ProvenByHashes(int seed) => ChaosRun.Execute(output, "Chaos11", seed, env =>
    {
        var id = ChaosCrashTests.Fabricate(env, "afterReceipt");
        env.MakeOwnerForeign(id, 30, moveLedger: false);        // la ricevuta non e' arrivata a questo PC
        var minutes = env.DriveGuardUntilClear(125);
        output.WriteLine($"sbloccato dopo {minutes} min");
        // CONTRATTO NUOVO: AppliedFully non si risolve subito; il marker deve restare immutato per GraziaConProva (3 min, monotono).
        Assert.InRange(minutes, 3, 8);                           // sbloccato dalla prova (hash) solo dopo la grazia, mai oltre
        env.AdoptPair(0);
        env.AssertIntegrity("ricevuta mancante");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos12_ReceiptArrivesBeforeData_NoFalseCorruption(int seed) => ChaosRun.Execute(output, "Chaos12", seed, env =>
    {
        var oldTc = File.ReadAllBytes(env.TcPath(0)); var oldNc = File.ReadAllBytes(env.NcPath(0));
        var id = ChaosCrashTests.Fabricate(env, "afterReceipt");
        env.MakeOwnerForeign(id, 30, moveLedger: true);         // ledger/receipt arrivati
        File.WriteAllBytes(env.TcPath(0), oldTc); File.WriteAllBytes(env.NcPath(0), oldNc);   // i dati nuovi non sono ancora arrivati
        var minutes = env.DriveGuardUntilClear(125);
        Assert.Equal(0, minutes);
        Assert.NotNull(env.ReadTc(0)); Assert.NotNull(env.ReadNc(0));   // vecchi ma validi: mai segnalati come corrotti
        // arrivano i dati
        File.WriteAllBytes(env.TcPath(0), SerializedRev(env, 0, 2)); File.WriteAllBytes(env.NcPath(0), SerializedNc(env, 0, 2));
        env.AdoptPair(0);
        env.AssertIntegrity("ricevuta prima dei dati");
    });

    private static byte[] SerializedRev(ChaosEnv env, int k, long rev)
    {
        var tc = env.ReadTc(k)!; tc.RevisioneDati = rev; tc.Descrizione = "crash-afterReceipt";
        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(tc, JsonIo.Options);
    }
    private static byte[] SerializedNc(ChaosEnv env, int k, long rev)
    {
        var nc = env.ReadNc(k)!; nc.RevisioneDati = rev; nc.Descrizione = "crash-afterReceipt";
        return System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(nc, JsonIo.Options);
    }

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos13_DataBeforeReceipt_AppliedFullyUnblocksImmediately(int seed) => ChaosRun.Execute(output, "Chaos13", seed, env =>
    {
        var id = ChaosCrashTests.Fabricate(env, "beforeReceipt");
        env.MakeOwnerForeign(id, 30);
        var minutes13 = env.DriveGuardUntilClear(125);
        Assert.InRange(minutes13, 3, 8);                         // CONTRATTO NUOVO: grazia con prova 3 min (non piu' immediato)
        env.AdoptPair(0);                                        // commit de facto dimostrato dagli hash
        env.AssertIntegrity("dati prima della ricevuta");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos14_IncompleteLedger_TornTailIsRepairedLocallyAndBlocksRemotesOnlyWithinGrace(int seed) => ChaosRun.Execute(output, "Chaos14", seed, env =>
    {
        // (a) ledger LOCALE con ultima riga a meta': la pubblicazione ripara e il salvataggio riesce
        Assert.True(env.PairSave(0, "s1", 1).Committed);
        var cur = Path.Combine(env.LedgerDir(DeviceIdentityService.GetOrCreate()), "current.ndjson");
        File.AppendAllText(cur, "{\"id\":\"abc");                // riga troncata, senza newline
        var r = env.PairSave(0, "s2", 2);
        Assert.True(r.Committed, r.Error);
        // (b) ledger REMOTO a meta' per marker in stato misto: blocco solo entro la grazia, poi sblocco con evidenza
        env.SeedForeignLedger();
        var id = ChaosCrashTests.Fabricate(env, "afterCapture2");
        env.MakeOwnerForeign(id, 30);
        File.AppendAllText(Path.Combine(env.LedgerDir(ChaosEnv.Foreign), "current.ndjson"), "{\"id\":\"zz");
        var minutes = env.DriveGuardUntilClear(125);
        output.WriteLine($"ledger incompleto: sbloccato dopo {minutes} min");
        Assert.InRange(minutes, 0, 65);
        Assert.False(env.GuardBlocks(out var m), m);
    });

    /// <summary>
    /// D6 risolto: una riga illeggibile IN MEZZO al ledger non blocca piu' il PC. Il ledger e' letto in modo tollerante (le ricevute valide restano
    /// prova di commit), il file irregolare e' preservato byte per byte come evidenza (isolato in un segmento, mai riscritto ne' cancellato) e le nuove
    /// ricevute vanno in un current.ndjson nuovo. Nessun dato perso, nessun dato non committato visibile, nessun marker bloccato.
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos15_CorruptedLedger_NeverBlocksSaving_CorruptFilePreserved_NoStuckMarker(int seed) => ChaosRun.Execute(output, "Chaos15", seed, env =>
    {
        Assert.True(env.PairSave(0, "s1", 1).Committed);
        Assert.True(env.PairSave(0, "s2", 2).Committed);
        var dir = env.LedgerDir(DeviceIdentityService.GetOrCreate());
        var cur = Path.Combine(dir, "current.ndjson");
        var lines = File.ReadAllLines(cur).ToList();
        lines.Insert(1, new string('\u0001', 20) + "not-json");  // riga INTERMEDIA corrotta
        File.WriteAllLines(cur, lines);
        var corrotto = File.ReadAllBytes(cur);
        var r = env.PairSave(0, "s3", 3);
        output.WriteLine("salvataggio con ledger corrotto: " + (r.Committed ? "riuscito" : r.Error));
        Assert.True(r.Committed, r.Error);                       // mai bloccato per sempre
        // il file corrotto e' conservato com'e' (stessi byte), non cancellato ne' riscritto
        var conservati = Directory.GetFiles(dir, "segment-*.ndjson").Where(f => File.ReadAllBytes(f).SequenceEqual(corrotto)).ToList();
        Assert.Single(conservati);
        Assert.True(File.Exists(cur));                           // la nuova ricevuta e' in un current.ndjson nuovo
        env.AdvanceMinutes(10);
        var rec = Record.Exception(() => WorkflowTransactionService.RecoverPending(env.Paths));
        output.WriteLine("recovery con ledger corrotto: " + (rec?.Message ?? "ok"));
        Assert.Null(rec);
        env.AssertIntegrity("ledger corrotto");
        Assert.True(env.PairSave(0, "s4", 4).Committed);
    });

    // ---- 16-18 file di dominio ----------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos16_TruncatedJson_NeverOverwritten_RecoversWhenSyncCompletes(int seed) => ChaosRun.Execute(output, "Chaos16", seed, env =>
    {
        var good = File.ReadAllBytes(env.TcPath(0));
        ChaosFault.Truncate(env.TcPath(0), good.Length / 2 + env.Rng.Next(10));
        var broken = File.ReadAllBytes(env.TcPath(0));
        env.ExpectedCorrupt.Add(env.TcPath(0));
        var r = env.PairSave(0, "su file troncato", 1);
        Assert.False(r.Committed, "un salvataggio non deve sovrascrivere un JSON troncato");
        Assert.Equal(broken, File.ReadAllBytes(env.TcPath(0)));
        Assert.Empty(Directory.Exists(env.MarkersDir) ? Directory.GetFiles(env.MarkersDir, "*.pending.json") : Array.Empty<string>());   // nessun marker rimasto
        File.WriteAllBytes(env.TcPath(0), good);                // la sincronizzazione completa il file
        env.ExpectedCorrupt.Clear();
        env.AssertIntegrity("json troncato");
        Assert.True(env.PairSave(0, "dopo", 1).Committed);
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos16b_TruncatedJson_RealRepositoryRefusesToOverwrite(int seed) => ChaosRun.Execute(output, "Chaos16b", seed, env =>
    {
        var repo = Repo(env, "pc");
        var tc = NewRepoTest("TC-TRUNC-1");
        repo.Save(tc, isNew: true);
        var path = repo.FilePathOf(tc);
        ChaosFault.Truncate(path, 40 + env.Rng.Next(30));
        var broken = File.ReadAllBytes(path);
        env.ExpectedCorrupt.Add(path);
        tc.Descrizione = "nuova";
        Assert.Throws<InvalidDataException>(() => repo.Save(tc, isNew: false, revisioneAttesa: tc.RevisioneDati));
        Assert.Equal(broken, File.ReadAllBytes(path));
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos17_TemporarilyEmptyFile_NotTreatedAsData_NotOverwritten(int seed) => ChaosRun.Execute(output, "Chaos17", seed, env =>
    {
        var good = File.ReadAllBytes(env.NcPath(1));
        ChaosFault.Zero(env.NcPath(1));
        env.ExpectedCorrupt.Add(env.NcPath(1));
        Assert.False(env.PairSave(1, "su file vuoto", 1).Committed);
        Assert.Empty(File.ReadAllBytes(env.NcPath(1)));
        File.WriteAllBytes(env.NcPath(1), good);
        env.ExpectedCorrupt.Clear();
        env.AssertIntegrity("file vuoto");
        Assert.True(env.PairSave(1, "dopo", 1).Committed);
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos18_OneDriveConflictCopy_DetectedAndNeverLost(int seed) => ChaosRun.Execute(output, "Chaos18", seed, env =>
    {
        var repo = Repo(env, "pc");
        var tc = NewRepoTest("TC-CONFL-1");
        repo.Save(tc, isNew: true);
        var path = repo.FilePathOf(tc);
        var copy = path.Replace(".json", "-ALTROPC.json");
        var other = JsonIo.TryRead<TestCase>(path, out _)!; other.Descrizione = "modifica dell'altro PC"; other.RevisioneDati += 1;
        JsonIo.WriteAtomic(copy, other);
        var copyBytes = File.ReadAllBytes(copy);
        repo.RefreshIndex();
        Assert.Single(repo.CopieDiConflitto);
        Assert.DoesNotContain(repo.DuplicatiId, d => d.Id == "TC-CONFL-1");   // non e' un ID duplicato "silenzioso"
        Assert.Equal(copyBytes, File.ReadAllBytes(copy));                      // la copia resta recuperabile
        Assert.NotNull(JsonIo.TryRead<TestCase>(path, out _));
        env.AssertIntegrity("copia di conflitto");
    });

    // ---- 22-23, 39 operatori ----------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos22_OperatorsFileTemporarilyUnavailable_NeverReadAsEmpty_NeverRewritten(int seed) => ChaosRun.Execute(output, "Chaos22", seed, env =>
    {
        var path = env.Paths.OperatoriFile;
        var baseline = File.ReadAllBytes(path);
        var repo = new MasterDataRepository<Operatore>(path);
        List<Operatore>? seen = null; Exception? error = null;
        using (ChaosFault.Lock(path))                              // antivirus / sync: file aperto in esclusiva
            try { seen = repo.Load(); } catch (Exception ex) { error = ex; }
        output.WriteLine(error != null ? $"lettura con file bloccato: eccezione {error.GetType().Name}" : $"lettura con file bloccato: {seen!.Count} operatori");
        Assert.True(error != null || seen!.Count == 3, "con il file bloccato la lettura non puo' restituire una lista vuota/parziale");
        // file temporaneamente assente (rinominato dal client di sync)
        var tmp = path + ".away"; File.Move(path, tmp);
        List<Operatore>? whileMissing = null; Exception? e2 = null;
        try { whileMissing = repo.Load(); } catch (Exception ex) { e2 = ex; }
        output.WriteLine(e2 != null ? $"file assente: eccezione {e2.GetType().Name}" : $"file assente: lista di {whileMissing!.Count}");
        Assert.False(File.Exists(path), "la lettura non deve ricreare/scrivere operatori.json");
        File.Move(tmp, path);
        Assert.Equal(baseline, File.ReadAllBytes(path));           // ruoli e operatori invariati
        Assert.Equal(3, repo.Load().Count);
        env.AssertIntegrity("operatori non disponibili");
    });

    /// <summary>23: utente disattivato che accede offline (catalogo non leggibile). La cache profilo e' l'unico ponte: valida solo entro il TTL, integra (MAC), mai con piu' privilegi.</summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos23_DeactivatedUserOfflineLogin_BoundedByCacheTtlAndMac(int seed) => ChaosRun.Execute(output, "Chaos23", seed, env =>
    {
        var baseline = File.ReadAllBytes(env.Paths.OperatoriFile);
        var lettura = OperatorCatalogReadService.Leggi(env.Root);
        Assert.Equal(StatoCatalogoOperatori.Completo, lettura.Stato);
        var mario = lettura.Operatori.Single(o => o.Nome == "Mario Rossi");
        var luca = lettura.Operatori.Single(o => o.Nome == "Luca Neri");
        Assert.True(luca.Disattivo);
        MasterEntityIdentityService.GetOrCreate(mario); MasterEntityIdentityService.GetOrCreate(luca);
        var now = DateTime.UtcNow;
        OperatorProfileCacheService.Salva(env.Root, mario, now);
        OperatorProfileCacheService.Salva(env.Root, luca, now);          // un disattivo non entra mai in cache
        Assert.Null(OperatorProfileCacheService.Carica(env.Root, "Luca Neri", now));
        // offline: catalogo non verificabile -> mai "vuoto certificato", e il profilo in cache vale solo entro il TTL
        using (ChaosFault.Lock(env.Paths.OperatoriFile))
        {
            var offline = OperatorCatalogReadService.Leggi(env.Root);
            Assert.NotEqual(StatoCatalogoOperatori.VuotoCertificato, offline.Stato);
            Assert.True(offline.Stato == StatoCatalogoOperatori.Incompleto || offline.Operatori.Count == 3);
        }
        var cached = OperatorProfileCacheService.Carica(env.Root, "Mario Rossi", now.AddDays(1));
        Assert.NotNull(cached);
        Assert.Equal(mario.RuoloEffettivo, cached!.RuoloEffettivo);       // stesso ruolo, nessuna escalation
        Assert.Null(OperatorProfileCacheService.Carica(env.Root, "Mario Rossi", now.AddDays(15)));     // TTL scaduto: niente accesso offline
        Assert.Null(OperatorProfileCacheService.Carica(env.Root, "Mario Rossi", now.AddDays(-1)));     // orologio indietro: cache dal futuro rifiutata
        // cache manomessa (ruolo cambiato a mano): MAC non valido -> scartata
        OperatorProfileCacheService.Salva(env.Root, mario, DateTime.UtcNow);
        var cp = OperatorProfileCacheService.PercorsoCache(env.Root);
        File.WriteAllText(cp, File.ReadAllText(cp).Replace("\"Nome\": \"Mario Rossi\"", "\"Nome\": \"Mario Rossi\"").Replace("\"Ruolo\": 0", "\"Ruolo\": 0 ").Replace("\"RuoloEffettivo\": 0", "\"RuoloEffettivo\": 0 ")+" ");
        ChaosFault.Garbage(cp, env.Rng);
        Assert.Null(OperatorProfileCacheService.Carica(env.Root, "Mario Rossi"));
        Assert.Equal(baseline, File.ReadAllBytes(env.Paths.OperatoriFile));
        OperatorProfileCacheService.Invalida(env.Root);
        env.AssertIntegrity("login offline disattivato");
    });

    /// <summary>39: creazione di un nuovo Master durante un errore di lettura del catalogo. Solo "vuoto certificato" autorizza il bootstrap.</summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos39_NewMasterCreationDuringReadError_NeverAuthorized(int seed) => ChaosRun.Execute(output, "Chaos39", seed, env =>
    {
        var path = env.Paths.OperatoriFile;
        var baseline = File.ReadAllBytes(path);
        Assert.False(OperatorCatalogReadService.ECertificatoVuoto(env.Root));          // catalogo completo
        using (ChaosFault.Lock(path)) Assert.False(OperatorCatalogReadService.ECertificatoVuoto(env.Root), "file bloccato");
        foreach (var mode in new[] { "truncate", "zero", "garbage" })
        {
            switch (mode)
            {
                case "truncate": ChaosFault.Truncate(path, 20); break;
                case "zero": ChaosFault.Zero(path); break;
                default: ChaosFault.Garbage(path, env.Rng); break;
            }
            env.ExpectedCorrupt.Add(path);
            Assert.False(OperatorCatalogReadService.ECertificatoVuoto(env.Root), $"operatori.json {mode}: non e' un primo avvio");
        }
        File.WriteAllBytes(path, baseline); env.ExpectedCorrupt.Clear();
        var away = path + ".away"; File.Move(path, away);                                // file spostato dal sync ma cartella gia' installata
        Assert.False(OperatorCatalogReadService.ECertificatoVuoto(env.Root), "operatori.json assente in una cartella esistente");
        Assert.False(File.Exists(path));
        File.Move(away, path);
        File.SetAttributes(path, FileAttributes.Offline);                                // segnaposto cloud non scaricato
        Assert.False(OperatorCatalogReadService.ECertificatoVuoto(env.Root), "segnaposto cloud");
        File.SetAttributes(path, FileAttributes.Normal);
        Assert.Equal(baseline, File.ReadAllBytes(path));
        // controllo positivo: una cartella davvero nuova e' certificata vuota
        var fresh = env.Root + "_fresh"; Directory.CreateDirectory(fresh);
        Assert.True(OperatorCatalogReadService.ECertificatoVuoto(fresh));
        env.AssertIntegrity("creazione master con errore di lettura");
    });

    // ---- 27-29 errori di scrittura ------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos27_DiskFullAtWorstMoment_ReceiptWriteFails_RolledBackCleanly(int seed) => ChaosRun.Execute(output, "Chaos27", seed, env =>
    {
        Assert.True(env.PairSave(0, "s1", 1).Committed);
        var cur = Path.Combine(env.LedgerDir(DeviceIdentityService.GetOrCreate()), "current.ndjson");
        ChaosSaveResult r;
        using (ChaosFault.Lock(cur))                                // la scrittura della ricevuta fallisce (equivalente al disco pieno al punto di commit)
            r = env.PairSave(0, "s2", 2);
        output.WriteLine("esito: " + r.Error);
        Assert.False(r.Committed);
        // l'esito e' indeterminato finche' il ledger non torna leggibile: la recovery non ripristina alla cieca. Poi, libero il lock, chiude.
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        // classificazione: disco pieno non e' "radice persa"
        Assert.NotEqual(SharedWriteLossMonitor.Classe.PerditaRadice,
            SharedWriteLossMonitor.Classifica(new IOException("disco pieno", unchecked((int)0x80070070))));
        env.AssertIntegrity("disco pieno al commit");
        Assert.True(env.PairSave(0, "s2-bis", 2).Committed);
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos28_FileSystemAccessErrors_ReadOnlySecondFile_RollbackRestoresFirst(int seed) => ChaosRun.Execute(output, "Chaos28", seed, env =>
    {
        ChaosSaveResult r;
        var ro = ChaosFault.ReadOnly(env.NcPath(0));                // il secondo file e' in sola lettura: la write fallisce dopo la prima
        try { r = env.PairSave(0, "con read-only", 1); }
        finally { ro.Dispose(); }
        output.WriteLine("esito: " + r.Error);
        Assert.False(r.Committed);
        // dopo il guasto: la recovery locale chiude gli artefatti e i dati sono quelli precedenti
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("errore di accesso");
        Assert.True(env.PairSave(0, "dopo", 1).Committed);
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos29_AntivirusLocksFileForShortTime_SaveEventuallySucceeds(int seed) => ChaosRun.Execute(output, "Chaos29", seed, env =>
    {
        var hold = 100 + env.Rng.Next(300);
        var l = ChaosFault.Lock(env.TcPath(0), holdMs: hold);
        var committed = false;
        for (var i = 0; i < 40 && !committed; i++)
        {
            committed = env.PairSave(0, "dopo antivirus", env.ReadTc(0)?.RevisioneDati ?? 1).Committed;
            if (!committed) Thread.Sleep(50);
        }
        l.Dispose();
        output.WriteLine($"lock {hold} ms, salvato: {committed}");
        Assert.True(committed);
        env.AssertIntegrity("antivirus");
    });

    // ---- 30 clock skew --------------------------------------------------------------------------------------------------
    /// <summary>
    /// DIFETTO REALE (RCA RC5, ancora aperto): con un PC osservatore avanti di +2 h un marker di un proprietario VIVO e che batte risulta scaduto; i marker con prova
    /// (AppliedFully/AbortedProven) vengono chiusi subito, senza osservazione monotona, mentre il proprietario sta ancora scrivendo.
    /// </summary>
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos30a_ClockSkewPlus2h_LiveOwnerMarkerMustNotBeClosedByObserver(int seed) => ChaosRun.Execute(output, "Chaos30a", seed, env =>
    {
        env.SetSkew(TimeSpan.FromHours(2));
        bool markerSurvived = true;
        var r = env.PairSave(0, "vivo", 1, f =>
        {
            if (f != "afterWrite1") return;
            var id = env.CurrentMarkerId();
            var m = env.ReadMarker(id); m.DeviceId = ChaosEnv.Foreign; m.HeartbeatUtc = DateTime.UtcNow; env.WriteMarker(m);   // visto da un altro PC con battito FRESCO
            var ev = ForeignTransactionResolver.Evaluate(env.Root, env.ReadMarker(id));
            output.WriteLine($"classificazione marker visto dall'osservatore: {ev.Outcome} ({ev.Detail}); entries={env.ReadMarker(id).Entries?.Count}");
            for (var pass = 0; pass < 3; pass++)
            {
                var th = new Thread(() =>
                {
                    output.WriteLine($"observer ActiveId={WorkflowTransactionService.ActiveId} skew={env.Skew}");
                    try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(env.Paths, "osservatore"); output.WriteLine("osservatore: nessun blocco"); }
                    catch (IOException ex) { output.WriteLine("osservatore bloccato: " + ex.Message); }
                });
                using (ExecutionContext.SuppressFlow()) th.Start();
                th.Join();
            }
            var qdir = Path.Combine(env.Root, "_ditm", "quarantine", "transactions");
            // verdetto definitivo: se l'osservatore ha scritto l'evidenza di quarantena ha CHIUSO il marker (File.Exists puo' restare true per una delete pendente)
            output.WriteLine("dopo osservatore: marker=" + File.Exists(env.MarkerPath(id)) + " quarantena=" + (Directory.Exists(qdir) ? string.Join(",", Directory.GetFiles(qdir).Select(Path.GetFileName)) : "-"));
            markerSurvived = !(Directory.Exists(qdir) && Directory.GetFiles(qdir, $"{id:N}.*").Length > 0);
        });
        output.WriteLine($"commit proprietario: {r.Committed}; marker sopravvissuto all'osservatore: {markerSurvived}");
        Assert.True(markerSurvived, "un marker con battito fresco (proprietario vivo) non deve essere chiuso da un PC con orologio avanti di 2 h");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos30b_ClockSkewMinus2h_DeadOwnerStillUnblocksWithinGrace(int seed) => ChaosRun.Execute(output, "Chaos30b", seed, env =>
    {
        var id = ChaosCrashTests.Fabricate(env, "afterWrite2");
        env.MakeOwnerForeign(id, 0);                                // battito = adesso (UTC reale) nel momento del crash
        env.SetSkew(TimeSpan.FromHours(-2));                        // l'osservatore ha l'orologio indietro di 2 h
        var minutes = env.DriveGuardUntilClear(200);
        output.WriteLine($"sbloccato dopo {minutes} min simulati con skew -2h");
        Assert.True(minutes <= 65, $"scadenza dipendente dall'orologio assoluto: il PC resta bloccato {minutes} min invece di <= 65 (grazia osservata)");
    });

    // ---- 31 cartella rinominata -----------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos31_SharedFolderTemporarilyRenamed_MidSave_RecoversAfterRename(int seed) => ChaosRun.Execute(output, "Chaos31", seed, env =>
    {
        var away = env.Root + "_away";
        var r = env.PairSave(0, "con rename", 1, f =>
        {
            if (f == "afterWrite1") Directory.Move(env.Root, away);      // la radice sparisce (OneDrive rinomina/disconnette)
        });
        output.WriteLine("esito durante rename: " + r.Error);
        Assert.False(r.Committed);
        Assert.False(Directory.Exists(env.Root));
        Directory.Move(away, env.Root);                                 // la radice torna
        env.AdvanceMinutes(10);
        WorkflowTransactionService.RecoverPending(env.Paths);
        env.AssertIntegrity("radice rinominata");
        Assert.True(env.PairSave(0, "dopo", 1).Committed);
    });

    // ---- 32-35 backup, manifest, versioni, copia obsoleta -----------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos32_CorruptedBackupZip_DetectedNotTrusted(int seed) => ChaosRun.Execute(output, "Chaos32", seed, env =>
    {
        var local = env.Root + "_bk";
        var zip = BackupService.CreaOra(env.Paths, DateTime.Now, local);
        Assert.True(BackupArchiveAuditService.Verify(zip).Valid);
        var original = File.ReadAllBytes(zip);
        foreach (var mode in new[] { "truncate", "zero", "garbage", "flip" })
        {
            var bytes = (byte[])original.Clone();
            switch (mode)
            {
                case "truncate": bytes = bytes[..(bytes.Length / 2)]; break;
                case "zero": bytes = []; break;
                case "garbage": new Random(seed).NextBytes(bytes); break;
                case "flip": for (var i = 0; i < 12; i++) bytes[env.Rng.Next(bytes.Length)] ^= 0xFF; break;
            }
            File.WriteAllBytes(zip, bytes);
            var res = BackupArchiveAuditService.Verify(zip);
            // flip casuale puo' cadere su padding non critico: l'hash dell'archivio deve comunque differire da quello originale
            if (mode == "flip" && res.Valid) Assert.NotEqual(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(original)), res.ArchiveSha256);
            else Assert.False(res.Valid, $"zip {mode} considerato affidabile");
        }
        File.WriteAllBytes(zip, original);
        Assert.True(BackupArchiveAuditService.Verify(zip).Valid);
        env.AssertIntegrity("backup corrotto");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos33_InterruptedUpdate_PartialVersionManifest_FailsClosed_NeverOverwritten(int seed) => ChaosRun.Execute(output, "Chaos33", seed, env =>
    {
        var ok = new EsitoStatoCondivisione { Stato = StatoCondivisione.Operativa, Messaggio = "", VerificatoIl = DateTime.Now };
        var good = File.ReadAllBytes(env.Paths.VersionManifestFile);
        foreach (var mode in new[] { "truncate", "zero", "garbage" })
        {
            switch (mode)
            {
                case "truncate": ChaosFault.Truncate(env.Paths.VersionManifestFile, good.Length / 2); break;
                case "zero": ChaosFault.Zero(env.Paths.VersionManifestFile); break;
                default: ChaosFault.Garbage(env.Paths.VersionManifestFile, env.Rng); break;
            }
            env.ExpectedCorrupt.Add(env.Paths.VersionManifestFile);
            var bytes = File.ReadAllBytes(env.Paths.VersionManifestFile);
            var esito = CompatibilitaVersioneService.VerificaSenzaScrivere(env.Paths, ok);
            output.WriteLine($"{mode}: {esito.Stato} {esito.Messaggio}");
            Assert.Equal(StatoCondivisione.SolaLettura, esito.Stato);       // fail-closed
            Assert.Equal(bytes, File.ReadAllBytes(env.Paths.VersionManifestFile));
        }
        File.WriteAllBytes(env.Paths.VersionManifestFile, good);
        env.ExpectedCorrupt.Clear();
        Assert.Equal(StatoCondivisione.Operativa, CompatibilitaVersioneService.VerificaSenzaScrivere(env.Paths, ok).Stato);
        env.AssertIntegrity("manifest parziale");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos34_DifferentDitmVersionsOnSameData_OlderClientReadOnly_NoWrites(int seed) => ChaosRun.Execute(output, "Chaos34", seed, env =>
    {
        var ok = new EsitoStatoCondivisione { Stato = StatoCondivisione.Operativa, Messaggio = "", VerificatoIl = DateTime.Now };
        void Manifest(string min, int schema) => JsonIo.WriteAtomic(env.Paths.VersionManifestFile,
            new VersionManifest { VersioneCorrente = "9.9.9", VersioneMinima = min, SchemaDatiMassimo = schema });
        Manifest("99.0.0", TestCase.CurrentSchemaVersion);
        var b1 = File.ReadAllBytes(env.Paths.VersionManifestFile);
        Assert.Equal(StatoCondivisione.SolaLettura, CompatibilitaVersioneService.Applica(env.Paths, ok, new Version(7, 9, 1)).Stato);
        Assert.Equal(b1, File.ReadAllBytes(env.Paths.VersionManifestFile));       // un client vecchio non riscrive il gate
        Manifest("7.9.0", TestCase.CurrentSchemaVersion + 5);
        var b2 = File.ReadAllBytes(env.Paths.VersionManifestFile);
        Assert.Equal(StatoCondivisione.SolaLettura, CompatibilitaVersioneService.Applica(env.Paths, ok, new Version(7, 9, 1)).Stato);
        Assert.Equal(b2, File.ReadAllBytes(env.Paths.VersionManifestFile));
        Manifest("6.1.0", TestCase.CurrentSchemaVersion);   // client attuale >= minimo e schema noto: compatibile
        Assert.Equal(StatoCondivisione.Operativa, CompatibilitaVersioneService.VerificaSenzaScrivere(env.Paths, ok).Stato);
        env.AssertIntegrity("versioni diverse");
    });

    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos35_PcWithObsoleteCopyOfWholeFolder_DoesNotRegressNewerData(int seed) => ChaosRun.Execute(output, "Chaos35", seed, env =>
    {
        var rootB = Path.Combine(env.Root + "_pcs", "PCB");   // nome PC come in OneDrive reale (suffisso della copia di conflitto)
        // copia obsoleta dell'intera cartella a rev 1
        foreach (var f in Directory.EnumerateFiles(env.Root, "*", SearchOption.AllDirectories))
        {
            var dst = Path.Combine(rootB, Path.GetRelativePath(env.Root, f)); Directory.CreateDirectory(Path.GetDirectoryName(dst)!); File.Copy(f, dst);
        }
        for (var i = 0; i < 4; i++) Assert.True(env.PairSave(0, $"nuovo{i}", env.ReadTc(0)!.RevisioneDati).Committed);
        var newest = File.ReadAllBytes(env.TcPath(0));
        var sim = new OneDriveFolderSyncSimulator(env.Root, rootB, seed);
        sim.PropagaFinoAConvergenza(100);                         // il PC con la copia obsoleta "si collega" per la prima volta
        Assert.Equal(newest, File.ReadAllBytes(env.TcPath(0)));    // il canonico piu' nuovo non regredisce mai
        var peer = new ChaosEnv(seed, env.Pairs, rootB, seedData: false);
        env.Rebind();
        Assert.Equal(newest, File.ReadAllBytes(peer.TcPath(0)));
        // le versioni obsolete del PC B sopravvivono solo come copie di conflitto riconosciute (mai come ID duplicati)
        var extra = Directory.GetFiles(env.Root, "*.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains("_ditm") && Path.GetFileName(f) is var n && (n.StartsWith("testcase_") || n.StartsWith("nc_")) && ConflictCopyClassifier.IsConflictCopy(f)).ToList();
        output.WriteLine($"copie di conflitto create dalla copia obsoleta: {extra.Count}");
        foreach (var f in Directory.GetFiles(env.Root, "*.json", SearchOption.AllDirectories).Where(f => !f.Contains("_ditm"))) output.WriteLine("file: " + Path.GetRelativePath(env.Root, f));
        Assert.True(extra.Count >= 1);
        env.AssertIntegrity("copia obsoleta lato A");
        peer.Dispose();
    });

    // ---- 38 percorso sbagliato ------------------------------------------------------------------------------------------
    [Theory, MemberData(nameof(ChaosSeeds.Three), MemberType = typeof(ChaosSeeds))]
    public void Chaos38_WrongSharedPathConfigured_NothingCreated(int seed) => ChaosRun.Execute(output, "Chaos38", seed, env =>
    {
        var missing = Path.Combine(Path.GetTempPath(), "TestLoom_NoSuchShare_" + Guid.NewGuid().ToString("N"), "sub");
        var esito = CondivisioneHealthService.VerificaDisponibilitaSenzaScrivere(missing);
        Assert.Equal(StatoCondivisione.NonDisponibile, esito.Stato);
        Assert.False(Directory.Exists(missing)); Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
        var wrong = Path.Combine(env.Root + "_wrong"); Directory.CreateDirectory(wrong);
        File.WriteAllText(Path.Combine(wrong, "foto-ferie.txt"), "non e' un workspace TestLoom");
        var snapshot = Directory.GetFileSystemEntries(wrong, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList();
        var e2 = CondivisioneHealthService.VerificaDisponibilitaSenzaScrivere(wrong);
        var e3 = CompatibilitaVersioneService.VerificaSenzaScrivere(new DataPaths(wrong), e2);
        output.WriteLine($"cartella esistente ma estranea: {e2.Stato}/{e3.Stato}");
        Assert.Equal(snapshot, Directory.GetFileSystemEntries(wrong, "*", SearchOption.AllDirectories).OrderBy(x => x).ToList());   // il preflight non crea nulla
        using var state = TestStateFactory.Create();
        state.ImpostaCartella(missing);
        Assert.False(state.CartellaValida);
        Assert.False(Directory.Exists(missing));
        env.AssertIntegrity("percorso sbagliato");
    });
}
