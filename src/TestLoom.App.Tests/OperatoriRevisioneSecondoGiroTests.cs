using System.Reflection;
using System.Text.Json.Nodes;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>
/// Revisione di secondo giro, punti 1, 5, 13, 14: cache profilo operatore (chiave locale non decifrabile, TTL/ruoli, migrazione schema 1),
/// operatori.json "[]" stabile, coda OneDrive misurata e conferma del primo Master. File system reale, nessun mock.
/// </summary>
[Collection("OneDriveStatico")]
public sealed class OperatoriRevisioneSecondoGiroTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_OpSG_" + Guid.NewGuid().ToString("N"));
    private DateTime _ora = DateTime.UtcNow;

    public OperatoriRevisioneSecondoGiroTests()
    {
        Directory.CreateDirectory(_dir);
        OperatorCatalogReadService.AzzeraOsservazioniVuoto();
        OperatorCatalogReadService.AdessoUtc = () => _ora;
    }

    public void Dispose()
    {
        OperatorCatalogReadService.AdessoUtc = () => DateTime.UtcNow;
        OperatorCatalogReadService.SogliaStabilita = TimeSpan.FromSeconds(30);
        OperatorCatalogReadService.AzzeraOsservazioniVuoto();
        OneDriveSync.ImpostaMonitorPerTest(null, null);
        OneDriveSyncGate.AzzeraTutto();
        try { Directory.Delete(WorkspaceLocalPaths.GetWorkspaceDirectory(_dir), recursive: true); } catch { }
        try
        {
            foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_dir, true);
        }
        catch { /* best effort */ }
    }

    private static Operatore Op(string nome, RuoloOperatore ruolo)
    {
        var op = TestOperatori.Crea(nome, ruolo);
        MasterEntityIdentityService.GetOrCreate(op);
        return op;
    }

    private string File_Operatori => Path.Combine(_dir, "operatori.json");

    // ------------------------------------------------------------------ punto 1: chiave locale non decifrabile

    [Theory]
    [InlineData(1)]     // troncata
    [InlineData(6)]     // blob DPAPI non valido
    public void P1_ChiaveLocaleEsistenteMaNonDecifrabile_VieneSostituitaUnaVolta_ELaCacheTornaUtilizzabile(int lunghezza)
    {
        var op = Op("Standard Due", RuoloOperatore.Standard);
        OperatorProfileCacheService.Salva(_dir, op);
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);

        var rotta = Enumerable.Range(1, lunghezza).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(chiave, rotta);

        // La vecchia cache non e' piu' verificabile (scartata), ma il salvataggio successivo NON resta bloccato per sempre.
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
        OperatorProfileCacheService.Salva(_dir, op);
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
        var sostituita = File.ReadAllBytes(chiave);
        Assert.NotEqual(rotta, sostituita);

        // Sostituzione UNA volta: i salvataggi successivi riusano la chiave appena creata.
        OperatorProfileCacheService.Salva(_dir, op);
        Assert.Equal(sostituita, File.ReadAllBytes(chiave));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
    }

    [Fact]
    public void P1_SostituzioneDellaChiave_InvalidaLeCacheVecchie_NonSoloQuellaDelProfiloCorrente()
    {
        var a = Op("Standard Due", RuoloOperatore.Standard);
        OperatorProfileCacheService.Salva(_dir, a);
        var cache = OperatorProfileCacheService.PercorsoCache(_dir);
        Assert.True(File.Exists(cache));
        File.WriteAllBytes(OperatorProfileCacheService.PercorsoChiave(_dir), new byte[] { 1, 9, 9, 9 });

        // GetOrCreate sostituisce la chiave e cancella la cache firmata con la vecchia chiave (non verificabile).
        var nuova = OperatorProfileCacheService.LocalKeyStore.GetOrCreate(OperatorProfileCacheService.PercorsoChiave(_dir));
        Assert.Equal(32, nuova.Length);
        Assert.False(File.Exists(cache));
    }

    [Fact]
    public void P1_ErroreTransitorioDiLettura_NonDistruggeUnaChiaveValida()
    {
        var op = Op("Standard Due", RuoloOperatore.Standard);
        OperatorProfileCacheService.Salva(_dir, op);
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);
        var prima = File.ReadAllBytes(chiave);

        using (new FileStream(chiave, FileMode.Open, FileAccess.Read, FileShare.None))   // handle esclusivo: sharing violation
        {
            OperatorProfileCacheService.Salva(_dir, Op("Altro", RuoloOperatore.Viewer));   // non lancia (Salva ingoia), non sostituisce
        }

        Assert.Equal(prima, File.ReadAllBytes(chiave));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));   // la cache firmata con la chiave valida resta valida
    }

    // ------------------------------------------------------------------ punto 13

    [Fact]
    public void P13_CacheScadutaPerTtl_VieneCancellata_MaIlMotivoDiceCheServeAccessoOnline()
    {
        var master = Op("Master Uno", RuoloOperatore.Master);
        var adesso = DateTime.UtcNow;
        OperatorProfileCacheService.Salva(_dir, master, adesso - OperatorProfileCacheService.TtlMaster - TimeSpan.FromHours(1));

        var r = OperatorProfileCacheService.Carica(_dir, "Master Uno", out var esito, adesso);

        Assert.Null(r);
        Assert.Equal(OperatorProfileCacheService.EsitoCache.Scaduta, esito);
        Assert.False(File.Exists(OperatorProfileCacheService.PercorsoCache(_dir)));   // sicurezza invariata: mai accesso offline oltre il TTL

        OperatorProfileCacheService.Carica(_dir, "Master Uno", out var dopo, adesso);
        Assert.Equal(OperatorProfileCacheService.EsitoCache.Assente, dopo);
    }

    [Fact]
    public void P13_RuoloPiuAlto_NonDipendeDallOrdineNumericoDellEnum_TtlDelMasterAnchePerSigilloNonValido()
    {
        var adesso = DateTime.UtcNow;
        // Ruolo dichiarato Master ma sigillo non valido: RuoloEffettivo = Viewer. Il TTL e' quello del ruolo PIU' privilegiato (Master, 3 giorni).
        var finto = TestOperatori.Crea("Finto Master", RuoloOperatore.Viewer);
        finto.Ruolo = RuoloOperatore.Master;
        MasterEntityIdentityService.GetOrCreate(finto);
        OperatorProfileCacheService.Salva(_dir, finto, adesso - TimeSpan.FromDays(5));
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Finto Master", adesso));

        var viewer = Op("Viewer Uno", RuoloOperatore.Viewer);
        OperatorProfileCacheService.Salva(_dir, viewer, adesso - TimeSpan.FromDays(5));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Viewer Uno", adesso));   // 14 giorni per i non elevati
    }

    private static AppState StatoInizializzato(string dir)
    {
        var state = TestStateFactory.Create();
        state.InizializzaCartella(dir);
        return state;
    }

    [Fact]
    public void P13_SessioneScaduta_AppStateSegnalaCheServeAccessoOnline_FinoAUnaLetturaCertificata()
    {
        using var state = StatoInizializzato(_dir);
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(TestOperatori.Crea("Master Uno", RuoloOperatore.Master));
        ops.Add(TestOperatori.Crea("Master Due", RuoloOperatore.Master, "5678"));
        state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Master Due", "5678"));
        Assert.False(state.AccessoOnlineRichiesto);

        // Cache scaduta (Master 3 giorni) e catalogo non leggibile: nessun accesso offline, ma l'utente sa PERCHE'.
        var cached = state.Master.Operatori.Load().Single(o => o.Nome == "Master Due");
        OperatorProfileCacheService.Salva(_dir, cached, DateTime.UtcNow - OperatorProfileCacheService.TtlMaster - TimeSpan.FromHours(2));
        typeof(AppState).GetProperty(nameof(AppState.OperatoreCorrente))!.SetValue(state, null);
        File.Delete(PhaseDMasterBootstrapService.ReadyPath(_dir));
        typeof(AppState).GetMethod("RiallineaOperatoreCorrente", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(state, null);

        Assert.Null(state.OperatoreCorrente);
        Assert.True(state.AccessoOnlineRichiesto);
        Assert.Equal(EsitoRiallineamentoOperatore.NonVerificabile, state.UltimoEsitoOperatore);
        Assert.False(string.IsNullOrWhiteSpace(LocalizationService.Instance.Traduci("SessioneScadutaServeOnline")));
        Assert.NotEqual("SessioneScadutaServeOnline", LocalizationService.Instance.Traduci("SessioneScadutaServeOnline"));
    }

    // schema 1 con chiave locale gia' esistente: migrazione sicura se la cache e' PRECEDENTE alla chiave.
    private const string ChiaveMacLegacyHex = "c4a91e7d03b58f26a1d7e94c5b30f8826e1d9a47b3c50e8f72a6d1b94c0e3f58";

    private void ScriviCacheLegacy(Operatore op, DateTime validatoUtc)
    {
        MasterEntityIdentityService.TryGet(op, out var uid);
        var chiaveWs = WorkspaceLocalPaths.ComputeWorkspaceKey(_dir);
        var testo = string.Join("|", "OperatorProfileCache", 1, chiaveWs, op.Nome, uid.ToString("N"), (int)op.Ruolo, (int)op.RuoloEffettivo,
            op.SigilloRuolo ?? "", validatoUtc.ToUniversalTime().Ticks);
        string mac;
        using (var h = new System.Security.Cryptography.HMACSHA256(Convert.FromHexString(ChiaveMacLegacyHex)))
            mac = Convert.ToHexString(h.ComputeHash(System.Text.Encoding.UTF8.GetBytes(testo)));
        var json = new JsonObject
        {
            ["SchemaVersion"] = 1, ["WorkspaceKey"] = chiaveWs, ["Nome"] = op.Nome, ["Uid"] = uid.ToString(), ["Ruolo"] = (int)op.Ruolo,
            ["RuoloEffettivo"] = (int)op.RuoloEffettivo, ["SigilloRuolo"] = op.SigilloRuolo, ["ValidatoUtc"] = validatoUtc.ToString("O"), ["Mac"] = mac
        };
        var path = OperatorProfileCacheService.PercorsoCache(_dir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, json.ToJsonString());
    }

    [Fact]
    public void P13_CacheSchema1_ConChiaveGiaEsistente_MacValidoEPrecedenteAllaChiave_VieneMigrata_NonScartata()
    {
        var altro = Op("Altro", RuoloOperatore.Viewer);
        OperatorProfileCacheService.Salva(_dir, altro);                       // crea la chiave locale
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);
        File.SetCreationTimeUtc(chiave, DateTime.UtcNow);

        var op = Op("Standard Due", RuoloOperatore.Standard);
        ScriviCacheLegacy(op, DateTime.UtcNow.AddHours(-3));
        File.SetLastWriteTimeUtc(OperatorProfileCacheService.PercorsoCache(_dir), DateTime.UtcNow.AddHours(-2));   // scritta PRIMA della chiave

        var caricata = OperatorProfileCacheService.Carica(_dir, "Standard Due");

        Assert.NotNull(caricata);   // prima del fix: scartata in silenzio
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(OperatorProfileCacheService.PercorsoCache(_dir)))!["SchemaVersion"]!.GetValue<int>());
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
    }

    [Fact]
    public void P13_CacheSchema1_ConChiaveEsistente_ScrittaDopoLaChiave_NonEGenuina_EScartata()
    {
        OperatorProfileCacheService.Salva(_dir, Op("Altro", RuoloOperatore.Viewer));
        File.SetCreationTimeUtc(OperatorProfileCacheService.PercorsoChiave(_dir), DateTime.UtcNow.AddHours(-5));
        var master = Op("Finto Master", RuoloOperatore.Master);
        ScriviCacheLegacy(master, DateTime.UtcNow);                           // forgiata col sorgente DOPO la chiave

        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Finto Master"));
        Assert.False(File.Exists(OperatorProfileCacheService.PercorsoCache(_dir)));
    }

    // ------------------------------------------------------------------ punto 5: operatori.json "[]" stabile

    [Fact]
    public void P5_VuotoValido_ResteraIncompletoFinoAllaStabilita_PoiVuotoCertificatoConSegnale()
    {
        File.WriteAllText(File_Operatori, "[]");
        var t0 = _ora;

        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
        _ora = t0 + TimeSpan.FromSeconds(29);
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);

        _ora = t0 + TimeSpan.FromSeconds(31);
        var stabile = OperatorCatalogReadService.Leggi(_dir);
        Assert.Equal(StatoCatalogoOperatori.VuotoCertificato, stabile.Stato);
        Assert.True(stabile.DaFileVuotoStabile);
        Assert.True(OperatorCatalogReadService.ECertificatoVuoto(_dir));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[{\"Nome\":\"x\"")]
    public void P5_ZeroByteTroncatoCorrotto_RestanoIncompleti_AnchePassatoMoltoTempo(string contenuto)
    {
        File.WriteAllText(File_Operatori, contenuto);
        var t0 = _ora;
        OperatorCatalogReadService.Leggi(_dir);
        _ora = t0 + TimeSpan.FromHours(2);

        var l = OperatorCatalogReadService.Leggi(_dir);

        Assert.Equal(StatoCatalogoOperatori.Incompleto, l.Stato);
        Assert.False(l.DaFileVuotoStabile);
    }

    [Fact]
    public void P5_FileCheCambiaDurantel_Osservazione_RiavviaLaFinestraDiStabilita()
    {
        File.WriteAllText(File_Operatori, "[]");
        var t0 = _ora;
        OperatorCatalogReadService.Leggi(_dir);
        _ora = t0 + TimeSpan.FromSeconds(20);
        File.WriteAllText(File_Operatori, "[ ]");                // contenuto/dimensione diversi: un'altra consegna
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);

        _ora = t0 + TimeSpan.FromSeconds(40);                    // 20 s dall'ultima variazione: ancora instabile
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
        _ora = t0 + TimeSpan.FromSeconds(55);
        Assert.Equal(StatoCatalogoOperatori.VuotoCertificato, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void P5_VuotoValido_ConSegniDiInstallazione_ResteIncompleto()
    {
        File.WriteAllText(File_Operatori, "[]");
        File.WriteAllText(Path.Combine(_dir, "version-manifest.json"), "{}");
        var t0 = _ora;
        OperatorCatalogReadService.Leggi(_dir);
        _ora = t0 + TimeSpan.FromMinutes(5);

        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void P5_VuotoValidoStabile_ConSincronizzazioneNonFerma_ResteIncompleto()
    {
        File.WriteAllText(File_Operatori, "[]");
        var t0 = _ora;
        OperatorCatalogReadService.Leggi(_dir);
        _ora = t0 + TimeSpan.FromMinutes(1);
        OneDriveSyncGate.Blocca(_dir, "test: sincronizzazione in corso");

        var l = OperatorCatalogReadService.Leggi(_dir);

        Assert.Equal(StatoCatalogoOperatori.Incompleto, l.Stato);
        Assert.Contains("sincronizzazione", l.Motivo);
    }

    [Fact]
    public void P5_FirstRun_PrimoMasterSuVuotoStabile_RichiedeConferma_ELasciaAudit()
    {
        File.WriteAllText(File_Operatori, "[]");
        var t0 = _ora;
        OperatorCatalogReadService.Leggi(_dir);                  // prima osservazione: da qui parte la finestra di stabilita'
        using var stato = TestStateFactory.Create();
        var vm = new FirstRunViewModel(stato, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Primo Master", NuovoOperatorePin = "1234" };
        _ora = t0 + TimeSpan.FromSeconds(45);

        // Senza conferma esplicita: nessun operatore creato.
        vm.AggiungiOperatoreCommand.Execute(null);
        Assert.Equal(LocalizationService.Instance.Traduci("PrimoMasterConfermaNecessaria"), vm.MessaggioErrore);
        Assert.Equal("[]", File.ReadAllText(File_Operatori).Trim());

        vm.ConfermaPrimoMaster = true;
        vm.AggiungiOperatoreCommand.Execute(null);

        Assert.Null(vm.MessaggioErrore);
        var creati = new MasterDataRepository<Operatore>(new DataPaths(_dir).OperatoriFile).Load();
        var master = Assert.Single(creati);
        Assert.Equal(RuoloOperatore.Master, master.Ruolo);
        var audit = new SystemAuditService(new DataPaths(_dir)).GetAll(new DataPaths(_dir));
        Assert.Contains(audit, e => e.Azione == "PrimoMasterCreato" && e.Operatore == "Primo Master" && e.Dettagli.Contains("stabile"));
    }

    // ------------------------------------------------------------------ punto 14

    [Fact]
    public void P14_ConfermaPrimoMaster_VieneAzzeratAlCambioCartella()
    {
        using var stato = TestStateFactory.Create();
        var vm = new FirstRunViewModel(stato, () => { }) { Cartella = _dir };
        vm.ConfermaPrimoMaster = true;
        Assert.True(vm.ConfermaPrimoMaster);

        var altra = Path.Combine(_dir, "altra");
        Directory.CreateDirectory(altra);
        vm.Cartella = altra;

        Assert.False(vm.ConfermaPrimoMaster);
    }

    private sealed class AccessoOdFinto : IOneDriveAccesso
    {
        public bool InternetOnline() => true;
        public bool RadiceRaggiungibileScrivibile(string radice) => true;
        public bool EDentroOneDrive(string percorso) => true;
        public bool ClientInEsecuzione() => true;
        public bool AvviaClient() => false;
        public void Scarica(string percorso, CancellationToken ct) { }
        public ScansioneCloud Scansiona(string radice, IReadOnlyCollection<string> percorsiSospetti, CancellationToken ct) => new(0, new List<FileCloud>());
    }

    private sealed class StoreOdFinto : IOneDrivePendenteStore
    {
        public OneDrivePendente? Leggi(string radice) => null;
        public void Salva(string radice, OneDrivePendente pendente) { }
        public void Cancella(string radice) { }
    }

    [Fact]
    public void P14_CodaMisuratadUnAltraCartella_NonBloccaIlBootstrap_QuellaMisurataPerQuestaSi()
    {
        var precedente = OneDriveSync.Servizio;
        try
        {
            var accesso = new AccessoOdFinto();
            OneDriveSync.Servizio = new OneDriveSyncService(accesso, new StoreOdFinto());
            OneDriveSync.ImpostaMonitorPerTest(new OneDriveMonitorContinuo(accesso, new OneDriveMonitorOptions(), () => DateTime.UtcNow), _dir);

            // Valore stantio: misurato per un'altra radice (cartella cambiata / monitor sostituito).
            OneDriveSync.ImpostaCodaPerTest(Path.Combine(Path.GetTempPath(), "TestLoom_altra_radice"), 7);
            Assert.True(OneDriveSync.CodaMisurata);
            Assert.False(OneDriveSync.CodaMisurataPer(_dir));
            Assert.True(OperatorCatalogReadService.SincronizzazioneIdlePerPrimoMaster(_dir).Idle);

            // Misurato davvero per QUESTA radice: blocca.
            OneDriveSync.ImpostaCodaPerTest(_dir, 7);
            Assert.True(OneDriveSync.CodaMisurataPer(_dir));
            var r = OperatorCatalogReadService.SincronizzazioneIdlePerPrimoMaster(_dir);
            Assert.False(r.Idle);
            Assert.Contains("7", r.Motivo);
        }
        finally { OneDriveSync.Servizio = precedente; }
    }
}
