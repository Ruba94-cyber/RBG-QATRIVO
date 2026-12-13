using System.Text.Json;
using System.Text.Json.Nodes;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Tests;

/// <summary>Feedback utente 2026-11-27, punto 3b: i ticket del Test si collegano a una o piu' operazioni per identita logica
/// (OperazioneOrigineUid ?? Uid). Retro-compatibilita' JSON, riesecuzione, pulizia orfani, export Excel e testo/PDF.</summary>
[Collection("Localization")]
public sealed class TicketOperazioniCollegateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "TestLoom_TicketOperazioni_" + Guid.NewGuid().ToString("N"));
    private readonly Func<string, string, string, string, Task<bool>>? _confirmOriginale = ConfirmService.Handler;

    public void Dispose()
    {
        ConfirmService.Handler = _confirmOriginale;
        if (Directory.Exists(_dir)) { try { Directory.Delete(_dir, true); } catch { } }
    }

    private AppState CreaStato()
    {
        var state = TestStateFactory.Create();
        Directory.CreateDirectory(_dir);
        state.InizializzaCartella(_dir);
        var ops = state.Master.Operatori.Load().ToList();
        ops.Add(TestOperatori.Crea("Mario Rossi", RuoloOperatore.Master));
        state.Master.Operatori.Save(ops);
        state.ImpostaOperatore("Mario Rossi", "1234");
        ConfirmService.Handler = (_, _, _, _) => Task.FromResult(true);
        return state;
    }

    private static async Task<string> CreaTestConOperazioni(AppState state, int nOperazioni)
    {
        var vm = new TestCaseEditorViewModel(state, null, () => { }, _ => { });
        vm.SceglieTemplateCommand.Execute(vm.TemplatesDisponibili[0]);
        vm.AggiungiEcuCommand.Execute("BCM");
        vm.VeicoloSelezionato = "Dalia 24";
        vm.TestCase.Descrizione = "Descrizione completa";
        vm.AssegnatarioSelezionato = "Mario Rossi";
        vm.StatoLavoroSelezionato = StatoLavoroTest.Pianificato;
        if (vm.RevisioneCorrente != null) vm.RevisioneCorrente.Matricola = "";
        for (var i = 1; i < nOperazioni; i++) vm.AggiungiCondizioneCommand.Execute(null);
        for (var i = 0; i < nOperazioni; i++) vm.RevisioneCorrente!.Condizioni[i].Nota = "op" + i;
        await vm.SalvaSicuroCommand.ExecuteAsync(null);
        Assert.Empty(vm.ErroriValidazione);
        var id = vm.TestCase.Id;
        vm.Dispose();
        return id;
    }

    private static TestCase TestConOperazioni(out Condizione prima, out Condizione seconda)
    {
        prima = new Condizione { Funzionalita = "Diagnosi", Esito = Esito.Conforme };
        seconda = new Condizione { Esito = Esito.NonConforme };
        return new TestCase
        {
            Id = "T-TICKET", Componente = { "BCM" },
            Esecuzioni = { new Esecuzione { Iterazione = 1, Condizioni = { prima, seconda } } },
            TicketCollegati = { new TicketRif { Riferimento = "TICKET-1", Url = "https://example.invalid/TICKET-1", CollegatoIl = new DateTime(2026, 11, 1), CollegatoDa = "Op", Note = "n" } },
        };
    }

    [Fact]
    public void JsonPreesistenteSenzaOperazioni_SiLeggeERiscriveSenzaModifiche()
    {
        const string ticketLegacy = """{"Riferimento":"TICKET-7","Url":"https://example.invalid/TICKET-7","CollegatoIl":"2026-01-02T03:04:05","CollegatoDa":"Op","Note":"nota"}""";
        var tc = TestConOperazioni(out _, out _);
        tc.TicketCollegati.Clear();
        var json = JsonNode.Parse(JsonSerializer.Serialize(tc, JsonIo.Options))!;
        json["TicketCollegati"] = new JsonArray(JsonNode.Parse(ticketLegacy));
        var legacy = json.ToJsonString(JsonIo.Options);

        var letto = JsonSerializer.Deserialize<TestCase>(legacy, JsonIo.Options)!;
        var ticket = Assert.Single(letto.TicketCollegati);
        Assert.Null(ticket.OperazioniUid);
        Assert.Empty(ticket.OperazioniUidEffettive);
        Assert.Equal(0, TicketOperazioni.PulisciOrfani(letto));

        var riscritto = JsonNode.Parse(JsonSerializer.Serialize(letto, JsonIo.Options))!["TicketCollegati"]![0]!;
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(ticketLegacy), riscritto), riscritto.ToJsonString());
    }

    [Fact]
    public void OperazioniCollegate_SiSerializzanoESiRileggono()
    {
        var tc = TestConOperazioni(out var prima, out _);
        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { prima.Uid };

        var letto = JsonSerializer.Deserialize<TestCase>(JsonSerializer.Serialize(tc, JsonIo.Options), JsonIo.Options)!;

        Assert.Equal(new[] { prima.Uid }, letto.TicketCollegati[0].OperazioniUid);
    }

    [Fact]
    public void Orfani_IgnoratiInVisualizzazioneERimossiDallaPulizia()
    {
        var tc = TestConOperazioni(out var prima, out var seconda);
        var eliminata = Guid.NewGuid();
        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { eliminata, seconda.Uid, seconda.Uid };
        var operazioni = TicketOperazioni.OperazioniLogiche(tc.Esecuzioni);

        Assert.Equal("REV 1 · Operazione #2", TicketOperazioni.EtichetteCollegate(tc.TicketCollegati[0], operazioni));

        Assert.Equal(2, TicketOperazioni.PulisciOrfani(tc)); // orfano + duplicato
        Assert.Equal(new[] { seconda.Uid }, tc.TicketCollegati[0].OperazioniUid);

        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { eliminata };
        TicketOperazioni.PulisciOrfani(tc);
        Assert.Null(tc.TicketCollegati[0].OperazioniUid); // lista vuota: torna null, non scritta
        _ = prima;
    }

    [Fact]
    public async Task Riesecuzione_IlNuovoTentativoRestaCollegato_EOrfaniRipulitiAlSalvataggio()
    {
        var state = CreaStato();
        var id = await CreaTestConOperazioni(state, 3);

        // Associa il ticket all'operazione 3 e la riesegue (Ripeti): il nuovo tentativo condivide l'identita logica.
        var vm = new TestCaseEditorViewModel(state, id, () => { }, _ => { });
        vm.IniziaModificaCommand.AttendiModifica();
        vm.NuovoTicketRiferimento = "TICKET-12345";
        vm.AggiungiTicketCommand.Execute(null);
        var ticket = Assert.Single(vm.TicketCollegatiVisual);
        var terza = vm.RevisioneCorrente!.Condizioni[2];
        var identita = TicketOperazioni.Identita(terza);
        Assert.Equal(3, ticket.OperazioniCollegabili.Count);
        vm.CollegaOperazioneTicketCommand.Execute(ticket.OperazioniCollegabili.Single(o => o.Identita == identita));
        ticket = Assert.Single(vm.TicketCollegatiVisual);
        Assert.Equal(new[] { identita }, ticket.OperazioniUid);
        Assert.Single(ticket.OperazioniVisualizzate);
        Assert.Equal(2, ticket.OperazioniCollegabili.Count);

        vm.RipetiCondizioneCommand.Execute(terza);
        var nuovoTentativo = vm.RevisioneCorrente.Condizioni[3];
        Assert.Equal(identita, TicketOperazioni.Identita(nuovoTentativo));
        nuovoTentativo.Nota = "op2 bis";
        await vm.SalvaSicuroCommand.ExecuteAsync(null);
        Assert.Empty(vm.ErroriValidazione);
        vm.Dispose();

        var salvato = state.TestCases.GetById(id)!;
        Assert.Equal(new[] { identita }, salvato.TicketCollegati.Single().OperazioniUid);
        Assert.Contains(salvato.Esecuzioni[^1].Condizioni, c => c.Nota == "op2 bis" && TicketOperazioni.Identita(c) == identita);

        // Riapertura in sola lettura: il riepilogo mostra l'operazione una volta sola (stessa identita per i due tentativi).
        var lettura = new TestCaseEditorViewModel(state, id, () => { }, _ => { });
        var voce = Assert.Single(Assert.Single(lettura.TicketCollegatiVisual).OperazioniVisualizzate);
        Assert.Equal(identita, voce.Identita);
        Assert.StartsWith("REV ", voce.Etichetta);

        // In sola lettura collegare/scollegare non ha effetto.
        lettura.ScollegaOperazioneTicketCommand.Execute(voce);
        Assert.Equal(new[] { identita }, lettura.TestCase.TicketCollegati.Single().OperazioniUid);

        // Operazione eliminata: una nuova operazione (presente solo nella REV corrente) viene collegata e poi rimossa. Il
        // riferimento e' ignorato in visualizzazione e ripulito al salvataggio; il collegamento valido resta. Un'operazione
        // ancora presente in una REV storica NON e' orfana (la storia del test la conserva).
        lettura.IniziaModificaCommand.AttendiModifica();
        lettura.AggiungiCondizioneCommand.Execute(null);
        var nuova = lettura.RevisioneCorrente!.Condizioni[^1];
        nuova.Nota = "da eliminare";
        var identitaNuova = TicketOperazioni.Identita(nuova);
        ticket = Assert.Single(lettura.TicketCollegatiVisual);
        lettura.CollegaOperazioneTicketCommand.Execute(ticket.OperazioniCollegabili.Single(o => o.Identita == identitaNuova));
        Assert.Equal(2, Assert.Single(lettura.TicketCollegatiVisual).OperazioniVisualizzate.Count);
        await lettura.RimuoviCondizioneCommand.ExecuteAsync(nuova);
        ticket = Assert.Single(lettura.TicketCollegatiVisual);
        Assert.Equal(new[] { identita }, ticket.OperazioniVisualizzate.Select(o => o.Identita));   // orfano ignorato
        Assert.Contains(identitaNuova, ticket.OperazioniUid!);                                     // ...ma ancora nel modello
        await lettura.SalvaSicuroCommand.ExecuteAsync(null);
        Assert.Empty(lettura.ErroriValidazione);
        lettura.Dispose();

        var finale = state.TestCases.GetById(id)!;
        Assert.DoesNotContain(finale.Esecuzioni.SelectMany(e => e.Condizioni), c => TicketOperazioni.Identita(c) == identitaNuova);
        Assert.Equal(new[] { identita }, finale.TicketCollegati.Single().OperazioniUid);
    }

    /// <summary>Feedback 2026-11-30 (B1): "Nuova iterazione" crea operazioni nuove (Uid nuovo, nessun OperazioneOrigineUid);
    /// il ticket collegato a un'operazione della REV di partenza segue l'operazione corrispondente (stessa posizione) della
    /// nuova REV, senza perdere il collegamento storico. I ticket senza operazioni restano senza (null).</summary>
    [Fact]
    public async Task NuovaIterazione_IlTicketSegueLOperazioneCorrispondente()
    {
        var state = CreaStato();
        var id = await CreaTestConOperazioni(state, 3);

        var vm = new TestCaseEditorViewModel(state, id, () => { }, _ => { });
        vm.IniziaModificaCommand.AttendiModifica();
        vm.NuovoTicketRiferimento = "TICKET-1";
        vm.AggiungiTicketCommand.Execute(null);
        vm.NuovoTicketRiferimento = "TICKET-2";
        vm.AggiungiTicketCommand.Execute(null);
        var collegato = vm.TicketCollegatiVisual.Single(t => t.Riferimento == "TICKET-1");
        var seconda = vm.RevisioneCorrente!.Condizioni[1];
        var identitaStorica = TicketOperazioni.Identita(seconda);
        vm.CollegaOperazioneTicketCommand.Execute(collegato.OperazioniCollegabili.Single(o => o.Identita == identitaStorica));

        vm.AggiungiIterazioneCommand.Execute(null);
        var nuovaRev = vm.RevisioneCorrente!;
        Assert.Equal(2, nuovaRev.Iterazione);
        var corrispondente = TicketOperazioni.Identita(nuovaRev.Condizioni[1]);
        Assert.NotEqual(identitaStorica, corrispondente);

        collegato = vm.TicketCollegatiVisual.Single(t => t.Riferimento == "TICKET-1");
        Assert.Equal(new[] { identitaStorica, corrispondente }, collegato.OperazioniUid);
        Assert.Equal(new[] { identitaStorica, corrispondente }, collegato.OperazioniVisualizzate.Select(o => o.Identita));
        Assert.StartsWith("REV 2 ", collegato.OperazioniVisualizzate[1].Etichetta);
        Assert.Null(vm.TicketCollegatiVisual.Single(t => t.Riferimento == "TICKET-2").OperazioniUid);

        for (var i = 0; i < nuovaRev.Condizioni.Count; i++) nuovaRev.Condizioni[i].Nota = "rev2 op" + i;
        await vm.SalvaSicuroCommand.ExecuteAsync(null);
        Assert.Empty(vm.ErroriValidazione);
        vm.Dispose();

        var salvato = state.TestCases.GetById(id)!;
        Assert.Equal(new[] { identitaStorica, corrispondente }, salvato.TicketCollegati.Single(t => t.Riferimento == "TICKET-1").OperazioniUid);
        Assert.Null(salvato.TicketCollegati.Single(t => t.Riferimento == "TICKET-2").OperazioniUid);
        // La semantica di OperazioneOrigineUid resta invariata: le operazioni della nuova REV sono indipendenti.
        Assert.All(salvato.Esecuzioni[^1].Condizioni, c => Assert.Null(c.OperazioneOrigineUid));
    }

    [Fact]
    public void SeguiNuovaIterazione_MappaPerPosizioneEIgnoraTicketSenzaOperazioni()
    {
        var tc = TestConOperazioni(out var prima, out var seconda);
        var ripetuta = new Condizione { OperazioneOrigineUid = prima.Uid };
        tc.Esecuzioni[0].Condizioni.Add(ripetuta);
        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { prima.Uid };
        tc.TicketCollegati.Add(new TicketRif { Riferimento = "TICKET-2" });
        var nuove = new List<Condizione> { new(), new(), new() };

        var aggiunti = TicketOperazioni.SeguiNuovaIterazione(tc.TicketCollegati, tc.Esecuzioni[0].Condizioni, nuove);

        Assert.Equal(2, aggiunti); // operazione originale + suo tentativo ripetuto
        Assert.Equal(new[] { prima.Uid, nuove[0].Uid, nuove[2].Uid }, tc.TicketCollegati[0].OperazioniUid);
        Assert.Null(tc.TicketCollegati[1].OperazioniUid);
        Assert.Equal(0, TicketOperazioni.SeguiNuovaIterazione(tc.TicketCollegati, tc.Esecuzioni[0].Condizioni, nuove)); // idempotente
        _ = seconda;
    }

    [Fact]
    public void ExportExcel_RiportaLeOperazioniCollegateAlTicket()
    {
        var tc = TestConOperazioni(out var prima, out var seconda);
        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { seconda.Uid, Guid.NewGuid(), prima.Uid };
        tc.TicketCollegati.Add(new TicketRif { Riferimento = "TICKET-2" });

        using var wb = TestCaseCompleteExportService.CreaWorkbook(new[] { tc });
        var foglio = wb.Worksheet("Ticket");
        var intestazioni = foglio.Row(1).CellsUsed().Select(c => c.GetString()).ToList();
        var colonna = intestazioni.IndexOf("Operazioni collegate") + 1;
        Assert.True(colonna > 0, string.Join(" | ", intestazioni));
        var righe = foglio.RowsUsed().Skip(1).ToList();
        var riga1 = righe.Single(r => r.Cells().Any(c => c.GetString() == "TICKET-1"));
        var riga2 = righe.Single(r => r.Cells().Any(c => c.GetString() == "TICKET-2"));

        Assert.Equal("REV 1 · Diagnosi; REV 1 · Operazione #2", riga1.Cell(colonna).GetString()); // ordine del test, orfano escluso
        Assert.Equal("", riga2.Cell(colonna).GetString());
    }

    [Fact]
    public void ExportTestoEPdf_RiportaLeOperazioniCollegateAlTicket()
    {
        var state = CreaStato();
        var tc = TestConOperazioni(out var prima, out _);
        tc.TicketCollegati[0].OperazioniUid = new List<Guid> { prima.Uid, Guid.NewGuid() };
        tc.TicketCollegati.Add(new TicketRif { Riferimento = "TICKET-2" });

        var testo = TicketExportService.GeneraTesto(tc, state, new HashSet<string> { PolarionSezioni.TicketCollegati });

        Assert.Contains("  TICKET-1 — operazioni: REV 1 · Diagnosi" + Environment.NewLine, testo);
        Assert.Contains("  TICKET-2" + Environment.NewLine, testo);
    }
}
