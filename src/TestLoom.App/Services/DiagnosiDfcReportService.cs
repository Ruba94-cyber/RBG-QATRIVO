using ClosedXML.Excel;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Report Excel dedicato alla Diagnosi DFC / guasto (sia a Banco sia a Veicolo).</summary>
public static class DiagnosiDfcReportService
{
    private sealed record RigaExecDtc(
        AmbitoTestReport Ambito, string Veicolo, string Gamma, string Componente, string Guasto, string Requisito,
        PassoDtc Passo, Esito Esito, string Strumento, string Operazione, string StatoChiave,
        string Scenario, string Transizioni, string Atteso, string Parametri,
        string Nota, string Deviazione, string Problema, string MotivazioneNa,
        string TestId, Guid TestUid, StatoLavoroTest StatoLavoro, int Iterazione, DateTime Data, string Operatore, string Ticket,
        OrdineEsito Ordine, string Funzionalita, bool NonRichiesta)
    {
        /// <summary>Veicolo del riepilogo: banco e veicolo dello stesso guasto si uniscono sul nome base.</summary>
        public string VeicoloRiepilogo { get; init; } = Veicolo;
        /// <summary>Valori dei campi aggiunti dal Master allo strumento guasto Injection (es. nome DFC, componente, categoria).</summary>
        public IReadOnlyList<string> AltriCampi { get; init; } = Array.Empty<string>();
    }

    public static byte[] GeneraExcel(ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, bool soloProblemi = false, string? filtroTesto = null,
        PassoDtc? passoFiltro = null, bool soloSenzaRequisito = false, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        ScriviExcel(ms, filtro, state, operatoreGenerazione, gamme, soloProblemi, filtroTesto, passoFiltro, soloSenzaRequisito, filtriExtra, ct);
        return ms.ToArray();
    }

