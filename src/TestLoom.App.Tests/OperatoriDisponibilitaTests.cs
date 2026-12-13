using System.Reflection;
using System.Text.Json.Nodes;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>P0 C1/C2/C3: disponibilita' del catalogo operatori a tre stati, primo Master solo su workspace certificato nuovo,
/// sessione locale da cache sigillata. File system reale, nessun mock.</summary>
public sealed class OperatoriDisponibilitaTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_OpDisp_" + Guid.NewGuid().ToString("N"));

    public OperatoriDisponibilitaTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch { /* best effort */ }
        }
    }

    private AppState StatoInizializzato()
    {
        var state = TestStateFactory.Create();
        state.InizializzaCartella(_dir);
        return state;
    }

    private static void Aggiungi(AppState state, string nome, RuoloOperatore ruolo, string pin = "1234")
    {
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(TestOperatori.Crea(nome, ruolo, pin));
        state.Master.Operatori.Save(ops);
    }

    private static void Riallinea(AppState state) =>
        typeof(AppState).GetMethod("RiallineaOperatoreCorrente", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(state, null);

    private static void ImpostaOperatoreCorrenteNullo(AppState state) =>
        typeof(AppState).GetProperty(nameof(AppState.OperatoreCorrente))!.SetValue(state, null);

    private string ReadyPath => PhaseDMasterBootstrapService.ReadyPath(_dir);

    // ---------------------------------------------------------------- catalogo a tre stati

    [Fact]
    public void OperatoriJsonTroncato_EIncompleto_NonPrimoAccesso()
    {
        File.WriteAllText(Path.Combine(_dir, "operatori.json"), "[{\"Nome\":\"Mario Ro");
        var lettura = OperatorCatalogReadService.Leggi(_dir);
        Assert.Equal(StatoCatalogoOperatori.Incompleto, lettura.Stato);
        Assert.Empty(lettura.Operatori);
    }

    [Fact]
    public void OperatoriJsonAssenteConSegniDiInstallazioneEsistente_EIncompleto()
    {
        File.WriteAllText(Path.Combine(_dir, "version-manifest.json"), "{}");
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void OperatoriJsonAssenteConDatiTest_EIncompleto()
    {
        var tc = Path.Combine(_dir, "testcases", "Componente1");
        Directory.CreateDirectory(tc);
        File.WriteAllText(Path.Combine(tc, "testcase_1.json"), "{}");
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void PlaceholderCloudOffline_EIncompleto()
    {
        var master = TestOperatori.Crea("Master Uno", RuoloOperatore.Master);
        File.WriteAllText(Path.Combine(_dir, "operatori.json"), "[]");
        var repo = new MasterDataRepository<Operatore>(Path.Combine(_dir, "operatori.json"));
        repo.Save(new List<Operatore> { master });
        Assert.Equal(StatoCatalogoOperatori.Completo, OperatorCatalogReadService.Leggi(_dir).Stato);

        File.SetAttributes(Path.Combine(_dir, "operatori.json"), FileAttributes.Offline);
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void PhaseD_ReadyMancante_EIncompleto_ENonVuoto()
    {
        using (var state = StatoInizializzato()) Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        Assert.Equal(StatoCatalogoOperatori.Completo, OperatorCatalogReadService.Leggi(_dir).Stato);

        File.Delete(ReadyPath); // ready.json non ancora consegnato da OneDrive
        var lettura = OperatorCatalogReadService.Leggi(_dir);
        Assert.Equal(StatoCatalogoOperatori.Incompleto, lettura.Stato);
        Assert.Empty(lettura.Operatori);
    }

    [Fact]
    public void PhaseD_ManifestMancante_EIncompleto()
    {
        using (var state = StatoInizializzato()) Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        File.Delete(PhaseDMasterJournalService.ManifestPath(_dir));
        Assert.Equal(StatoCatalogoOperatori.Incompleto, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void WorkspaceNuovo_EVuotoCertificato()
    {
        var lettura = OperatorCatalogReadService.Leggi(_dir);
        Assert.Equal(StatoCatalogoOperatori.VuotoCertificato, lettura.Stato);
        Assert.True(OperatorCatalogReadService.ECertificatoVuoto(_dir));
    }

    [Fact]
    public void WorkspaceInizializzatoSenzaOperatori_RestaVuotoCertificato()
    {
        using var state = StatoInizializzato();
        Assert.Equal(StatoCatalogoOperatori.VuotoCertificato, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    // ---------------------------------------------------------------- primo Master

    [Fact]
    public void WorkspaceNuovoCertificato_ConsentePrimoMaster()
    {
        using var state = TestStateFactory.Create();
        // Contratto aggiornato (punto 11): il primo Master richiede la conferma esplicita dell'utente (ConfermaPrimoMaster).
        var vm = new FirstRunViewModel(state, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Primo Master", NuovoOperatorePin = "1234", ConfermaPrimoMaster = true };
        vm.AggiungiOperatoreCommand.Execute(null);

        Assert.Null(vm.MessaggioErrore);
        var creati = new MasterDataRepository<Operatore>(new DataPaths(_dir).OperatoriFile).Load();
        var master = Assert.Single(creati);
        Assert.Equal(RuoloOperatore.Master, master.RuoloEffettivo);
    }

    [Fact]
    public void DueIstanzeCheVedonoElencoVuotoIncompleto_NonCreanoNessunMaster()
    {
        // Consegna parziale: version-manifest.json e' arrivato, operatori.json no. Entrambi i PC vedono "0 operatori".
        File.WriteAllText(Path.Combine(_dir, "version-manifest.json"), "{}");
        using var statoA = TestStateFactory.Create();
        using var statoB = TestStateFactory.Create();
        var vmA = new FirstRunViewModel(statoA, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Operatore A", NuovoOperatorePin = "1111" };
        var vmB = new FirstRunViewModel(statoB, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Operatore B", NuovoOperatorePin = "2222" };

        Parallel.Invoke(
            () => vmA.AggiungiOperatoreCommand.Execute(null),
            () => vmB.AggiungiOperatoreCommand.Execute(null));

        Assert.False(File.Exists(new DataPaths(_dir).OperatoriFile));
        Assert.NotNull(vmA.MessaggioErrore);
        Assert.NotNull(vmB.MessaggioErrore);
        Assert.Equal(LocalizationService.Instance.Traduci("ElencoOperatoriNonDisponibile"), vmA.MessaggioErrore);
        Assert.False(vmA.EPrimoAccesso);
    }

    [Fact]
    public void DueIstanzeSuWorkspaceNuovo_CreanoAlPiuUnMaster()
    {
        using var statoA = TestStateFactory.Create();
        using var statoB = TestStateFactory.Create();
        var vmA = new FirstRunViewModel(statoA, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Operatore A", NuovoOperatorePin = "1111", ConfermaPrimoMaster = true };
        var vmB = new FirstRunViewModel(statoB, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Operatore B", NuovoOperatorePin = "2222", ConfermaPrimoMaster = true };

        Parallel.Invoke(
            () => { try { vmA.AggiungiOperatoreCommand.Execute(null); } catch { } },
            () => { try { vmB.AggiungiOperatoreCommand.Execute(null); } catch { } });

        var lista = new MasterDataRepository<Operatore>(new DataPaths(_dir).OperatoriFile).Load();
        Assert.True(lista.Count(o => o.Ruolo == RuoloOperatore.Master) <= 1);
    }

    // ---------------------------------------------------------------- sessione / cache

    [Fact]
    public void CatalogoNonLeggibile_MantieneLaSessioneDallUltimoProfiloValidato()
    {
        using var state = StatoInizializzato();
        Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        Aggiungi(state, "Standard Due", RuoloOperatore.Standard, "5678");
        Assert.True(state.ImpostaOperatore("Standard Due", "5678"));
        ImpostaOperatoreCorrenteNullo(state); // riavvio: niente profilo in memoria, solo la cache locale

        File.Delete(ReadyPath);
        Riallinea(state);

        Assert.Equal(EsitoRiallineamentoOperatore.NonVerificabile, state.UltimoEsitoOperatore);
        Assert.NotNull(state.OperatoreCorrente);
        Assert.Equal("Standard Due", state.OperatoreCorrente!.Nome);
        Assert.Equal(RuoloOperatore.Standard, state.OperatoreCorrente.RuoloEffettivo);
        Assert.True(state.SessioneVerificataInLocale);
        Assert.Equal("Standard Due", state.Config.OperatoreAttivo);
        Assert.True(string.IsNullOrEmpty(state.OperatoreCorrente.PinHash)); // nessun PIN in cache: nessun nuovo login offline
    }

    [Fact]
    public void OperatoreDisattivato_LetturaCertificata_InvalidaLaCache_ENonDaAccessoOffline()
    {
        using var state = StatoInizializzato();
        Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        Aggiungi(state, "Standard Due", RuoloOperatore.Standard, "5678");
        Assert.True(state.ImpostaOperatore("Standard Due", "5678"));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));

        var ops = state.Master.Operatori.Load();
        ops.Single(o => o.Nome == "Standard Due").Disattivo = true;
        state.Master.Operatori.Save(ops);
        Riallinea(state);

        Assert.Equal(EsitoRiallineamentoOperatore.AssenteCertificato, state.UltimoEsitoOperatore);
        Assert.Null(state.OperatoreCorrente);
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
        Assert.Equal("Standard Due", state.Config.OperatoreAttivo);

        // Poi il catalogo diventa illeggibile: nessun accesso offline per un operatore disattivato.
        File.Delete(ReadyPath);
        Riallinea(state);
        Assert.Null(state.OperatoreCorrente);
        Assert.False(state.SessioneVerificataInLocale);
    }

    [Fact]
    public void CacheScaduta_NonDaSessione()
    {
        var op = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard);
        var adesso = DateTime.UtcNow;
        OperatorProfileCacheService.Salva(_dir, op, adesso - OperatorProfileCacheService.Ttl + TimeSpan.FromHours(1));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due", adesso));

        OperatorProfileCacheService.Salva(_dir, op, adesso - OperatorProfileCacheService.Ttl - TimeSpan.FromHours(1));
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Standard Due", adesso));
    }

    [Fact]
    public void CacheNonEleva_IlRuolo_SigilloNonValidoDiventaViewer()
    {
        var finto = TestOperatori.Crea("Finto Master", RuoloOperatore.Viewer);
        finto.Ruolo = RuoloOperatore.Master; // promozione a mano senza risigillare
        OperatorProfileCacheService.Salva(_dir, finto);
        var caricato = OperatorProfileCacheService.Carica(_dir, "Finto Master");
        Assert.NotNull(caricato);
        Assert.Equal(RuoloOperatore.Viewer, caricato!.RuoloEffettivo);
    }

    [Fact]
    public void CacheNonEleva_IlRuolo_DemozioneCertificataAbbassaLaCache()
    {
        using var state = StatoInizializzato();
        Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        Aggiungi(state, "Promosso", RuoloOperatore.Master, "5678");
        Assert.True(state.ImpostaOperatore("Promosso", "5678"));
        Assert.Equal(RuoloOperatore.Master, OperatorProfileCacheService.Carica(_dir, "Promosso")!.RuoloEffettivo);

        var ops = state.Master.Operatori.Load();
        var p = ops.Single(o => o.Nome == "Promosso");
        p.Ruolo = RuoloOperatore.Standard;
        RuoloSigilloService.Sigilla(p);
        state.Master.Operatori.Save(ops);
        Riallinea(state); // lettura certificata: la cache segue il ruolo piu' basso

        ImpostaOperatoreCorrenteNullo(state);
        File.Delete(ReadyPath);
        Riallinea(state);
        Assert.Equal(RuoloOperatore.Standard, state.OperatoreCorrente!.RuoloEffettivo);
    }

    [Theory]
    [InlineData("Ruolo")]
    [InlineData("RuoloEffettivo")]
    [InlineData("ValidatoUtc")]
    [InlineData("Nome")]
    public void CacheManomessa_ERifiutata(string campo)
    {
        var op = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard);
        OperatorProfileCacheService.Salva(_dir, op);
        var path = OperatorProfileCacheService.PercorsoCache(_dir);
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json[campo] = campo switch
        {
            "Ruolo" or "RuoloEffettivo" => "Master",
            "ValidatoUtc" => DateTime.UtcNow.AddDays(1).ToString("O"),
            _ => "Standard Due"
        };
        File.WriteAllText(path, json.ToJsonString());

        // "Nome" riscritto con lo stesso valore non e' una manomissione: solo gli altri campi cambiano davvero.
        var atteso = campo == "Nome";
        Assert.Equal(atteso, OperatorProfileCacheService.Carica(_dir, "Standard Due") != null);
    }

    [Fact]
    public void CacheNonContienePinNeHash()
    {
        var op = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard, "9876");
        OperatorProfileCacheService.Salva(_dir, op);
        var testo = File.ReadAllText(OperatorProfileCacheService.PercorsoCache(_dir));
        Assert.DoesNotContain(op.PinHash!, testo);
        Assert.DoesNotContain("9876", testo);
        Assert.DoesNotContain("Pin", testo, StringComparison.OrdinalIgnoreCase);
    }
    // ---------------------------------------------------------------- revisione avversariale: punto 11

    [Fact]
    public void Punto11_OperatoriJsonPresenteMaVuoto_NonECertificatoVuoto_NessunSecondoMaster()
    {
        var file = Path.Combine(_dir, "operatori.json");
        foreach (var contenuto in new[] { "[]", "  ", "", "null" })
        {
            File.WriteAllText(file, contenuto);
            var lettura = OperatorCatalogReadService.Leggi(_dir);
            // Prima del fix "[]" senza altri segni di installazione dava VuotoCertificato e abilitava un secondo Master.
            Assert.Equal(StatoCatalogoOperatori.Incompleto, lettura.Stato);
            Assert.False(OperatorCatalogReadService.ECertificatoVuoto(_dir));
        }

        File.WriteAllText(file, "[]");
        using var stato = TestStateFactory.Create();
        var vm = new FirstRunViewModel(stato, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Intruso", NuovoOperatorePin = "1234", ConfermaPrimoMaster = true };
        vm.AggiungiOperatoreCommand.Execute(null);

        Assert.Equal(LocalizationService.Instance.Traduci("ElencoOperatoriNonDisponibile"), vm.MessaggioErrore);
        Assert.Equal("[]", File.ReadAllText(file));       // nessun Master creato
    }

    [Fact]
    public void Punto11_PrimoMaster_SenzaConfermaEsplicita_NonCreaNulla()
    {
        using var stato = TestStateFactory.Create();
        var vm = new FirstRunViewModel(stato, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Primo Master", NuovoOperatorePin = "1234" };

        vm.AggiungiOperatoreCommand.Execute(null);

        Assert.Equal(LocalizationService.Instance.Traduci("PrimoMasterConfermaNecessaria"), vm.MessaggioErrore);
        Assert.False(File.Exists(new DataPaths(_dir).OperatoriFile));
    }

    [Fact]
    public void Punto11_PrimoMaster_ConUnAltroPcAttivoNellaCartella_NonCreaNulla()
    {
        // Handshake: un'altra postazione ha scritto di recente nella cartella (potrebbe star gia' creando il Master).
        new SyncHandshakeService(_dir, "altro-pc-simulato", "Federico").Impulso();
        using var stato = TestStateFactory.Create();
        var vm = new FirstRunViewModel(stato, () => { }) { Cartella = _dir, NuovoOperatoreNome = "Primo Master", NuovoOperatorePin = "1234", ConfermaPrimoMaster = true };

        vm.AggiungiOperatoreCommand.Execute(null);

        Assert.NotNull(vm.MessaggioErrore);
        Assert.Contains("attiva", vm.MessaggioErrore!, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(new DataPaths(_dir).OperatoriFile));
    }

    [Fact]
    public void Punto11_Riverifica_RilegesDavveroIlFile_NonLaListaInMemoria()
    {
        // ECertificatoVuoto/Leggi senza loader vedono SEMPRE il file attuale: un Master comparso dopo la prima lettura invalida il bootstrap.
        Assert.True(OperatorCatalogReadService.ECertificatoVuoto(_dir));
        new MasterDataRepository<Operatore>(Path.Combine(_dir, "operatori.json")).Save(new List<Operatore> { TestOperatori.Crea("Master Altrove", RuoloOperatore.Master) });
        Assert.False(OperatorCatalogReadService.ECertificatoVuoto(_dir));
        Assert.Equal(StatoCatalogoOperatori.Completo, OperatorCatalogReadService.Leggi(_dir).Stato);
    }

    [Fact]
    public void Punto11_CatalogoVuotoCertificato_ConOperatoreGiaValidatoInCache_NonFaLogoutNeInvalida()
    {
        using var state = StatoInizializzato();
        Aggiungi(state, "Master Uno", RuoloOperatore.Master);
        Aggiungi(state, "Standard Due", RuoloOperatore.Standard, "5678");
        Assert.True(state.ImpostaOperatore("Standard Due", "5678"));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));

        // Il catalogo "sparisce" senza alcun altro segno (nessun Phase D, nessun operatori.json): lettura VuotoCertificato.
        Directory.Delete(PhaseDMasterJournalService.PhaseDRoot(_dir), recursive: true);
        foreach (var f in new[] { Path.Combine(_dir, "operatori.json"), Path.Combine(_dir, "version-manifest.json") }) if (File.Exists(f)) File.Delete(f);
        var idFile = WorkspaceIdentityService.SharedIdFile(new DataPaths(_dir)); if (File.Exists(idFile)) File.Delete(idFile);
        Assert.Equal(StatoCatalogoOperatori.VuotoCertificato, OperatorCatalogReadService.Leggi(_dir).Stato);

        Riallinea(state);

        // Prima del fix: AssenteCertificato -> operatore null e cache invalidata (un elenco vuoto "rimuoveva" l'operatore).
        Assert.Equal(EsitoRiallineamentoOperatore.NonVerificabile, state.UltimoEsitoOperatore);
        Assert.NotNull(state.OperatoreCorrente);
        Assert.Equal("Standard Due", state.Config.OperatoreAttivo);
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
    }

    // ---------------------------------------------------------------- revisione avversariale: punto 14

    private const string ChiaveMacLegacyHex = "c4a91e7d03b58f26a1d7e94c5b30f8826e1d9a47b3c50e8f72a6d1b94c0e3f58";

    /// <summary>Scrive una cache nel vecchio formato (schema 1, MAC con la chiave incorporata nel sorgente).</summary>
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
        if (File.Exists(OperatorProfileCacheService.PercorsoChiave(_dir))) File.Delete(OperatorProfileCacheService.PercorsoChiave(_dir));
    }

    [Fact]
    public void Punto14_CacheNuova_UsaUnaChiaveLocaleProtetta_NonQuellaNelSorgente()
    {
        var op = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard);
        MasterEntityIdentityService.GetOrCreate(op);
        OperatorProfileCacheService.Salva(_dir, op);
        var path = OperatorProfileCacheService.PercorsoCache(_dir);
        var chiave = OperatorProfileCacheService.PercorsoChiave(_dir);

        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(path))!["SchemaVersion"]!.GetValue<int>());
        Assert.True(File.Exists(chiave));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));

        // Chi conosce il sorgente non puo' piu' fabbricare una cache valida: un file con la chiave locale perduta/diversa e' scartato.
        File.Delete(chiave);
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Standard Due"));
    }

    [Fact]
    public void Punto14_CacheLegacyEsistente_MigrataInModoTrasparente_ELaFalsificazioneDopoLaMigrazioneNo()
    {
        var op = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard);
        MasterEntityIdentityService.GetOrCreate(op);
        ScriviCacheLegacy(op, DateTime.UtcNow.AddHours(-2));

        var caricata = OperatorProfileCacheService.Carica(_dir, "Standard Due");

        Assert.NotNull(caricata);                                                       // cache esistente ancora valida
        Assert.Equal(2, JsonNode.Parse(File.ReadAllText(OperatorProfileCacheService.PercorsoCache(_dir)))!["SchemaVersion"]!.GetValue<int>());
        Assert.True(File.Exists(OperatorProfileCacheService.PercorsoChiave(_dir)));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due"));      // e resta valida col nuovo formato

        // Dopo la migrazione un file nel vecchio formato (forgiato col sorgente) non e' piu' accettato.
        var chiaveLocale = File.ReadAllBytes(OperatorProfileCacheService.PercorsoChiave(_dir));
        var master = TestOperatori.Crea("Finto", RuoloOperatore.Master);
        MasterEntityIdentityService.GetOrCreate(master);
        ScriviCacheLegacyConChiavePresente(master, chiaveLocale);
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Finto"));
    }

    private void ScriviCacheLegacyConChiavePresente(Operatore op, byte[] chiaveLocale)
    {
        ScriviCacheLegacy(op, DateTime.UtcNow);                                         // (rimuove la chiave: la rimettiamo)
        File.WriteAllBytes(OperatorProfileCacheService.PercorsoChiave(_dir), chiaveLocale);
        // Contratto aggiornato (revisione di secondo giro, punto 13): una cache schema 1 con chiave locale gia' esistente e' accettata (migrata)
        // solo se PRECEDE la chiave. Qui la chiave esiste da prima (creata dalla migrazione precedente) e il file "forgiato" e' scritto dopo.
        File.SetCreationTimeUtc(OperatorProfileCacheService.PercorsoChiave(_dir), DateTime.UtcNow.AddHours(-1));
    }

    [Fact]
    public void Punto14_Master_TtlTreGiorni_Standard_QuattordiciGiorni()
    {
        var adesso = DateTime.UtcNow;
        var master = TestOperatori.Crea("Master Uno", RuoloOperatore.Master);
        var standard = TestOperatori.Crea("Standard Due", RuoloOperatore.Standard);
        MasterEntityIdentityService.GetOrCreate(master); MasterEntityIdentityService.GetOrCreate(standard);

        Assert.Equal(TimeSpan.FromDays(3), OperatorProfileCacheService.TtlPer(RuoloOperatore.Master));
        Assert.Equal(TimeSpan.FromDays(14), OperatorProfileCacheService.TtlPer(RuoloOperatore.Standard));

        OperatorProfileCacheService.Salva(_dir, master, adesso.AddDays(-4));
        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Master Uno", adesso));      // prima del fix: valido fino a 14 giorni
        OperatorProfileCacheService.Salva(_dir, master, adesso.AddDays(-2));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Master Uno", adesso));

        OperatorProfileCacheService.Salva(_dir, standard, adesso.AddDays(-10));
        Assert.NotNull(OperatorProfileCacheService.Carica(_dir, "Standard Due", adesso));
    }

    [Fact]
    public void Punto14_OperatoreDisattivato_NonEntraMaiInCache_NeOffline()
    {
        var disattivo = TestOperatori.Crea("Luca", RuoloOperatore.Standard);
        MasterEntityIdentityService.GetOrCreate(disattivo);
        disattivo.Disattivo = true;

        OperatorProfileCacheService.Salva(_dir, disattivo);

        Assert.Null(OperatorProfileCacheService.Carica(_dir, "Luca"));
        Assert.False(File.Exists(OperatorProfileCacheService.PercorsoCache(_dir)));
    }
}
