using System.Text.Json;
using ClosedXML.Excel;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Collegamento Requisito -> work item Ticketing: parsing/validazione, persistenza compatibile, merge/import-export.</summary>
[Collection("Localization")]
public sealed class RequisitoPolarionCollegamentoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_ReqPol_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;
    private readonly List<AppState> _stati = new();

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        foreach (var s in _stati) { try { s.Dispose(); } catch { } }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private AppState CreaStato(params Requisito[] requisiti)
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        _stati.Add(state);
        var op = TestOperatori.Sigilla(new Operatore { Nome = "Master Pol", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("1234"), ModificatoDa = "Test" });
        var ops = state.Master.Operatori.Load().ToList(); ops.Add(op); state.Master.Operatori.Save(ops);
        Assert.True(state.ImpostaOperatore("Master Pol", "1234"));
        if (requisiti.Length > 0) state.Master.Requisiti.Save(requisiti.ToList());
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        return state;
    }

    private static Requisito Req(string id, string? progetto = null, string? wi = null) => new()
    {
        Id = id, Testo = "Testo " + id, UltimaModifica = DateTime.Now, ModificatoDa = "Test",
        PolarionProgetto = progetto, PolarionWorkItemId = wi
    };

    private string Excel(params string[][] righe)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add("Requisiti");
        var intest = new[] { "Id", "Testo", "Veicolo-componente Extra", "Sottoveicoli Extra", "Ticketing" };
        for (var c = 0; c < intest.Length; c++) ws.Cell(1, c + 1).Value = intest[c];
        for (var r = 0; r < righe.Length; r++)
            for (var c = 0; c < righe[r].Length; c++) ws.Cell(r + 2, c + 1).Value = righe[r][c];
        var p = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".xlsx");
        wb.SaveAs(p);
        return p;
    }

    private static RequisitiViewModel Importa(AppState state, string percorso)
    {
        var vm = new RequisitiViewModel(state, TipoRequisito.Standard);
        vm.IniziaModificaCommand.AttendiModifica();
        vm.ImportaDaExcelCommand.Execute(new ImportExcelRichiesta(percorso, null, 1));
        return vm;
    }

    // ---------- parsing / validazione ----------

    [Theory]
    [InlineData("REQ_PROJ/REQ-123", null, "REQ_PROJ", "REQ-123")]
    [InlineData("  REQ_PROJ / req-9 ", null, "REQ_PROJ", "REQ-9")]
    [InlineData("REQ-77", "REQ_PROJ", "REQ_PROJ", "REQ-77")]
    [InlineData("https://ticketing.example/ticketing/#/project/REQ_PROJ/workitem?id=REQ-5", null, "REQ_PROJ", "REQ-5")]
    [InlineData("https://ticketing.example/ticketing/redirect/project/ALTRO/workitem?foo=1&id=SYS-10", null, "ALTRO", "SYS-10")]
    public void TryParse_FormatiValidi(string testo, string? predefinito, string progetto, string id)
    {
        Assert.True(RequisitoPolarionRegole.TryParse(testo, predefinito, out var link, out var errore));
        Assert.Null(errore);
        Assert.Equal(new RequisitoPolarionLink(progetto, id), link);
    }

    [Theory]
    [InlineData("REQ-77", null, "formato")]          // ID senza progetto e senza predefinito
    [InlineData("1BAD/REQ-1", null, "progetto")]      // il progetto deve iniziare con una lettera
    [InlineData("REQ PROJ/REQ-1", null, "progetto")]
    [InlineData("REQ_PROJ/REQ1", null, "id")]         // manca il numero
    [InlineData("REQ_PROJ/REQ-1/extra", null, "formato")]
    [InlineData("REQ_PROJ/../x-1", null, "formato")]
    public void TryParse_FormatiNonValidi(string testo, string? predefinito, string codiceErrore)
    {
        Assert.False(RequisitoPolarionRegole.TryParse(testo, predefinito, out var link, out var errore));
        Assert.Null(link);
        Assert.Equal(codiceErrore, errore);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void TryParse_TestoVuoto_EquivaleANessunCollegamento(string? testo)
    {
        Assert.True(RequisitoPolarionRegole.TryParse(testo, null, out var link, out var errore));
        Assert.Null(link);
        Assert.Null(errore);
    }

    [Fact]
    public void Di_RichiedeProgettoEIdEntrambiValidi()
    {
        Assert.Null(RequisitoPolarionRegole.Di(null));
        Assert.Null(RequisitoPolarionRegole.Di(Req("R1")));
        Assert.Null(RequisitoPolarionRegole.Di(Req("R1", "REQ_PROJ", null)));
        Assert.Null(RequisitoPolarionRegole.Di(Req("R1", null, "REQ-1")));
        Assert.Null(RequisitoPolarionRegole.Di(Req("R1", "REQ_PROJ", "non valido")));
        Assert.Equal(new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), RequisitoPolarionRegole.Di(Req("R1", " REQ_PROJ ", "req-1")));
    }

    [Fact]
    public void UrlBrowser_SoloHttps_ConIdEscapati()
    {
        var url = RequisitoPolarionRegole.UrlBrowser("https://pol.example:8443/ticketing/rest/v1", new("REQ_PROJ", "REQ-1"));
        Assert.Equal("https://pol.example:8443/ticketing/redirect/project/REQ_PROJ/workitem?id=REQ-1", url!.AbsoluteUri);
        Assert.Null(RequisitoPolarionRegole.UrlBrowser("http://pol.example/ticketing/rest/v1", new("REQ_PROJ", "REQ-1")));
        Assert.Null(RequisitoPolarionRegole.UrlBrowser("", new("REQ_PROJ", "REQ-1")));
        Assert.Null(RequisitoPolarionRegole.UrlBrowser("https://pol.example", new("a/b", "REQ-1")));
    }

    [Fact]
    public void CollegamentiAttivi_EscludeArchiviatiIncompletiEDuplicati()
    {
        var archiviato = Req("R3", "REQ_PROJ", "REQ-3"); archiviato.Archiviata = true;
        var elenco = RequisitoPolarionRegole.CollegamentiAttivi(new[]
        {
            Req("R1", "REQ_PROJ", "REQ-2"), Req("R2", "REQ_PROJ", "REQ-1"), Req("R2b", "req_proj", "req-1"),
            archiviato, Req("R4"), Req("R5", "REQ_PROJ", null)
        });
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "REQ_PROJ/REQ-2" }, elenco.Select(l => l.ToString()).ToArray());
    }

    [Theory]
    [InlineData("Open", PolarionStatoClasse.Aperto)]
    [InlineData("draft", PolarionStatoClasse.Aperto)]
    [InlineData("In Progress", PolarionStatoClasse.InLavorazione)]
    [InlineData("in review", PolarionStatoClasse.InLavorazione)]
    [InlineData("Closed", PolarionStatoClasse.Chiuso)]
    [InlineData("verified", PolarionStatoClasse.Chiuso)]
    [InlineData("approved", PolarionStatoClasse.Chiuso)]
    [InlineData("", PolarionStatoClasse.NonDisponibile)]
    [InlineData(null, PolarionStatoClasse.NonDisponibile)]
    public void Classificatore_StatiPolarion(string? stato, PolarionStatoClasse atteso) =>
        Assert.Equal(atteso, PolarionStatoClassificatore.Classifica(stato));

    // ---------- persistenza compatibile ----------

    [Fact]
    public void Requisito_SenzaCollegamento_NonScriveCampiNelJson_EDatiVecchiSiLeggonoComeNull()
    {
        var json = JsonSerializer.Serialize(Req("R1"), JsonIo.Options);
        Assert.DoesNotContain("Ticketing", json);
        var vecchio = JsonSerializer.Deserialize<Requisito>("{\"Id\":\"R0\",\"Testo\":\"t\",\"ApplicabileBanco\":true}", JsonIo.Options)!;
        Assert.Null(vecchio.PolarionProgetto);
        Assert.Null(vecchio.PolarionWorkItemId);
        Assert.Null(RequisitoPolarionRegole.Di(vecchio));
    }

    [Fact]
    public void Requisito_ConCollegamento_RoundTripJson_EVuotiDiventanoNull()
    {
        var json = JsonSerializer.Serialize(Req("R1", "REQ_PROJ", "REQ-1"), JsonIo.Options);
        var letto = JsonSerializer.Deserialize<Requisito>(json, JsonIo.Options)!;
        Assert.Equal("REQ_PROJ", letto.PolarionProgetto);
        Assert.Equal("REQ-1", letto.PolarionWorkItemId);
        var vuoti = JsonSerializer.Deserialize<Requisito>("{\"Id\":\"R\",\"PolarionProgetto\":\"  \",\"PolarionWorkItemId\":\"\"}", JsonIo.Options)!;
        Assert.Null(vuoti.PolarionProgetto);
        Assert.Null(vuoti.PolarionWorkItemId);
        Assert.DoesNotContain("Ticketing", JsonSerializer.Serialize(vuoti, JsonIo.Options));
    }

    /// <summary>Un client piu vecchio non conosce i campi: li conserva in ExtensionData e li riscrive senza perderli.</summary>
    private sealed class RequisitoVecchioClient : MasterEntity { public string Id { get; set; } = ""; public string Testo { get; set; } = ""; }

    [Fact]
    public void ClientVecchio_ConservaICampiPolarionInExtensionData()
    {
        var json = JsonSerializer.Serialize(Req("R1", "REQ_PROJ", "REQ-1"), JsonIo.Options);
        var vecchio = JsonSerializer.Deserialize<RequisitoVecchioClient>(json, JsonIo.Options)!;
        Assert.NotNull(vecchio.ExtensionData);
        Assert.True(vecchio.ExtensionData!.ContainsKey("PolarionProgetto"));
        var riscritto = JsonSerializer.Serialize(vecchio, JsonIo.Options);
        var nuovo = JsonSerializer.Deserialize<Requisito>(riscritto, JsonIo.Options)!;
        Assert.Equal(new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), RequisitoPolarionRegole.Di(nuovo));
    }

    [Fact]
    public void Repository_SalvaECaricaIlCollegamento_ESenzaCollegamentoRestaInvariato()
    {
        var state = CreaStato(Req("R1", "REQ_PROJ", "REQ-1"), Req("R2"));
        var caricati = state.Master.Requisiti.Load();
        Assert.Equal("REQ_PROJ/REQ-1", RequisitoPolarionRegole.Di(caricati.Single(r => r.Id == "R1"))!.Value.ToString());
        Assert.Null(RequisitoPolarionRegole.Di(caricati.Single(r => r.Id == "R2")));
    }

    // ---------- Excel ----------

    [Fact]
    public void Export_ScriveColonnaPolarion_EImportRoundTrip()
    {
        var file = Path.Combine(_dir, "export.xlsx");
        Directory.CreateDirectory(_dir);
        RequisitiExcelExportService.Esporta(new[] { Req("R1", "REQ_PROJ", "REQ-1"), Req("R2") }, file);
        using var wb = new XLWorkbook(file);
        var ws = wb.Worksheet(RequisitiExcelExportService.NomeFoglio);
        // 7.5.0: A Id, B Testo, C coppie Extra, D sottoveicoli Extra, E Ticketing.
        Assert.Equal("Ticketing", ws.Cell(1, 5).GetString());
        Assert.Equal("REQ_PROJ/REQ-1", ws.Cell(2, 5).GetString());
        Assert.Equal("", ws.Cell(3, 5).GetString());
        Assert.Equal("Id", ws.Cell(1, 1).GetString());
        Assert.Equal("Veicolo-componente Extra", ws.Cell(1, 3).GetString());

        var state = CreaStato();
        var vm = Importa(state, file);
        Assert.False(vm.HaMessaggioErrore, vm.MessaggioErrore);
        Assert.Equal("REQ_PROJ/REQ-1", RequisitoPolarionRegole.Di(vm.Items.Single(x => x.Id == "R1"))!.Value.ToString());
        Assert.Null(RequisitoPolarionRegole.Di(vm.Items.Single(x => x.Id == "R2")));
    }

    [Fact]
    public void Import_FileSenzaColonnaPolarion_NonTocca_IlCollegamentoEsistente()
    {
        var state = CreaStato(Req("R1", "REQ_PROJ", "REQ-1"));
        var vm = Importa(state, Excel(new[] { "R1", "Nuovo testo" }));
        Assert.False(vm.HaMessaggioErrore);
        Assert.Equal("REQ_PROJ/REQ-1", RequisitoPolarionRegole.Di(vm.Items.Single(x => x.Id == "R1"))!.Value.ToString());
    }

    [Fact]
    public void Import_NonSovrascriveUnCollegamentoEsistente_LoAffiancaERiempieQuelloMancante()
    {
        // 7.5.0: collegamenti multipli. Un import non sostituisce mai il collegamento esistente (resta il primo): quello
        // nuovo si AGGIUNGE; su un requisito senza collegamenti diventa il primo.
        var state = CreaStato(Req("R1", "REQ_PROJ", "REQ-1"), Req("R2"));
        var vm = Importa(state, Excel(
            new[] { "R1", "x", "", "", "REQ_PROJ/REQ-99" },
            new[] { "R2", "x", "", "", "ALTRO/SYS-5" }));
        Assert.False(vm.HaMessaggioErrore, vm.MessaggioErrore);
        var r1 = vm.Items.Single(x => x.Id == "R1");
        Assert.Equal("REQ_PROJ/REQ-1", RequisitoPolarionRegole.Di(r1)!.Value.ToString());
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "REQ_PROJ/REQ-99" }, RequisitoPolarionRegole.Tutti(r1).Select(l => l.ToString()).ToArray());
        Assert.Equal("ALTRO/SYS-5", RequisitoPolarionRegole.Di(vm.Items.Single(x => x.Id == "R2"))!.Value.ToString());
    }

    [Fact]
    public void Import_CollegamentoNonValido_BloccaTuttoSenzaModifiche()
    {
        var state = CreaStato(Req("R1"));
        var vm = Importa(state, Excel(
            new[] { "R5", "ok", "", "", "REQ_PROJ/REQ-5" },
            new[] { "R6", "ko", "", "", "REQ_PROJ/non-valido" }));
        Assert.True(vm.HaMessaggioErrore);
        Assert.DoesNotContain(vm.Items, x => x.Id == "R5");
        Assert.DoesNotContain(vm.Items, x => x.Id == "R6");
    }

    // ---------- unione master ----------

    [Fact]
    public void Unisci_ScartatoConCollegamento_LoTrasferisceAllaVoceCorrettaSenzaCollegamento()
    {
        var state = CreaStato(Req("R1", "REQ_PROJ", "REQ-1"), Req("R2"));
        var avvisi = new List<string>();
        MasterUnioneService.Unisci(state, state.Master.Requisiti, "Requisiti", "R1", "R2", r => r.Id, avvisi);
        var rimasto = state.Master.Requisiti.Load().Single(r => r.Id == "R2");
        Assert.Equal("REQ_PROJ/REQ-1", RequisitoPolarionRegole.Di(rimasto)!.Value.ToString());
        Assert.Empty(avvisi);
    }

    [Fact]
    public void Unisci_CollegamentiDiversi_UnioneSenzaDuplicati_IlPrimoDellaVoceCorrettaRestaPrimo_ConAvviso()
    {
        var r1 = Req("R1");
        RequisitoPolarionRegole.ImpostaTutti(r1, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), new RequisitoPolarionLink("REQ_PROJ", "REQ-2") });
        var state = CreaStato(r1, Req("R2", "REQ_PROJ", "REQ-2"));
        var avvisi = new List<string>();
        MasterUnioneService.Unisci(state, state.Master.Requisiti, "Requisiti", "R1", "R2", r => r.Id, avvisi);
        var rimasto = state.Master.Requisiti.Load().Single(r => r.Id == "R2");
        Assert.Equal("REQ_PROJ/REQ-2", RequisitoPolarionRegole.Di(rimasto)!.Value.ToString());
        Assert.Equal(new[] { "REQ_PROJ/REQ-2", "REQ_PROJ/REQ-1" }, RequisitoPolarionRegole.Tutti(rimasto).Select(l => l.ToString()).ToArray());
        Assert.Contains(avvisi, a => a.Contains("Ticketing"));
    }

    // ---------- collegamenti multipli (7.5.0) ----------

    [Fact]
    public void TryParseElenco_SeparatoriPuntoEVirgolaEACapo_DeduplicaEConservaGliErrori()
    {
        Assert.False(RequisitoPolarionRegole.TryParseElenco(" REQ_PROJ/REQ-1 ;req_proj/req-1\nOTHER/SYS-2;;  boh ", null, out var links, out var nonValidi));
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "OTHER/SYS-2" }, links.Select(l => l.ToString()).ToArray());
        Assert.Equal(new[] { "boh" }, nonValidi);
        Assert.True(RequisitoPolarionRegole.TryParseElenco("", null, out var vuoti, out var nessuno));
        Assert.Empty(vuoti); Assert.Empty(nessuno);
        Assert.Equal("A_P/REQ-1; B_P/REQ-2", RequisitoPolarionRegole.FormattaElenco(new[] { new RequisitoPolarionLink("A_P", "REQ-1"), new RequisitoPolarionLink("B_P", "REQ-2") }));
    }

    [Fact]
    public void PolarionTesto_FormatoEParsing_RoundTrip_ConPrimoNegliScalari()
    {
        var r = new Requisito { Id = "R" };
        r.PolarionTesto = "REQ_PROJ/REQ-1; OTHER/SYS-2; https://h/ticketing/#/project/THIRD/workitem?id=T-3";
        Assert.Null(r.PolarionTestoNonValido);
        Assert.Equal("REQ_PROJ", r.PolarionProgetto);
        Assert.Equal("REQ-1", r.PolarionWorkItemId);
        Assert.Equal(2, r.PolarionCollegamentiAggiuntivi!.Count);
        Assert.Equal("REQ_PROJ/REQ-1; OTHER/SYS-2; THIRD/T-3", r.PolarionTesto);
        var copia = new Requisito { Id = "R" };
        copia.PolarionTesto = r.PolarionTesto;
        Assert.Equal(r.PolarionTesto, copia.PolarionTesto);
        r.PolarionTesto = "REQ_PROJ/REQ-1; non valido";
        Assert.Equal("non valido", r.PolarionTestoNonValido);
    }

    [Fact]
    public void Unisci_AggiungeSoloIMancanti_NonRiordinaNeRimuove()
    {
        var r = Req("R", "REQ_PROJ", "REQ-1");
        var aggiunti = RequisitoPolarionRegole.Unisci(r, new[] { new RequisitoPolarionLink("req_proj", "req-1"), new RequisitoPolarionLink("OTHER", "SYS-2") });
        Assert.Equal(new[] { "OTHER/SYS-2" }, aggiunti.Select(l => l.ToString()).ToArray());
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "OTHER/SYS-2" }, RequisitoPolarionRegole.Tutti(r).Select(l => l.ToString()).ToArray());
        Assert.Empty(RequisitoPolarionRegole.Unisci(r, new[] { new RequisitoPolarionLink("OTHER", "SYS-2") }));
    }

    [Fact]
    public void ImpostaTutti_RimuovendoIlPrimo_PromuoveIlSuccessivo_ESoloUnoNonScriveLaLista()
    {
        var r = Req("R");
        RequisitoPolarionRegole.ImpostaTutti(r, new[] { new RequisitoPolarionLink("A_P", "REQ-1"), new RequisitoPolarionLink("B_P", "REQ-2") });
        RequisitoPolarionRegole.ImpostaTutti(r, RequisitoPolarionRegole.Tutti(r).Skip(1));
        Assert.Equal("B_P", r.PolarionProgetto);
        Assert.Equal("REQ-2", r.PolarionWorkItemId);
        Assert.Null(r.PolarionCollegamentiAggiuntivi);
        Assert.DoesNotContain("PolarionCollegamentiAggiuntivi", JsonSerializer.Serialize(r, JsonIo.Options));
    }

    [Fact]
    public void Json_VecchioACollegamentoSingolo_SiLegge_ENuovoConListaELeggibile()
    {
        var vecchio = JsonSerializer.Deserialize<Requisito>("{\"Id\":\"R0\",\"PolarionProgetto\":\"REQ_PROJ\",\"PolarionWorkItemId\":\"REQ-1\"}", JsonIo.Options)!;
        Assert.Equal(new[] { "REQ_PROJ/REQ-1" }, RequisitoPolarionRegole.Tutti(vecchio).Select(l => l.ToString()).ToArray());
        Assert.Null(vecchio.PolarionCollegamentiAggiuntivi);

        var nuovo = Req("R1");
        RequisitoPolarionRegole.ImpostaTutti(nuovo, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), new RequisitoPolarionLink("OTHER", "SYS-2") });
        var json = JsonSerializer.Serialize(nuovo, JsonIo.Options);
        var nodo = System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();
        Assert.Equal("REQ_PROJ", nodo["PolarionProgetto"]!.GetValue<string>()); // primo collegamento negli scalari (client vecchi)
        Assert.Equal("SYS-2", nodo["PolarionCollegamentiAggiuntivi"]![0]!["WorkItemId"]!.GetValue<string>());
        var riletto = JsonSerializer.Deserialize<Requisito>(json, JsonIo.Options)!;
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "OTHER/SYS-2" }, RequisitoPolarionRegole.Tutti(riletto).Select(l => l.ToString()).ToArray());
    }

    [Fact]
    public void ClientVecchio_VedeIlPrimoCollegamento_EConservaGliAggiuntiviInExtensionData()
    {
        var nuovo = Req("R1");
        RequisitoPolarionRegole.ImpostaTutti(nuovo, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), new RequisitoPolarionLink("OTHER", "SYS-2") });
        var vecchio = JsonSerializer.Deserialize<RequisitoVecchioClient>(JsonSerializer.Serialize(nuovo, JsonIo.Options), JsonIo.Options)!;
        Assert.True(vecchio.ExtensionData!.ContainsKey("PolarionCollegamentiAggiuntivi"));
        var riletto = JsonSerializer.Deserialize<Requisito>(JsonSerializer.Serialize(vecchio, JsonIo.Options), JsonIo.Options)!;
        Assert.Equal(new[] { "REQ_PROJ/REQ-1", "OTHER/SYS-2" }, RequisitoPolarionRegole.Tutti(riletto).Select(l => l.ToString()).ToArray());
    }

    [Fact]
    public void CollegamentiAttivi_IncludeAncheICollegamentiAggiuntivi()
    {
        var r = Req("R1");
        RequisitoPolarionRegole.ImpostaTutti(r, new[] { new RequisitoPolarionLink("REQ_PROJ", "REQ-1"), new RequisitoPolarionLink("OTHER", "SYS-2") });
        var attivi = RequisitoPolarionRegole.CollegamentiAttivi(new[] { r, Req("R2", "REQ_PROJ", "REQ-1") });
        Assert.Equal(new[] { "OTHER/SYS-2", "REQ_PROJ/REQ-1" }, attivi.Select(l => l.ToString()).ToArray());
    }

    // ---------- flag Banco/Veicolo rimossi (7.5.0): dati condivisi preservati ----------

    [Fact]
    public void Json_VecchioConApplicabileBancoVeicolo_RoundTripInvariato()
    {
        const string vecchioJson = "{\"Id\":\"R0\",\"Testo\":\"t\",\"ApplicabileBanco\":true,\"ApplicabileVeicolo\":false,\"Archiviata\":false}";
        var letto = JsonSerializer.Deserialize<Requisito>(vecchioJson, JsonIo.Options)!;
        Assert.True(letto.ExtensionData!["ApplicabileBanco"].GetBoolean());
        Assert.False(letto.ExtensionData!["ApplicabileVeicolo"].GetBoolean());
        // Modifica di un campo noto e riscrittura: i flag restano con lo stesso valore per i client vecchi.
        letto.Testo = "nuovo";
        var riscritto = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(letto, JsonIo.Options))!.AsObject();
        Assert.True(riscritto["ApplicabileBanco"]!.GetValue<bool>());
        Assert.False(riscritto["ApplicabileVeicolo"]!.GetValue<bool>());
        // Secondo giro (es. altro PC nuovo): ancora invariati.
        var secondo = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            JsonSerializer.Deserialize<Requisito>(riscritto.ToJsonString(), JsonIo.Options), JsonIo.Options))!.AsObject();
        Assert.True(secondo["ApplicabileBanco"]!.GetValue<bool>());
        Assert.False(secondo["ApplicabileVeicolo"]!.GetValue<bool>());
        // Un requisito nuovo non scrive piu i flag (assenti = false per i client vecchi, come prima di ogni modifica).
        Assert.DoesNotContain("ApplicabileBanco", JsonSerializer.Serialize(Req("R9"), JsonIo.Options));
    }

    [Fact]
    public void Repository_RequisitiJsonVecchioConFlag_SalvataggioDaEditorLiConserva()
    {
        // Il dato condiviso arriva da un client vecchio: i flag sono campi sconosciuti (ExtensionData) per il client nuovo.
        var daClientVecchio = JsonSerializer.Deserialize<Requisito>(
            "{\"Id\":\"R0\",\"Testo\":\"t\",\"ApplicabileBanco\":true,\"ApplicabileVeicolo\":true,\"Archiviata\":false}", JsonIo.Options)!;
        var state = CreaStato(daClientVecchio);
        var lista = state.Master.Requisiti.Load().ToList();
        lista.Single().Testo = "modificato";
        lista.Add(Req("R1"));
        state.Master.Requisiti.Save(lista);
        var riletti = state.Master.Requisiti.Load();
        var r0 = riletti.Single(r => r.Id == "R0");
        Assert.Equal("modificato", r0.Testo);
        Assert.True(r0.ExtensionData!["ApplicabileBanco"].GetBoolean());
        Assert.True(r0.ExtensionData!["ApplicabileVeicolo"].GetBoolean());
    }
}