    public static void ScriviExcel(Stream output, ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, bool soloProblemi = false, string? filtroTesto = null,
        PassoDtc? passoFiltro = null, bool soloSenzaRequisito = false, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ct.ThrowIfCancellationRequested();
        using var letturaMaster = MasterLetturaScope.Apri();

        var templateByUid = Wave4ReportHelpers.MappaTemplatePerUid(state);
        var gammaPerVeicolo = Wave4ReportHelpers.MappaGammaPerVeicolo(state);
        var filtroGamme = Wave4ReportHelpers.UnisciFiltri(gamme, filtriExtra?.Gamme);
        var righe = new FiltroRighe(state, filtro, filtriExtra, filtroGamme, gammaPerVeicolo) { BancoComeBase = true };
        // Il filtro veicolo di pagina si applica per riga (il banco vale come veicolo base): qui solo gli altri criteri.
        var filtroTest = new ReportFilter
        {
            Componente = filtro.Componente, DataDa = filtro.DataDa, DataA = filtro.DataA, TemplateUid = filtro.TemplateUid, CampiCustom = filtro.CampiCustom,
            TempoOperazione = filtro.TempoOperazione, TempoTotaleTest = filtro.TempoTotaleTest, Operatore = filtro.Operatore, Strumento = filtro.Strumento,
        };
        var filtroAssegnatari = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Assegnatari);
        var filtroRequisiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Requisiti);
        var filtroEsiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Esiti);
        var cerca = string.IsNullOrWhiteSpace(filtroTesto) ? null : filtroTesto.Trim();

        // Le voci guasto di un requisito si leggono una sola volta per export.
        var vociPerRequisito = new Dictionary<string, List<DtcRequisito>>(StringComparer.OrdinalIgnoreCase);
        var requisitiPerId = state.Master.Requisiti.LoadSnapshot()
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        // Campi aggiunti dal Master allo strumento: diventano colonne del report senza altre configurazioni.
        var altriCampi = (state.Master.Strumenti.LoadSnapshot()
                .FirstOrDefault(s => s.Nome.Trim().Equals(DtcOperazioneRegole.StrumentoDtcInjection, StringComparison.OrdinalIgnoreCase))?.Campi ?? new())
            .OrderBy(c => c.Ordine).Select(c => c.Nome.Trim())
            .Where(n => n.Length > 0 && !CampiStandard.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var testsNonUdt = new List<TestCase>();
        var esecuzioni = new List<RigaExecDtc>();

        foreach (var tc in state.TestCases.GetAll())
        {
            ct.ThrowIfCancellationRequested();
            if (!filtroTest.Corrisponde(tc)) continue;
            // Rigorosamente separato da UnitLogger.
            if (UdtAmbienteLicenzaService.EUdtTest(tc, templateByUid)) continue;
            if (!Wave4ReportHelpers.PassaGamma(tc, gammaPerVeicolo, filtroGamme)) continue;
            if (!Wave4ReportHelpers.PassaAssegnatario(tc, filtroAssegnatari)) continue;

            var ambito = UdtAmbienteLicenzaService.ClassificaAmbitoTest(tc, templateByUid);
            var usaDtc = DtcOperazioneRegole.UsaDtcInjection(tc.StrumentiUsati);
            var veicoliTest = tc.VeicoliEffettivi.Count > 0 ? tc.VeicoliEffettivi : new List<string> { "" };
            var ticket = Wave4ReportHelpers.TicketDiTest(tc);
            var haRiga = false;

            var operazioni = Wave4ReportHelpers.Operazioni(tc);
            // Test senza alcuna operazione: previsti solo i guasti dichiarati dai suoi requisiti (mai inventati).
            if (operazioni.Count == 0 && usaDtc) operazioni = DtcDichiarati(state, tc, requisitiPerId, vociPerRequisito);
            foreach (var op in operazioni)
            {
                ct.ThrowIfCancellationRequested();
                var esec = op.Esec;
                var cond = op.Cond;
                if (!cond.RiguardaDtc && !(usaDtc && !string.IsNullOrWhiteSpace(cond.Guasto))) continue;
                var dataEsec = op.DataVisibile(tc);
                var guasto = cond.Guasto?.Trim() ?? "";
                var req = cond.DtcRequisitoId?.Trim() ?? "";
                var passo = cond.DtcPasso ?? PassoDtc.Validazione;
                if (passoFiltro.HasValue && passo != passoFiltro.Value) continue;
                if (soloSenzaRequisito && req.Length > 0) continue;
                if (soloProblemi && cond.Esito is not (Esito.NonConforme or Esito.ConformeConDeviazioni)) continue;
                if (filtroRequisiti != null && (req.Length > 0 ? !filtroRequisiti.Contains(req) : !Wave4ReportHelpers.PassaRequisitiTest(tc, filtroRequisiti)))
                    continue;
                var funz = cond.Funzionalita?.Trim() ?? "";
                if (righe.HaFiltroFunzione && !(funz.Length > 0 ? new[] { funz } : tc.Funzionalita.DefaultIfEmpty("")).Any(righe.Funzione))
                    continue;

                var componenti = cond.Componente.Count > 0 ? (IEnumerable<string>)cond.Componente : tc.Componente.Count > 0 ? tc.Componente : new[] { "" };
                // Rispetta il veicolo specifico dell'operazione guasto su test multiveicolo (6.5.1).
                var veicoli = cond.RiguardaDtc && !string.IsNullOrWhiteSpace(cond.DtcVeicolo)
                    ? new[] { cond.DtcVeicolo.Trim() }
                    : (IEnumerable<string>)veicoliTest;

                var opDtc = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Operazione") ?? "";
                var chiave = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Stato chiave/nottolino") ?? "";
                var scenario = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Scenario") ?? "";
                var trans = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Transizioni") ?? "";
                var atteso = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Atteso") ?? "";
                var param = Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Parametri correlati") ?? "";

                IReadOnlyList<string> valoriAltri = altriCampi.Count == 0 ? Array.Empty<string>()
                    : altriCampi.Select(n => Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, n) ?? "").ToList();

                foreach (var ecuRaw in componenti)
                {
                    var componente = ecuRaw?.Trim() ?? "";
                    if (!righe.Componente(componente)) continue;
                    foreach (var vRaw in veicoli)
                    {
                        var vei = vRaw?.Trim() ?? "";
                        if (!righe.Veicolo(vei, ambito == AmbitoTestReport.Banco)) continue;
                        var gamma = gammaPerVeicolo.TryGetValue(vei, out var g) ? g : "";
                        if (cerca != null && !CorrispondeTesto(cerca, guasto, req, componente, vei, tc.Id, cond.Nota, cond.DescrizioneProblema))
                            continue;
                        esecuzioni.Add(new RigaExecDtc(
                            ambito, vei, gamma, componente, guasto, req, passo, cond.Esito, cond.Strumento ?? "",
                            opDtc, chiave, scenario, trans, atteso, param,
                            cond.Nota ?? "", cond.DescrizioneDeviazione ?? "", cond.DescrizioneProblema ?? "", cond.MotivazioneNonApplicabile ?? "",
                            tc.Id, tc.Uid, tc.StatoLavoro, esec?.Iterazione ?? 0, dataEsec, esec?.Operatore ?? tc.ModificatoDa ?? "", ticket,
                            op.Ordine(tc), funz, op.NonRichiesta) { AltriCampi = valoriAltri });
                        haRiga = true;
                    }
                }
            }
            if (haRiga) testsNonUdt.Add(tc);
        }

        UnisciBancoVeicolo(esecuzioni);
        // Come la matrice della pagina, il filtro Esito guarda lo stato vincente (per ambito e passo), non le esecuzioni superate.
        HashSet<(string, string, string, string)>? chiaviAmmesse = null;
        if (filtroEsiti != null)
        {
            chiaviAmmesse = esecuzioni.Where(e => !e.NonRichiesta).GroupBy(ChiaveRiepilogo)
                .Where(g => g.GroupBy(e => (e.Ambito, e.Passo))
                    .Any(gg => Wave4ReportHelpers.PassaEsito(UltimoEsito(gg)!.Esito, filtroEsiti)))
                .Select(g => g.Key).ToHashSet();
            esecuzioni.RemoveAll(e => !chiaviAmmesse.Contains(ChiaveRiepilogo(e)));
            var uidAmmessi = esecuzioni.Select(e => e.TestUid).ToHashSet();
            testsNonUdt.RemoveAll(t => !uidAmmessi.Contains(t.Uid));
        }

        var ncsDtc = Wave4ReportHelpers.FiltraNcPerTest(state.NonConformita.CandidatePerTest(testsNonUdt), testsNonUdt)
            .Where(righe.Nc).ToList();
        // Una NC collegata a operazioni precise vale solo per i loro guasto, non per tutti quelli del Test.
        var ncPerTest = new IndiceNcDtc(Wave4ReportHelpers.IndiceNcPerTestUid(ncsDtc, testsNonUdt), testsNonUdt);
        ncsDtc.RemoveAll(n => !ncPerTest.RiguardaDtc(n));

        // La devalidazione non richiesta resta nel dettaglio ma non entra negli stati.
        var valutate = esecuzioni.Where(e => !e.NonRichiesta).ToList();
        var riepiloghi = CostruisciRiepiloghi(valutate, ncPerTest, ct);
        // Il dettaglio elenca solo le esecuzioni con l'esito filtrato.
        var dettaglio = esecuzioni.Where(e => Wave4ReportHelpers.PassaEsito(e.Esito, filtroEsiti)).ToList();

        using var wb = new XLWorkbook();
        var sottotitolo = $"Generato il {DateTime.Now:dd/MM/yyyy HH:mm} da {operatoreGenerazione} · Solo test non-UnitLogger (Banco + Veicolo) · Filtri: {filtro.Descrizione(CampoSistemaCatalogoService.EtichettePerChiave(state))}"
            + (filtroGamme != null && (filtriExtra?.Gamme == null || filtriExtra.Gamme.Count == 0) ? $" · Gamma: {string.Join(", ", filtroGamme)}" : "")
            + filtriExtra?.Sottotitolo(reportUdt: false)
            + (passoFiltro.HasValue ? $" · Passo: {passoFiltro.Value}" : "")
            + (soloSenzaRequisito ? " · Solo senza requisito" : "")
            + (soloProblemi ? " · Solo problemi" : "")
            + (cerca != null ? $" · Ricerca: {cerca}" : "")
            + " · Banco e Veicolo uniti sul nome veicolo senza prefisso banco · % Completamento su guasto applicabili (esclusi N/A)";

        ScriviManagementKpi(wb, riepiloghi, valutate, ncsDtc, ncPerTest, sottotitolo, ct);
        ScriviValidationSummary(wb, riepiloghi, altriCampi, ct);
        ScriviDettaglioEsecuzioni(wb, dettaglio, altriCampi, ct);
        ScriviTicketPerDtc(wb, riepiloghi, ct);

        wb.SaveAs(output);
    }

    /// <summary>Righe Validazione previste per i guasti dei requisiti del Test (sulle sue componente e veicoli).</summary>
    private static List<OpReport> DtcDichiarati(AppState state, TestCase tc, IReadOnlyDictionary<string, Requisito> requisitiPerId,
        Dictionary<string, List<DtcRequisito>> vociPerRequisito)
    {
        var esec = tc.RevisioniNeiReport().LastOrDefault();
        var risultato = new List<OpReport>();
        foreach (var id in tc.RequisitoId)
        {
            if (string.IsNullOrWhiteSpace(id) || !requisitiPerId.TryGetValue(id.Trim(), out var requisito)) continue;
            if (!vociPerRequisito.TryGetValue(id.Trim(), out var voci))
                vociPerRequisito[id.Trim()] = voci = state.Master.RequisitiDtc.Voci(requisito).ToList();
            foreach (var voce in voci)
            {
                if (string.IsNullOrWhiteSpace(voce.Codice)) continue;
                if (!tc.Componente.Contains((voce.Componente ?? "").Trim(), StringComparer.OrdinalIgnoreCase)) continue;
                if (voce.VeicoloNorm.Length > 0 && !tc.VeicoliEffettivi.Contains(voce.VeicoloNorm, StringComparer.OrdinalIgnoreCase)) continue;
                var cond = new Condizione
                {
                    Componente = new EcuSelection(new[] { voce.Componente!.Trim() }), Guasto = voce.Codice.Trim(), DtcRequisitoId = id.Trim(),
                    DtcVeicolo = voce.VeicoloNorm.Length > 0 ? voce.VeicoloNorm : null,
                    DtcPasso = PassoDtc.Validazione, Esito = Esito.DaEseguire,
                };
                risultato.Add(new OpReport(esec, tc.Esecuzioni.Count - 1, cond, risultato.Count, true, false));
            }
        }
        return risultato;
    }

    /// <summary>Il prefisso banco si toglie solo ai veicoli dei Test di ambito Banco. Il nome originale resta nel dettaglio;
    /// nel riepilogo resta originale se non c'e' nulla da unire.</summary>
    private static void UnisciBancoVeicolo(List<RigaExecDtc> esecuzioni)
    {
        static string NomeBase(RigaExecDtc e) =>
            e.Ambito == AmbitoTestReport.Banco ? Wave4ReportHelpers.NormalizzaVeicoloBase(e.Veicolo) : e.Veicolo;
        var nomi = esecuzioni.GroupBy(NomeBase, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g =>
        {
            var originali = g.Select(e => e.Veicolo).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return originali.Count == 1 ? originali[0]
                : originali.FirstOrDefault(o => o.Equals(g.Key, StringComparison.OrdinalIgnoreCase)) ?? g.Key;
        }, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < esecuzioni.Count; i++)
            esecuzioni[i] = esecuzioni[i] with { VeicoloRiepilogo = nomi[NomeBase(esecuzioni[i])] };
    }

    private static (string, string, string, string) ChiaveRiepilogo(RigaExecDtc e) =>
        (e.VeicoloRiepilogo.ToUpperInvariant(), e.Componente.ToUpperInvariant(), e.Guasto.ToUpperInvariant(), e.Requisito.ToUpperInvariant());

    private sealed record RigaRiepilogoDfc(
        string Veicolo, string Componente, string Guasto, string Requisito,
        string ValidazioneSetting, string DevalidazioneHealing,
        string EsitoBanco, string EsitoVeicolo, string Result,
        string CommentoDeviazione, string ProblemaNextAction,
        int NcAperte, string Tickets, string TestBancoId, string TestVeicoloId,
        DateTime UltimaData, string Operatore, Esito? BancoFinale, Esito? VeicoloFinale,
        string IdNc, string Abilitazione, string Attivazione, string Ripristino, string Parametri,
        IReadOnlyList<string> AltriCampi, IReadOnlyList<(string Ticket, string Origine)> TicketConOrigine);

    private static List<RigaRiepilogoDfc> CostruisciRiepiloghi(
        IReadOnlyList<RigaExecDtc> esecuzioni,
        IndiceNcDtc ncPerTest,
        CancellationToken ct)
    {
        var risultato = new List<RigaRiepilogoDfc>();
        foreach (var g in esecuzioni
            .GroupBy(ChiaveRiepilogo)
            .OrderBy(g => g.First().VeicoloRiepilogo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.First().Componente, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.First().Guasto, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var list = g.ToList();
            var primo = list[0];

            var setting = UltimoEsito(list.Where(e => e.Passo == PassoDtc.Validazione));
            var healing = UltimoEsito(list.Where(e => e.Passo == PassoDtc.Devalidazione));
            var banco = UltimoEsito(list.Where(e => e.Ambito == AmbitoTestReport.Banco));
            var veicolo = UltimoEsito(list.Where(e => e.Ambito == AmbitoTestReport.Veicolo));

            var ultimiPerChiave = list
                .GroupBy(e => (e.Ambito, e.Passo))
                .Select(gg => UltimoEsito(gg)!)
                .ToList();
            var result = CalcolaResult(ultimiPerChiave);

            var ncTutte = NcDelleRighe(list, ncPerTest);
            var ncs = ncTutte.Where(n => n.Stato == StatoNonConformita.Aperta).ToList();
            // Ticket del Test (valgono per tutti i suoi guasto) e ticket delle NC, anche chiuse: lo stesso ticket puo' coprire piu' guasto.
            var ticketConOrigine = list.SelectMany(x => DividiTicket(x.Ticket).Select(t => (Ticket: t, Origine: $"Test {x.TestId}")))
                .Concat(ncTutte.SelectMany(n => DividiTicket(Wave4ReportHelpers.TicketDiNc(n))
                    .Select(t => (Ticket: t, Origine: $"Anomalia {n.Id} ({(n.Stato == StatoNonConformita.Aperta ? "aperta" : "chiusa")})"))))
                .Distinct().ToList();
            var tickets = string.Join(", ", ticketConOrigine.Select(t => t.Ticket).Distinct(StringComparer.OrdinalIgnoreCase));

            var ultimo = UltimoEsito(list)!;
            var commento = Wave4ReportHelpers.UnisciNote(list.Select(x => x.Nota).Concat(list.Select(x => x.Deviazione)).ToArray());
            var problema = Wave4ReportHelpers.UnisciNote(list.Select(x => x.Problema).ToArray());

            risultato.Add(new RigaRiepilogoDfc(
                primo.VeicoloRiepilogo, primo.Componente, primo.Guasto, primo.Requisito,
                setting?.Esito.Label() ?? "", healing?.Esito.Label() ?? "",
                banco?.Esito.Label() ?? "", veicolo?.Esito.Label() ?? "", result,
                commento, problema, ncs.Count, tickets,
                banco?.TestId ?? "", veicolo?.TestId ?? "",
                ultimo.Data, ultimo.Operatore, banco?.Esito, veicolo?.Esito,
                string.Join(", ", ncTutte.Select(n => n.Id)),
                setting?.StatoChiave ?? "", Procedura(setting), Procedura(healing), setting?.Parametri ?? healing?.Parametri ?? "",
                (setting ?? ultimo).AltriCampi, ticketConOrigine));
        }
        return risultato;
    }

    /// <summary>Stessa regola della matrice della pagina Report (vedi OrdineEsito).</summary>
    private static RigaExecDtc? UltimoEsito(IEnumerable<RigaExecDtc> righe)
    {
        RigaExecDtc? vincente = null;
        foreach (var r in righe)
            if (vincente == null || r.Ordine.Prevale(vincente.Ordine)) vincente = r;
        return vincente;
    }

    private static List<NonConformita> NcDelleRighe(IReadOnlyList<RigaExecDtc> righe, IndiceNcDtc ncPerTest) =>
        righe.SelectMany(e => Wave4ReportHelpers.FiltraNcPerRiga(ncPerTest.PerTestUid, new[] { e.TestUid }, e.Componente, e.Veicolo, e.Funzionalita)
                .Where(n => ncPerTest.Riguarda(n, e.TestUid, e.Guasto, e.Componente)))
            .DistinctBy(n => n.Uid).ToList();

    private static readonly string[] CampiStandard =
        { "Guasto - Operazione", "Guasto - Stato chiave/nottolino", "Guasto - Scenario", "Guasto - Transizioni", "Guasto - Atteso", "Guasto - Parametri correlati" };

    private static IEnumerable<string> DividiTicket(string? ticket) =>
        (ticket ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Procedura(RigaExecDtc? e) => e == null ? "" : string.Join(" · ",
        new[] { e.Operazione, e.Scenario, e.Transizioni }.Where(t => !string.IsNullOrWhiteSpace(t)));

    /// <summary>NC per Test con i guasti a cui sono collegate davvero (tramite le operazioni in ProveCollegate).</summary>
    private sealed class IndiceNcDtc(Dictionary<Guid, List<NonConformita>> perTestUid, IReadOnlyList<TestCase> tests)
    {
        private readonly Dictionary<Guid, TestCase> _test = tests.Where(t => t.Uid != Guid.Empty).DistinctBy(t => t.Uid).ToDictionary(t => t.Uid);
        private readonly Dictionary<(Guid Nc, Guid Test), HashSet<string>?> _dtc = new();
        public IReadOnlyDictionary<Guid, List<NonConformita>> PerTestUid => perTestUid;

        private static string Chiave(string? guasto, string? componente) => $"{guasto?.Trim()}|{componente?.Trim()}".ToUpperInvariant();

        private HashSet<string>? Guasto(NonConformita nc, Guid testUid)
        {
            if (_dtc.TryGetValue((nc.Uid, testUid), out var noto)) return noto;
            var operazioni = _test.TryGetValue(testUid, out var tc) ? Wave4ReportHelpers.OperazioniDellaNc(nc, tc) : null;
            return _dtc[(nc.Uid, testUid)] = operazioni?.Where(c => !string.IsNullOrWhiteSpace(c.Guasto))
                .SelectMany(c => c.Componente.Count > 0 ? c.Componente.Select(e => Chiave(c.Guasto, e)) : new[] { Chiave(c.Guasto, "") }).ToHashSet();
        }

        public bool Riguarda(NonConformita nc, Guid testUid, string guasto, string componente) =>
            Guasto(nc, testUid) is not { } precisi || precisi.Contains(Chiave(guasto, componente)) || precisi.Contains(Chiave(guasto, ""));

        /// <summary>False solo se la NC e' collegata esclusivamente a operazioni che non sono guasto.</summary>
        public bool RiguardaDtc(NonConformita nc) =>
            perTestUid.Where(t => t.Value.Any(n => n.Uid == nc.Uid)).Select(t => Guasto(nc, t.Key)).DefaultIfEmpty(null).Any(d => d is null || d.Count > 0);
    }

    private static string CalcolaResult(IReadOnlyList<RigaExecDtc> ultimi)
    {
        if (ultimi.Count == 0) return "TBT";
        if (ultimi.Any(x => x.Esito == Esito.NonConforme))
            return ultimi.Any(x => x.StatoLavoro == StatoLavoroTest.DaRitestare) ? "Retest Required"
                : ultimi.Any(x => x.StatoLavoro == StatoLavoroTest.DaRivedere) ? "TBI" // To Be Investigated
                : "Failed";
        if (ultimi.Any(x => x.Esito == Esito.ConformeConDeviazioni))
            return "Deviation";
        if (ultimi.Any(x => x.Esito == Esito.Conforme) &&
            ultimi.All(x => x.Esito is Esito.Conforme or Esito.NonApplicabile or Esito.NonEseguitoNA))
            return ultimi.Any(x => x.StatoLavoro == StatoLavoroTest.DaRitestare) ? "Retest Required" : "Passed";
        if (ultimi.All(x => x.Esito is Esito.NonApplicabile or Esito.NonEseguitoNA))
            return "N/A";
        return "TBT";
    }

    private static void ScriviManagementKpi(XLWorkbook wb, IReadOnlyList<RigaRiepilogoDfc> riepiloghi,
        IReadOnlyList<RigaExecDtc> esecuzioni, IReadOnlyList<NonConformita> ncsDtc,
        IndiceNcDtc ncPerTest, string sottotitolo, CancellationToken ct)
    {
        var ws = wb.Worksheets.Add("Management KPI");
        Wave4ReportHelpers.StileTitolo(ws, "Diagnosi DFC / guasto — Management KPI (Banco + Veicolo)", sottotitolo, 12);

        var hKpi = new[] { "Totale guasto", "Passed", "Deviation", "Failed", "Retest Required", "N/A", "TBT", "% Completamento", "NC Aperte", "TBI" };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 4, hKpi);
        var passed = riepiloghi.Count(r => r.Result == "Passed");
        var dev = riepiloghi.Count(r => r.Result == "Deviation");
        var failed = riepiloghi.Count(r => r.Result == "Failed");
        var retest = riepiloghi.Count(r => r.Result == "Retest Required");
        var na = riepiloghi.Count(r => r.Result == "N/A");
        var tbt = riepiloghi.Count(r => r.Result == "TBT");
        var tbi = riepiloghi.Count(r => r.Result == "TBI");
        var app = riepiloghi.Count - na;
        ws.Cell(5, 10).Value = tbi;
        ws.Cell(5, 10).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColDev;
        ws.Cell(6, 1).Value = "Legenda: Passed = conforme · Failed = non conforme · Retest Required = da ripetere · TBI = To Be Investigated, non conforme con Test da rivedere · TBT = To Be Tested · N/A = non applicabile";
        ws.Cell(6, 1).Style.Font.SetItalic().Font.SetFontSize(9).Font.FontColor = XLColor.DarkSlateGray;
        ws.Cell(5, 1).Value = riepiloghi.Count;
        ws.Cell(5, 2).Value = passed;
        ws.Cell(5, 3).Value = dev;
        ws.Cell(5, 4).Value = failed;
        ws.Cell(5, 5).Value = retest;
        ws.Cell(5, 6).Value = na;
        ws.Cell(5, 7).Value = tbt;
        Wave4ReportHelpers.ScriviPercentuale(ws.Cell(5, 8), passed + dev + failed + retest + tbi, app);
        ws.Cell(5, 9).Value = ncsDtc.Count(n => n.Stato == StatoNonConformita.Aperta);
        ws.Cell(5, 2).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColOk;
        ws.Cell(5, 3).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColDev;
        ws.Cell(5, 4).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColNok;
        ws.Cell(5, 5).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColDev;
        ws.Cell(5, 6).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColNa;

        var hDet = new[]
        {
            "Veicolo", "Componente", "Totale guasto", "Passed", "Deviation", "Failed", "Retest Required", "N/A", "TBT",
            "% Passed Banco", "% Passed Veicolo", "NC Aperte",
            "% esecuzioni Conformi Banco (tutte)", "% esecuzioni Conformi Veicolo (tutte)", "TBI"
        };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 7, hDet);
        var execPerChiave = esecuzioni.GroupBy(e => (e.VeicoloRiepilogo.ToUpperInvariant(), e.Componente.ToUpperInvariant()))
            .ToDictionary(g => g.Key, g => g.ToList());

        var row = 8;
        foreach (var g in riepiloghi.GroupBy(r => (r.Veicolo.ToUpperInvariant(), r.Componente.ToUpperInvariant()))
            .OrderBy(g => g.First().Veicolo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.First().Componente, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var list = g.ToList();
            var primo = list[0];
            execPerChiave.TryGetValue(g.Key, out var execs);
            var bList = execs?.Where(e => e.Ambito == AmbitoTestReport.Banco && e.Esito.EEseguito()).ToList() ?? new();
            var vList = execs?.Where(e => e.Ambito == AmbitoTestReport.Veicolo && e.Esito.EEseguito()).ToList() ?? new();

            // NC aperte attribuite per riga (componente/veicolo/funzionalita') e deduplicate sul gruppo.
            var ncGruppo = NcDelleRighe(execs ?? new(), ncPerTest).Where(n => n.Stato == StatoNonConformita.Aperta).ToList();

            ws.Cell(row, 1).Value = Wave4ReportHelpers.TestoSicuro(primo.Veicolo);
            ws.Cell(row, 2).Value = Wave4ReportHelpers.TestoSicuro(primo.Componente);
            ws.Cell(row, 3).Value = list.Count;
            ws.Cell(row, 4).Value = list.Count(x => x.Result == "Passed");
            ws.Cell(row, 5).Value = list.Count(x => x.Result == "Deviation");
            ws.Cell(row, 6).Value = list.Count(x => x.Result == "Failed");
            ws.Cell(row, 7).Value = list.Count(x => x.Result == "Retest Required");
            ws.Cell(row, 8).Value = list.Count(x => x.Result == "N/A");
            ws.Cell(row, 9).Value = list.Count(x => x.Result == "TBT");
            // Un esito vincente per chiave guasto, come le colonne "Esito Banco/Veicolo" del Validation Summary.
            var vinceBanco = list.Where(x => x.BancoFinale is { } e && e.EEseguito()).ToList();
            var vinceVeicolo = list.Where(x => x.VeicoloFinale is { } e && e.EEseguito()).ToList();
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 10), vinceBanco.Count(x => x.BancoFinale == Esito.Conforme), vinceBanco.Count);
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 11), vinceVeicolo.Count(x => x.VeicoloFinale == Esito.Conforme), vinceVeicolo.Count);
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 13), bList.Count(x => x.Esito == Esito.Conforme), bList.Count);
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 14), vList.Count(x => x.Esito == Esito.Conforme), vList.Count);
            ws.Cell(row, 12).Value = ncGruppo.Count;
            ws.Cell(row, 15).Value = list.Count(x => x.Result == "TBI");
            row++;
        }
        ws.Columns().AdjustToContents(1, Math.Min(row, 200));
    }

    private static void ScriviValidationSummary(XLWorkbook wb, IReadOnlyList<RigaRiepilogoDfc> riepiloghi, IReadOnlyList<string> altriCampi, CancellationToken ct)
    {
        var headers = ConAltriCampi(altriCampi, new[]
        {
            "Veicolo", "Componente", "Guasto / DFC", "Requisito Extra", "Validazione (Setting)", "Devalidazione (Healing)",
            "Esito Banco", "Esito Veicolo", "Result", "Commento / Deviazione", "Problema / Next Action",
            "NC Aperte", "Ticket TICKET/Ticketing", "Test Banco ID", "Test Veicolo ID", "Ultima data", "Operatore",
            "ID anomalie (NC)", "Condizioni di abilitazione", "Attivazione guasto (Fault Detection)", "Ripristino (Fault Healing)", "Parametri correlati"
        });
        var writer = new ExcelExportTableWriter(wb, "DFC Validation Summary", headers);
        foreach (var r in riepiloghi)
        {
            ct.ThrowIfCancellationRequested();
            writer.AggiungiRiga($"{r.Veicolo}/{r.Componente}/{r.Guasto}", new object?[]
            {
                r.Veicolo, r.Componente, r.Guasto, r.Requisito, r.ValidazioneSetting, r.DevalidazioneHealing,
                r.EsitoBanco, r.EsitoVeicolo, r.Result, r.CommentoDeviazione, r.ProblemaNextAction,
                r.NcAperte, r.Tickets, r.TestBancoId, r.TestVeicoloId, r.UltimaData, r.Operatore,
                r.IdNc, r.Abilitazione, r.Attivazione, r.Ripristino, r.Parametri
            }.Concat(r.AltriCampi).ToArray());
        }
        writer.Completa();
    }

    /// <summary>Intestazioni fisse seguite dai campi del Master; un nome gia' usato si distingue invece di ripetersi.</summary>
    private static string[] ConAltriCampi(IReadOnlyList<string> altriCampi, string[] fisse) => fisse
        .Concat(altriCampi.Select(n => fisse.Contains(n, StringComparer.OrdinalIgnoreCase) ? $"{n} (campo strumento)" : n)).ToArray();

    /// <summary>Tracciabilita' ticket -> guasto: una riga per ogni guasto coperto, perche' un ticket Ticketing puo' riguardarne molti.</summary>
    private static void ScriviTicketPerDtc(XLWorkbook wb, IReadOnlyList<RigaRiepilogoDfc> riepiloghi, CancellationToken ct)
    {
        var writer = new ExcelExportTableWriter(wb, "Ticket Ticketing - guasto", new[]
        {
            "Ticket TICKET/Ticketing", "Guasto coperti dal ticket", "Guasto / DFC", "Componente", "Veicolo", "Requisito Extra", "Result", "Collegato tramite"
        });
        foreach (var g in riepiloghi
            .SelectMany(r => r.TicketConOrigine.GroupBy(t => t.Ticket, StringComparer.OrdinalIgnoreCase)
                .Select(t => (Ticket: t.Key, Riga: r, Origini: string.Join(", ", t.Select(x => x.Origine)))))
            .GroupBy(x => x.Ticket, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var coperti = g.Select(x => (x.Riga.Componente.ToUpperInvariant(), x.Riga.Guasto.ToUpperInvariant())).Distinct().Count();
            foreach (var x in g)
                writer.AggiungiRiga($"{g.Key}/{x.Riga.Guasto}", new object?[]
                    { g.Key, coperti, x.Riga.Guasto, x.Riga.Componente, x.Riga.Veicolo, x.Riga.Requisito, x.Riga.Result, x.Origini });
        }
        writer.Completa();
    }

    private static void ScriviDettaglioEsecuzioni(XLWorkbook wb, IReadOnlyList<RigaExecDtc> esecuzioni, IReadOnlyList<string> altriCampi, CancellationToken ct)
    {
        var headers = ConAltriCampi(altriCampi, new[]
        {
            "Ambito", "Veicolo", "Componente", "Guasto / DFC", "Requisito", "Passo", "Esito", "Strumento",
            "Guasto - Operazione", "Guasto - Stato chiave/nottolino", "Guasto - Scenario", "Guasto - Transizioni",
            "Guasto - Atteso", "Guasto - Parametri correlati", "Nota", "Deviazione", "Problema", "Motivazione N.A.",
            "ID Test", "REV", "Data", "Operatore"
        });
        var writer = new ExcelExportTableWriter(wb, "Dettaglio Esecuzioni guasto", headers);
        foreach (var e in esecuzioni.OrderByDescending(x => x.Data).ThenBy(x => x.Guasto, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            writer.AggiungiRiga($"{e.TestId}/{e.Guasto}", new object?[]
            {
                e.Ambito.ToString(), e.Veicolo, e.Componente, e.Guasto, e.Requisito, e.Passo.ToString(), e.Esito.Label(), e.Strumento,
                e.Operazione, e.StatoChiave, e.Scenario, e.Transizioni, e.Atteso, e.Parametri,
                e.Nota, e.Deviazione, e.Problema, e.MotivazioneNa, e.TestId, e.Iterazione, e.Data, e.Operatore
            }.Concat(e.AltriCampi).ToArray());
        }
        writer.Completa();
    }

    private static bool CorrispondeTesto(string cerca, params string?[] campi)
    {
        foreach (var c in campi)
            if (!string.IsNullOrEmpty(c) && c.Contains(cerca, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }
}
