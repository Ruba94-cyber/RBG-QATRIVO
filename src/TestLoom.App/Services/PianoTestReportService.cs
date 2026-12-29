using ClosedXML.Excel;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Report Excel dedicati per Piano Test a Banco e Piano Test a Veicolo
/// (incluso il Confronto con Banco).</summary>
public static partial class PianoTestReportService
{
    private static readonly string[] CampiVenus =
    {
        "Comando (Service)", "ID/Sub-funzione", "Risposta attesa/ottenuta", "ADA", "SGW",
        "Componente Status", "Diagnostic Session", "Description ID"
    };

    private static readonly string[] CampiBreakoutBox =
    {
        "Azione veicolo", "PIN", "Segnale inviato", "Segnali letti", "Risultato atteso",
        "Stato veicolo", "Reazione osservata"
    };

    private sealed record RigaEsitoConfronto(
        string Veicolo, string VeicoloBase, string Gamma, string Componente, string Elemento, string Requisito,
        Esito Esito, string TestId, DateTime Data, OrdineEsito Ordine, string Note);

    /// <summary>Operazione di un Test con le sole componente e i soli veicoli ammessi dai filtri (mai vuoti).</summary>
    private sealed record VocePiano(TestCase Tc, OpReport Op, IReadOnlyList<string> Componente, IReadOnlyList<string> Veicoli);

    private static List<VocePiano> VociDi(IEnumerable<TestCase> tests, FiltroRighe righe, HashSet<string>? esiti,
        bool filtraVeicoli, CancellationToken ct)
    {
        var voci = new List<VocePiano>();
        foreach (var tc in tests)
        {
            ct.ThrowIfCancellationRequested();
            var operazioni = Wave4ReportHelpers.Operazioni(tc);
            if (operazioni.Count == 0) operazioni = Wave4ReportHelpers.OperazioniDichiarate(tc);
            foreach (var op in operazioni)
            {
                var cond = op.Cond;
                var funz = string.IsNullOrWhiteSpace(cond.Funzionalita) ? tc.Funzionalita.FirstOrDefault() ?? "" : cond.Funzionalita.Trim();
                if (!righe.Funzione(funz)) continue;
                var componente = (cond.Componente.Count > 0 ? (IEnumerable<string>)cond.Componente : tc.Componente.Count > 0 ? tc.Componente : new[] { "" })
                    .Select(e => e?.Trim() ?? "").Where(e => righe.Componente(e) && (!op.Prevista || righe.Coppia(tc, funz, e))).ToList();
                var veicoli = (cond.RiguardaDtc && !string.IsNullOrWhiteSpace(cond.DtcVeicolo)
                        ? new[] { cond.DtcVeicolo.Trim() }
                        : tc.VeicoliEffettivi.Count > 0 ? (IEnumerable<string>)tc.VeicoliEffettivi : new[] { "" })
                    .Select(v => v?.Trim() ?? "").Where(v => !filtraVeicoli || righe.Veicolo(v)).ToList();
                if (componente.Count > 0 && veicoli.Count > 0) voci.Add(new VocePiano(tc, op, componente, veicoli));
            }
        }
        return esiti == null ? voci : FiltraPerStatoCorrente(voci, esiti);
    }

    /// <summary>Come la matrice della pagina, il filtro Esito guarda lo stato vincente dell'elemento su componente e veicolo:
    /// restano le operazioni con l'esito filtrato delle sole chiavi che lo hanno ancora come stato corrente.</summary>
    private static List<VocePiano> FiltraPerStatoCorrente(List<VocePiano> voci, HashSet<string> esiti)
    {
        static string Chiave(VocePiano x, string componente, string veicolo) => string.Join('\x1f',
            x.Op.Cond.RiguardaDtc ? $"Guasto:{x.Op.Cond.Guasto!.Trim()} ({x.Op.Cond.DtcPasso ?? PassoDtc.Validazione})" : string.IsNullOrWhiteSpace(x.Op.Cond.Funzionalita) ? x.Tc.Funzionalita.FirstOrDefault() : x.Op.Cond.Funzionalita.Trim(),
            x.Op.Cond.RiguardaDtc ? x.Op.Cond.DtcRequisitoId?.Trim() : "", componente, veicolo).ToUpperInvariant();

        var vincenti = new Dictionary<string, (OrdineEsito Ordine, Esito Esito)>();
        foreach (var x in voci.Where(x => !x.Op.NonRichiesta))
            foreach (var componente in x.Componente)
                foreach (var veicolo in x.Veicoli)
                {
                    var chiave = Chiave(x, componente, veicolo);
                    var ordine = x.Op.Ordine(x.Tc);
                    if (!vincenti.TryGetValue(chiave, out var prec) || ordine.Prevale(prec.Ordine))
                        vincenti[chiave] = (ordine, x.Op.Cond.Esito);
                }

        var risultato = new List<VocePiano>();
        foreach (var x in voci.Where(x => Wave4ReportHelpers.PassaEsito(x.Op.Cond.Esito, esiti)))
        {
            // Veicoli raggruppati per insieme di componente ammesse: di norma resta una sola voce.
            var perVeicolo = x.Veicoli.Select(v => (Veicolo: v, Componente: x.Componente.Where(e =>
                    vincenti.TryGetValue(Chiave(x, e, v), out var w) && Wave4ReportHelpers.PassaEsito(w.Esito, esiti)).ToList()))
                .Where(c => c.Componente.Count > 0);
            foreach (var g in perVeicolo.GroupBy(c => string.Join('\x1f', c.Componente)))
                risultato.Add(x with { Componente = g.First().Componente, Veicoli = g.Select(c => c.Veicolo).ToList() });
        }
        return risultato;
    }

    public static byte[] GeneraExcelBanco(ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        ScriviExcelBanco(ms, filtro, state, operatoreGenerazione, gamme, filtriExtra, ct);
        return ms.ToArray();
    }

    public static void ScriviExcelBanco(Stream output, ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ct.ThrowIfCancellationRequested();
        using var letturaMaster = MasterLetturaScope.Apri();

        var templateByUid = Wave4ReportHelpers.MappaTemplatePerUid(state);
        var gammaPerVeicolo = Wave4ReportHelpers.MappaGammaPerVeicolo(state);
        var filtroGamme = Wave4ReportHelpers.UnisciFiltri(gamme, filtriExtra?.Gamme);
        var righe = new FiltroRighe(state, filtro, filtriExtra, filtroGamme, gammaPerVeicolo);
        var filtroVeicoli = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Veicoli);
        var filtroAssegnatari = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Assegnatari);
        var filtroRequisiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Requisiti);
        var filtroEsiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Esiti);
        var reqById = state.Master.Requisiti.LoadSnapshot()
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var candidati = state.TestCases.GetAll()
            .Where(tc => filtro.Corrisponde(tc)
                && UdtAmbienteLicenzaService.ClassificaAmbitoTest(tc, templateByUid) == AmbitoTestReport.Banco
                && Wave4ReportHelpers.PassaGamma(tc, gammaPerVeicolo, filtroGamme)
                && Wave4ReportHelpers.PassaTestVeicoli(tc, filtroVeicoli)
                && Wave4ReportHelpers.PassaAssegnatario(tc, filtroAssegnatari)
                && Wave4ReportHelpers.PassaRequisitiTest(tc, filtroRequisiti))
            .ToList();
        var voci = VociDi(candidati, righe, filtroEsiti, filtraVeicoli: true, ct);
        var testsBanco = voci.Select(v => v.Tc).Distinct().ToList();
        // La copertura sceglie il vincente fra tutti i Test (anche quelli senza l'esito filtrato) e filtra dopo.
        var testsCopertura = VociDi(candidati, righe, null, filtraVeicoli: true, ct).Select(v => v.Tc).Distinct().ToList();

        var ncsBanco = Wave4ReportHelpers.FiltraNcPerTest(state.NonConformita.CandidatePerTest(testsBanco), testsBanco)
            .Where(righe.Nc).ToList();
        var ncApertePerUid = Wave4ReportHelpers.IndiceNcPerTestUid(ncsBanco.Where(n => n.Stato == StatoNonConformita.Aperta), testsBanco);
        var testPerUid = testsBanco.Where(t => t.Uid != Guid.Empty).GroupBy(t => t.Uid).ToDictionary(g => g.Key, g => g.First());
        var testPerId = testsBanco.Where(t => !string.IsNullOrWhiteSpace(t.Id)).GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        using var wb = new XLWorkbook();
        var sottotitolo = $"Generato il {DateTime.Now:dd/MM/yyyy HH:mm} da {operatoreGenerazione} · Solo test a Banco (esclusi UnitLogger e Veicolo) · Filtri: {filtro.Descrizione(CampoSistemaCatalogoService.EtichettePerChiave(state))}"
            + (filtroGamme != null && (filtriExtra?.Gamme == null || filtriExtra.Gamme.Count == 0) ? $" · Gamma: {string.Join(", ", filtroGamme)}" : "")
            + filtriExtra?.Sottotitolo(reportUdt: false)
            + " · % OK su applicabili (operazioni non N/A, NT incluse)";

        ScriviLegendaNorma(wb, banco: true, sottotitolo);
        var copertura = ScriviCoperturaRequisiti(wb, "Copertura Requisiti (Banco)", testsCopertura, reqById, NcTutte(state, testsCopertura, righe), righe, filtroRequisiti, filtroEsiti, includiVeicoloMeta: false, ct);
        ScriviTestOnBench(wb, voci, ct);
        ScriviDtcInjectionBanco(wb, voci, ct);
        foreach (var foglio in new[] { "Copertura Requisiti (Banco)", "Test On Bench", "Guasto Injection" }) Wave4ReportHelpers.ColoraStati(wb, foglio, "Esito");
        var baseline = ScriviBaseline(wb, testsBanco, righe, banco: true, ct);
        ScriviCriteri(wb, banco: true, copertura, baseline, ncsBanco, voci, Array.Empty<RigaConfronto>(), HaFiltriOltreAlVeicolo(filtro, filtriExtra, filtroGamme), sottotitolo);
        ScriviRiepilogoBanco(wb, testsBanco, voci, ncApertePerUid, ncsBanco, sottotitolo, ct);
        Wave4ReportHelpers.ScriviTabellaNc(wb, "Anomalie (NC)", ncsBanco, testPerUid, testPerId, righe, ct);

        wb.SaveAs(output);
    }

    public static byte[] GeneraExcelVeicolo(ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        ScriviExcelVeicolo(ms, filtro, state, operatoreGenerazione, gamme, filtriExtra, ct);
        return ms.ToArray();
    }

    public static void ScriviExcelVeicolo(Stream output, ReportFilter filtro, AppState state, string operatoreGenerazione,
        IReadOnlyCollection<string>? gamme = null, FiltroReportDedicato? filtriExtra = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ct.ThrowIfCancellationRequested();
        using var letturaMaster = MasterLetturaScope.Apri();

        var templateByUid = Wave4ReportHelpers.MappaTemplatePerUid(state);
        var gammaPerVeicolo = Wave4ReportHelpers.MappaGammaPerVeicolo(state);
        var filtroGamme = Wave4ReportHelpers.UnisciFiltri(gamme, filtriExtra?.Gamme);
        var filtroVeicoliExtra = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Veicoli);
        var filtroAssegnatari = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Assegnatari);
        var filtroRequisiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Requisiti);
        var filtroEsiti = Wave4ReportHelpers.CreaFiltroSet(filtriExtra?.Esiti);
        var righe = new FiltroRighe(state, filtro, filtriExtra, filtroGamme, gammaPerVeicolo);
        // Lato banco del confronto: valgono componente e funzionalita', non i veicoli (abbinati per nome base o gamma).
        var righeBanco = new FiltroRighe(state, new ReportFilter { Componente = filtro.Componente },
            new FiltroReportDedicato { Categorie = filtriExtra?.Categorie, Funzionalita = filtriExtra?.Funzionalita }, null, gammaPerVeicolo);

        // Quando uno o più veicoli sono selezionati, il confronto banco include solo banchi
        // dello stesso veicolo base o della stessa gamma (niente "Solo Banco" estranei al veicolo).
        // Con filtro di pagina e di matrice insieme vale l'intersezione (anche vuota).
        var veicoliSelezionati = Wave4ReportHelpers.CreaFiltroSet(filtro.Veicoli);
        if (filtroVeicoliExtra != null)
        {
            if (veicoliSelezionati == null) veicoliSelezionati = filtroVeicoliExtra;
            else veicoliSelezionati.IntersectWith(filtroVeicoliExtra);
        }
        HashSet<string>? veicoliBaseFiltro = null;
        HashSet<string>? gammeVeicoliSelezionati = null;
        if (veicoliSelezionati != null)
        {
            veicoliBaseFiltro = new HashSet<string>(
                veicoliSelezionati.Select(Wave4ReportHelpers.NormalizzaVeicoloBase).Where(v => v.Length > 0),
                StringComparer.OrdinalIgnoreCase);
            gammeVeicoliSelezionati = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in veicoliSelezionati)
                if (gammaPerVeicolo.TryGetValue(v, out var gv) && !string.IsNullOrWhiteSpace(gv))
                    gammeVeicoliSelezionati.Add(gv);
        }

        var reqById = state.Master.Requisiti.LoadSnapshot()
            .Where(r => !string.IsNullOrWhiteSpace(r.Id))
            .GroupBy(r => r.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        // Per il lato Banco applichiamo solo i filtri trasversali (componente/Date), lasciando liberi Veicoli/Template
        // così "Banco-Test-<Veicolo>" può comunque abbinarsi al veicolo filtrato.
        var filtroBanco = new ReportFilter
        {
            Componente = filtro.Componente,
            DataDa = filtro.DataDa,
            DataA = filtro.DataA,
        };

        var tutti = state.TestCases.GetAll();
        var testsVeicolo = new List<TestCase>();
        var testsBancoConfronto = new List<TestCase>();
        foreach (var tc in tutti)
        {
            ct.ThrowIfCancellationRequested();
            var ambito = UdtAmbienteLicenzaService.ClassificaAmbitoTest(tc, templateByUid);
            if (ambito == AmbitoTestReport.Veicolo
                && filtro.Corrisponde(tc)
                && Wave4ReportHelpers.PassaGamma(tc, gammaPerVeicolo, filtroGamme)
                && Wave4ReportHelpers.PassaTestVeicoli(tc, filtroVeicoliExtra)
                && Wave4ReportHelpers.PassaAssegnatario(tc, filtroAssegnatari)
                && Wave4ReportHelpers.PassaRequisitiTest(tc, filtroRequisiti))
            {
                testsVeicolo.Add(tc);
            }
            else if (ambito == AmbitoTestReport.Banco
                && filtroBanco.Corrisponde(tc)
                && Wave4ReportHelpers.PassaGamma(tc, gammaPerVeicolo, filtroGamme)
                && BancoPertinentePerVeicoli(tc, gammaPerVeicolo, veicoliBaseFiltro, gammeVeicoliSelezionati))
            {
                testsBancoConfronto.Add(tc);
            }
        }

        // Confronto: si riducono tutte le operazioni e poi si filtra per esito, altrimenti un lato filtrato sembrerebbe mancante.
        var vociConfronto = VociDi(testsVeicolo, righe, null, filtraVeicoli: true, ct);
        var voci = VociDi(testsVeicolo, righe, filtroEsiti, filtraVeicoli: true, ct);
        var testsCopertura = vociConfronto.Select(v => v.Tc).Distinct().ToList();
        testsVeicolo = voci.Select(v => v.Tc).Distinct().ToList();
        var righeConfronto = CostruisciConfrontoBancoVeicolo(
                VociDi(testsBancoConfronto, righeBanco, null, filtraVeicoli: false, ct), vociConfronto,
                gammaPerVeicolo, veicoliBaseFiltro, ct)
            .Where(r => filtroEsiti == null || (r.EsitoB is { } b && Wave4ReportHelpers.PassaEsito(b, filtroEsiti))
                || (r.EsitoV is { } v && Wave4ReportHelpers.PassaEsito(v, filtroEsiti)))
            .ToList();
        var ncsVeicolo = Wave4ReportHelpers.FiltraNcPerTest(state.NonConformita.CandidatePerTest(testsVeicolo), testsVeicolo)
            .Where(righe.Nc).ToList();
        var ncApertePerUid = Wave4ReportHelpers.IndiceNcPerTestUid(ncsVeicolo.Where(n => n.Stato == StatoNonConformita.Aperta), testsVeicolo);
        var testPerUid = testsVeicolo.Where(t => t.Uid != Guid.Empty).GroupBy(t => t.Uid).ToDictionary(g => g.Key, g => g.First());
        var testPerId = testsVeicolo.Where(t => !string.IsNullOrWhiteSpace(t.Id)).GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        using var wb = new XLWorkbook();
        var bancoSenza = new List<string>();
        if (filtroAssegnatari != null) bancoSenza.Add("Assegnatario");
        if (filtroRequisiti != null) bancoSenza.Add("Requisito");
        if (filtro.TemplateUid.Count > 0) bancoSenza.Add("Tipo test");
        if (filtro.CampiCustom.Values.Any(v => v.Count > 0)) bancoSenza.Add("Campi personalizzati");
        if (filtro.HaFiltroTempo) bancoSenza.Add("Tempo");
        var sottotitolo = $"Generato il {DateTime.Now:dd/MM/yyyy HH:mm} da {operatoreGenerazione} · Solo test a Veicolo (esclusi UnitLogger e Banco) · Filtri: {filtro.Descrizione(CampoSistemaCatalogoService.EtichettePerChiave(state))}"
            + (filtroGamme != null && (filtriExtra?.Gamme == null || filtriExtra.Gamme.Count == 0) ? $" · Gamma: {string.Join(", ", filtroGamme)}" : "")
            + filtriExtra?.Sottotitolo(reportUdt: false)
            + (bancoSenza.Count > 0 ? $" · Lato banco del confronto, filtri NON applicati: {string.Join(", ", bancoSenza)}" : "")
            + " · % OK su applicabili (operazioni non N/A, NT incluse)";

        ScriviLegendaNorma(wb, banco: false, sottotitolo);
        var copertura = ScriviCoperturaRequisiti(wb, "Copertura Requisiti (Veicolo)", testsCopertura, reqById, NcTutte(state, testsCopertura, righe), righe, filtroRequisiti, filtroEsiti, includiVeicoloMeta: true, ct);
        ScriviTestAVeicolo(wb, voci, ct);
        ScriviFoglioConfronto(wb, righeConfronto, ct);
        foreach (var foglio in new[] { "Copertura Requisiti (Veicolo)", "Test a Veicolo" }) Wave4ReportHelpers.ColoraStati(wb, foglio, "Esito");
        Wave4ReportHelpers.ColoraStati(wb, "Confronto con Banco", "Esito Banco", "Esito Veicolo");
        var baseline = ScriviBaseline(wb, testsVeicolo, righe, banco: false, ct);
        ScriviCriteri(wb, banco: false, copertura, baseline, ncsVeicolo, voci, righeConfronto, HaFiltriOltreAlVeicolo(filtro, filtriExtra, filtroGamme), sottotitolo);
        ScriviRiepilogoVeicolo(wb, testsVeicolo, voci, righeConfronto, ncApertePerUid, ncsVeicolo, sottotitolo, ct);
        Wave4ReportHelpers.ScriviTabellaNc(wb, "Anomalie (NC)", ncsVeicolo, testPerUid, testPerId, righe, ct);

        wb.SaveAs(output);
    }

    private static bool HaFiltriOltreAlVeicolo(ReportFilter filtro, FiltroReportDedicato? extra, HashSet<string>? gamme) =>
        filtro.Componente.Count > 0 || filtro.DataDa != null || filtro.DataA != null || filtro.TemplateUid.Count > 0 || filtro.HaFiltroTempo
        || filtro.Operatore.Count > 0 || filtro.Strumento.Count > 0 || filtro.CampiCustom.Values.Any(v => v.Count > 0) || gamme is { Count: > 0 }
        || extra is { Categorie.Count: > 0 } or { Funzionalita.Count: > 0 } or { Assegnatari.Count: > 0 } or { Requisiti.Count: > 0 } or { Esiti.Count: > 0 };

    private static Dictionary<Guid, List<NonConformita>> NcTutte(AppState state, IReadOnlyList<TestCase> tests, FiltroRighe righe) =>
        Wave4ReportHelpers.IndiceNcPerTestUid(
            Wave4ReportHelpers.FiltraNcPerTest(state.NonConformita.CandidatePerTest(tests), tests)
                .Where(righe.Nc), tests);

    private static bool BancoPertinentePerVeicoli(TestCase tc, IReadOnlyDictionary<string, string> gammaPerVeicolo,
        HashSet<string>? veicoliBaseFiltro, HashSet<string>? gammeVeicoliSelezionati)
    {
        if (veicoliBaseFiltro == null) return true;
        foreach (var v in tc.VeicoliEffettivi)
        {
            var baseV = Wave4ReportHelpers.NormalizzaVeicoloBase(v);
            if (veicoliBaseFiltro.Contains(baseV)) return true;
            if (gammeVeicoliSelezionati is { Count: > 0 }
                && gammaPerVeicolo.TryGetValue(v.Trim(), out var gv)
                && gammeVeicoliSelezionati.Contains(gv))
                return true;
        }
        return false;
    }

    private sealed record StatPiano(string Componente, string Veicolo, Condizione Op, TestCase Tc);

    private static List<StatPiano> Statistiche(IReadOnlyList<VocePiano> voci) =>
        (from x in voci
         where !x.Op.NonRichiesta
         from v in x.Veicoli
         from e in x.Componente
         select new StatPiano(e, v, x.Op.Cond, x.Tc)).ToList();

    private static int ContaNc(IEnumerable<StatPiano> stats, IReadOnlyDictionary<Guid, List<NonConformita>> ncApertePerUid) =>
        stats.SelectMany(x => Wave4ReportHelpers.FiltraNcPerRiga(ncApertePerUid, new[] { x.Tc.Uid }, x.Componente, x.Veicolo,
                x.Op.Funzionalita?.Trim() ?? ""))
            .DistinctBy(n => n.Uid).Count();

    private static void ScriviRiepilogoBanco(XLWorkbook wb, IReadOnlyList<TestCase> tests, IReadOnlyList<VocePiano> voci,
        IReadOnlyDictionary<Guid, List<NonConformita>> ncApertePerUid, IReadOnlyList<NonConformita> ncs, string sottotitolo, CancellationToken ct)
    {
        var ws = wb.Worksheets.Add("Riepilogo Management");
        Wave4ReportHelpers.StileTitolo(ws, "Piano Test a Banco — Riepilogo Management", sottotitolo, 11);

        var stats = Statistiche(voci);

        var hKpi = new[] { "Test Banco", "Requisiti coperti", "Op. OK", "Op. DEV", "Op. NOK", "Op. N/A", "Op. NT", "% OK", "Guasto OK", "Guasto NOK", "NC Aperte" };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 4, hKpi);
        var ok = stats.Count(x => x.Op.Esito == Esito.Conforme);
        var dev = stats.Count(x => x.Op.Esito == Esito.ConformeConDeviazioni);
        var nok = stats.Count(x => x.Op.Esito == Esito.NonConforme);
        var na = stats.Count(x => x.Op.Esito is Esito.NonApplicabile or Esito.NonEseguitoNA);
        var nt = stats.Count - ok - dev - nok - na;
        var reqs = tests.SelectMany(t => t.RequisitoId).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var ncAperte = ncs.Count(n => n.Stato == StatoNonConformita.Aperta);

        ws.Cell(5, 1).Value = tests.Count;
        ws.Cell(5, 2).Value = reqs;
        ws.Cell(5, 3).Value = ok;
        ws.Cell(5, 4).Value = dev;
        ws.Cell(5, 5).Value = nok;
        ws.Cell(5, 6).Value = na;
        ws.Cell(5, 7).Value = nt;
        Wave4ReportHelpers.ScriviPercentuale(ws.Cell(5, 8), ok, stats.Count - na);
        ws.Cell(5, 9).Value = stats.Count(x => x.Op.RiguardaDtc && x.Op.Esito == Esito.Conforme);
        ws.Cell(5, 10).Value = stats.Count(x => x.Op.RiguardaDtc && x.Op.Esito == Esito.NonConforme);
        ws.Cell(5, 11).Value = ncAperte;

        var hTab = new[] { "Componente", "Veicolo / Banco", "Test Banco", "Requisiti", "Op. OK", "Op. DEV", "Op. NOK", "Op. N/A", "Op. NT", "% OK", "Guasto OK", "Guasto NOK", "NC Aperte" };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 7, hTab);
        var row = 8;
        foreach (var g in stats.GroupBy(x => (x.Componente.ToUpperInvariant(), x.Veicolo.ToUpperInvariant()))
            .OrderBy(g => g.First().Componente, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.First().Veicolo, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var list = g.ToList();
            var primo = list[0];
            var tcs = list.Select(x => x.Tc).DistinctBy(t => t.Uid).ToList();
            var gOk = list.Count(x => x.Op.Esito == Esito.Conforme);
            var gDev = list.Count(x => x.Op.Esito == Esito.ConformeConDeviazioni);
            var gNok = list.Count(x => x.Op.Esito == Esito.NonConforme);
            var gNa = list.Count(x => x.Op.Esito is Esito.NonApplicabile or Esito.NonEseguitoNA);
            var gNt = list.Count - gOk - gDev - gNok - gNa;
            var gReq = tcs.SelectMany(t => t.RequisitoId).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var gNc = ContaNc(list, ncApertePerUid);

            ws.Cell(row, 1).Value = Wave4ReportHelpers.TestoSicuro(primo.Componente);
            ws.Cell(row, 2).Value = Wave4ReportHelpers.TestoSicuro(primo.Veicolo);
            ws.Cell(row, 3).Value = tcs.Count;
            ws.Cell(row, 4).Value = gReq;
            ws.Cell(row, 5).Value = gOk;
            ws.Cell(row, 6).Value = gDev;
            ws.Cell(row, 7).Value = gNok;
            ws.Cell(row, 8).Value = gNa;
            ws.Cell(row, 9).Value = gNt;
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 10), gOk, list.Count - gNa);
            ws.Cell(row, 11).Value = list.Count(x => x.Op.RiguardaDtc && x.Op.Esito == Esito.Conforme);
            ws.Cell(row, 12).Value = list.Count(x => x.Op.RiguardaDtc && x.Op.Esito == Esito.NonConforme);
            ws.Cell(row, 13).Value = gNc;
            row++;
        }
        ws.Columns().AdjustToContents(1, Math.Min(row, 200));
    }

    private static void ScriviRiepilogoVeicolo(XLWorkbook wb, IReadOnlyList<TestCase> tests, IReadOnlyList<VocePiano> voci,
        IReadOnlyList<RigaConfronto> confronti, IReadOnlyDictionary<Guid, List<NonConformita>> ncApertePerUid,
        IReadOnlyList<NonConformita> ncs,
        string sottotitolo, CancellationToken ct)
    {
        var ws = wb.Worksheets.Add("Riepilogo Management");
        Wave4ReportHelpers.StileTitolo(ws, "Piano Test a Veicolo — Riepilogo Management e Confronto Banco", sottotitolo, 13);

        var stats = Statistiche(voci);

        var allineati = 0;
        var discrepanze = 0;
        var confrontiPerGruppo = new Dictionary<(string Veicolo, string Componente), (int Allineati, int Discrepanze)>();
        foreach (var c in confronti)
        {
            var isAll = c.StatoConfronto.StartsWith("Allineato", StringComparison.OrdinalIgnoreCase);
            var isDisc = c.StatoConfronto.StartsWith("Discrepanza", StringComparison.OrdinalIgnoreCase);
            if (!isAll && !isDisc) continue;
            if (isAll) allineati++;
            if (isDisc) discrepanze++;
            var key = (c.Veicolo.ToUpperInvariant(), c.Componente.ToUpperInvariant());
            var curr = confrontiPerGruppo.GetValueOrDefault(key);
            confrontiPerGruppo[key] = (curr.Allineati + (isAll ? 1 : 0), curr.Discrepanze + (isDisc ? 1 : 0));
        }

        var reqs = tests.SelectMany(t => t.RequisitoId).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var ncAperte = ncs.Count(n => n.Stato == StatoNonConformita.Aperta);

        var hKpi = new[] { "Test Veicolo", "Requisiti coperti", "Op. OK", "Op. DEV", "Op. NOK", "Op. N/A", "Op. NT", "% OK", "Allineati con Banco", "Discrepanze Banco", "NC Aperte" };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 4, hKpi);
        var ok = stats.Count(x => x.Op.Esito == Esito.Conforme);
        var dev = stats.Count(x => x.Op.Esito == Esito.ConformeConDeviazioni);
        var nok = stats.Count(x => x.Op.Esito == Esito.NonConforme);
        var na = stats.Count(x => x.Op.Esito is Esito.NonApplicabile or Esito.NonEseguitoNA);
        var nt = stats.Count - ok - dev - nok - na;

        ws.Cell(5, 1).Value = tests.Count;
        ws.Cell(5, 2).Value = reqs;
        ws.Cell(5, 3).Value = ok;
        ws.Cell(5, 4).Value = dev;
        ws.Cell(5, 5).Value = nok;
        ws.Cell(5, 6).Value = na;
        ws.Cell(5, 7).Value = nt;
        Wave4ReportHelpers.ScriviPercentuale(ws.Cell(5, 8), ok, stats.Count - na);
        ws.Cell(5, 9).Value = allineati;
        ws.Cell(5, 10).Value = discrepanze;
        ws.Cell(5, 11).Value = ncAperte;
        if (discrepanze > 0) ws.Cell(5, 10).Style.Fill.BackgroundColor = Wave4ReportHelpers.ColNok;

        var hTab = new[] { "Veicolo", "Componente", "Test Veicolo", "Requisiti", "Op. OK", "Op. DEV", "Op. NOK", "Op. N/A", "Op. NT", "% OK", "Allineati", "Discrepanze", "NC Aperte" };
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 7, hTab);
        var row = 8;
        foreach (var g in stats.GroupBy(x => (x.Veicolo.ToUpperInvariant(), x.Componente.ToUpperInvariant()))
            .OrderBy(g => g.First().Veicolo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.First().Componente, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var list = g.ToList();
            var primo = list[0];
            var tcs = list.Select(x => x.Tc).DistinctBy(t => t.Uid).ToList();
            var gOk = list.Count(x => x.Op.Esito == Esito.Conforme);
            var gDev = list.Count(x => x.Op.Esito == Esito.ConformeConDeviazioni);
            var gNok = list.Count(x => x.Op.Esito == Esito.NonConforme);
            var gNa = list.Count(x => x.Op.Esito is Esito.NonApplicabile or Esito.NonEseguitoNA);
            var gNt = list.Count - gOk - gDev - gNok - gNa;
            var gReq = tcs.SelectMany(t => t.RequisitoId).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var gNc = ContaNc(list, ncApertePerUid);
            var (gAll, gDisc) = confrontiPerGruppo.GetValueOrDefault(g.Key);

            ws.Cell(row, 1).Value = Wave4ReportHelpers.TestoSicuro(primo.Veicolo);
            ws.Cell(row, 2).Value = Wave4ReportHelpers.TestoSicuro(primo.Componente);
            ws.Cell(row, 3).Value = tcs.Count;
            ws.Cell(row, 4).Value = gReq;
            ws.Cell(row, 5).Value = gOk;
            ws.Cell(row, 6).Value = gDev;
            ws.Cell(row, 7).Value = gNok;
            ws.Cell(row, 8).Value = gNa;
            ws.Cell(row, 9).Value = gNt;
            Wave4ReportHelpers.ScriviPercentuale(ws.Cell(row, 10), gOk, list.Count - gNa);
            ws.Cell(row, 11).Value = gAll;
            ws.Cell(row, 12).Value = gDisc;
            ws.Cell(row, 13).Value = gNc;
            row++;
        }
        ws.Columns().AdjustToContents(1, Math.Min(row, 200));
    }

    /// <summary>Una NC collegata solo a operazioni guasto di altri requisiti non riguarda questo requisito.</summary>
    private static bool NcDelRequisito(NonConformita nc, string requisito, IEnumerable<Guid> testUids, IReadOnlyDictionary<Guid, TestCase> testPerUid)
    {
        var precise = false;
        foreach (var uid in testUids)
        {
            if (!testPerUid.TryGetValue(uid, out var tc) || Wave4ReportHelpers.OperazioniDellaNc(nc, tc) is not { } operazioni) continue;
            precise = true;
            if (operazioni.Any(c => string.IsNullOrWhiteSpace(c.DtcRequisitoId) || c.DtcRequisitoId.Trim().Equals(requisito, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return !precise;
    }

    private static void RaccogliDtc(Dictionary<string, Dictionary<(string Guasto, PassoDtc Passo), (OrdineEsito Ordine, Esito Esito)>> dtcPerRiga,
        string chiave, TestCase tc, Esecuzione? esec, string requisito, string componente, string veicolo)
    {
        if (esec == null) return;
        var tentativo = 0;
        var nonRichieste = Wave4ReportHelpers.DevalidazioniNonRichieste(esec.CondizioniEffettive);
        foreach (var c in esec.CondizioniEffettive)
        {
            tentativo++;
            if (string.IsNullOrWhiteSpace(c.Guasto) || nonRichieste.Contains(c.Uid)
                || !string.Equals(c.DtcRequisitoId?.Trim(), requisito, StringComparison.OrdinalIgnoreCase)
                || (c.Componente.Count > 0 && !c.Componente.Contains(componente, StringComparer.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(c.DtcVeicolo) && !c.DtcVeicolo.Trim().Equals(veicolo, StringComparison.OrdinalIgnoreCase))) continue;
            if (!dtcPerRiga.TryGetValue(chiave, out var esiti)) dtcPerRiga[chiave] = esiti = new();
            var voce = (c.Guasto.Trim().ToUpperInvariant(), c.DtcPasso ?? PassoDtc.Validazione);
            var ordine = new OrdineEsito(c.Esito.EEseguito(), esec.Data, tc.Id, tc.Esecuzioni.Count - 1, tentativo);
            if (!esiti.TryGetValue(voce, out var prec) || ordine.Prevale(prec.Ordine)) esiti[voce] = (ordine, c.Esito);
        }
    }

    /// <summary>Es. "5 guasto: 3 OK, 1 NOK (P0100), 1 da completare". Vuoto se il requisito non ha operazioni guasto.</summary>
    private static string DescriviDtc(Dictionary<(string Guasto, PassoDtc Passo), (OrdineEsito Ordine, Esito Esito)>? esiti)
    {
        if (esiti == null) return "";
        var perDtc = esiti.GroupBy(e => e.Key.Guasto).Select(g => (Guasto: g.Key, Esiti: g.Select(e => e.Value.Esito).ToList())).ToList();
        static bool Na(Esito e) => e is Esito.NonApplicabile or Esito.NonEseguitoNA;
        var nok = perDtc.Where(d => d.Esiti.Contains(Esito.NonConforme)).Select(d => d.Guasto).Order().ToList();
        var resto = perDtc.Where(d => !d.Esiti.Contains(Esito.NonConforme)).ToList();
        var na = resto.Count(d => d.Esiti.All(Na));
        var dev = resto.Count(d => d.Esiti.Contains(Esito.ConformeConDeviazioni));
        var ok = resto.Count(d => !d.Esiti.All(Na) && d.Esiti.All(e => e == Esito.Conforme || Na(e)));
        var aperti = resto.Count - na - dev - ok;
        var parti = new List<string>();
        if (ok > 0) parti.Add($"{ok} OK");
        if (dev > 0) parti.Add($"{dev} DEV");
        if (nok.Count > 0) parti.Add($"{nok.Count} NOK ({string.Join(", ", nok.Take(10))}{(nok.Count > 10 ? ", …" : "")})");
        if (na > 0) parti.Add($"{na} N/A");
        if (aperti > 0) parti.Add($"{aperti} da completare");
        return $"{perDtc.Count} guasto: {string.Join(", ", parti)}";
    }

    private static EsitoCopertura ScriviCoperturaRequisiti(XLWorkbook wb, string nomeFoglio, IReadOnlyList<TestCase> tests,
        IReadOnlyDictionary<string, Requisito> reqById, IReadOnlyDictionary<Guid, List<NonConformita>> ncPerUid,
        FiltroRighe righe, HashSet<string>? filtroRequisiti, HashSet<string>? filtroEsiti, bool includiVeicoloMeta, CancellationToken ct)
    {
        var headers = includiVeicoloMeta
            ? new[] { "Requisito", "Titolo", "Tipo", "Componente", "Veicolo", "Esito", "Stato ultimo esito", "Matricola", "Baseline SW", "Baseline HW", "ID Test", "REV", "Data", "NC Aperte", "Segnalazioni (NC)", "Ticket TICKET/Ticketing", "Guasto del requisito" }
            : new[] { "Requisito", "Titolo", "Tipo", "Componente", "Veicolo", "Esito", "Stato ultimo esito", "ID Test", "REV", "Data", "NC Aperte", "Segnalazioni (NC)", "Ticket TICKET/Ticketing", "Guasto del requisito" };
        var testPerUid = tests.Where(t => t.Uid != Guid.Empty).DistinctBy(t => t.Uid).ToDictionary(t => t.Uid);
        // Ultimo esito di ogni passo dei guasti del requisito: chiave della riga -> (guasto, passo) -> esito.
        var dtcPerRiga = new Dictionary<string, Dictionary<(string Guasto, PassoDtc Passo), (OrdineEsito Ordine, Esito Esito)>>(StringComparer.OrdinalIgnoreCase);

        var rows = new Dictionary<string, (string Req, string Componente, string Vei, Esito Esito, string Matricola, string Sw, string Hw, string TestId, int Rev, DateTime Data, OrdineEsito Ordine, HashSet<Guid> TestUids)>(StringComparer.OrdinalIgnoreCase);

        foreach (var tc in tests)
        {
            ct.ThrowIfCancellationRequested();
            var esec = tc.RevisioniNeiReport().LastOrDefault();
            // Include sia i requisiti a livello di Test sia eventuali DtcRequisitoId collegati solo alle operazioni guasto.
            var reqSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in tc.RequisitoId)
                if (!string.IsNullOrWhiteSpace(r)) reqSet.Add(r.Trim());
            if (esec != null)
                foreach (var c in esec.CondizioniEffettive)
                    if (!string.IsNullOrWhiteSpace(c.DtcRequisitoId)) reqSet.Add(c.DtcRequisitoId.Trim());
            if (filtroRequisiti != null) reqSet.IntersectWith(filtroRequisiti);
            if (reqSet.Count == 0) continue;

            var data = esec?.Data is { } d && d != default ? d : tc.UltimaModifica;
            // Revisione senza operazioni effettive (dati storici/importati): vale il suo Esito, come nella matrice.
            var esito = esec is { CondizioniEffettive.Count: 0 } ? esec.Esito : esec?.EsitoCalcolato ?? tc.StatoCorrente ?? Esito.DaEseguire;
            var rev = esec?.Iterazione ?? 0;
            var ordine = new OrdineEsito(esito.EEseguito(), esec?.Data ?? DateTime.MinValue, tc.Id, tc.Esecuzioni.Count - 1, 0);
            var componenti = tc.Componente.Count > 0 ? (IEnumerable<string>)tc.Componente : new[] { "" };
            var veicoliTest = tc.VeicoliEffettivi.Count > 0 ? tc.VeicoliEffettivi : new List<string> { "" };
            foreach (var req in reqSet)
            {
                // Un requisito presente solo sulle operazioni guasto vale per il veicolo dell'operazione.
                var veicoli = veicoliTest;
                if (!tc.RequisitoId.Contains(req, StringComparer.OrdinalIgnoreCase) && esec != null)
                {
                    var diOperazione = esec.CondizioniEffettive
                        .Where(c => string.Equals(c.DtcRequisitoId?.Trim(), req, StringComparison.OrdinalIgnoreCase))
                        .SelectMany(c => string.IsNullOrWhiteSpace(c.DtcVeicolo) ? veicoliTest : new[] { c.DtcVeicolo.Trim() })
                        .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    if (diOperazione.Count > 0) veicoli = diOperazione;
                }
                foreach (var componente in componenti.Select(e => e.Trim()).Where(righe.Componente))
                    foreach (var vei in veicoli.Select(v => v.Trim()).Where(v => righe.Veicolo(v)))
                    {
                        var chiave = $"{req}\x1f{componente}\x1f{vei}";
                        var esiste = rows.TryGetValue(chiave, out var prev);
                        var uids = esiste ? prev.TestUids : new HashSet<Guid>();
                        uids.Add(tc.Uid);
                        RaccogliDtc(dtcPerRiga, chiave, tc, esec, req, componente, vei);
                        if (!esiste || ordine.Prevale(prev.Ordine))
                            rows[chiave] = (req, componente, vei, esito, esec?.Matricola ?? "", esec?.BaselineSw ?? "", esec?.BaselineHw ?? "", tc.Id, rev, data, ordine, uids);
                    }
            }
        }

        var senzaNc = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var writer = new ExcelExportTableWriter(wb, nomeFoglio, headers);
        foreach (var r in rows.Values.Where(x => Wave4ReportHelpers.PassaEsito(x.Esito, filtroEsiti)).OrderBy(x => x.Req, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Componente, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            reqById.TryGetValue(r.Req, out var reqObj);
            var tipo = reqObj == null ? "" : RequisitoApplicabilita.ED4D(reqObj) ? "Extra" : "Standard";
            var ncRiga = Wave4ReportHelpers.FiltraNcPerRiga(ncPerUid, r.TestUids, r.Componente, r.Vei, "")
                .Where(nc => NcDelRequisito(nc, r.Req, r.TestUids, testPerUid)).ToList();
            if (r.Esito == Esito.NonConforme && ncRiga.Count == 0) senzaNc.Add(r.Req);
            var ncCount = ncRiga.Count(n => n.Stato == StatoNonConformita.Aperta);
            var segnalazioni = string.Join(", ", ncRiga.Select(n => n.Stato == StatoNonConformita.Aperta ? n.Id : $"{n.Id} (chiusa)"));
            var ticket = string.Join(", ", ncRiga.SelectMany(n => n.CollegamentiPolarion).Select(c => c.Codice.Trim())
                .Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            var guasto = DescriviDtc(dtcPerRiga.GetValueOrDefault($"{r.Req}\x1f{r.Componente}\x1f{r.Vei}"));
            if (includiVeicoloMeta)
                writer.AggiungiRiga(r.Req, new object?[] { r.Req, reqObj?.Testo ?? "", tipo, r.Componente, r.Vei, EsitoNorma(r.Esito), r.Esito.Label(), r.Matricola, r.Sw, r.Hw, r.TestId, r.Rev, r.Data, ncCount, segnalazioni, ticket, guasto });
            else
                writer.AggiungiRiga(r.Req, new object?[] { r.Req, reqObj?.Testo ?? "", tipo, r.Componente, r.Vei, EsitoNorma(r.Esito), r.Esito.Label(), r.TestId, r.Rev, r.Data, ncCount, segnalazioni, ticket, guasto });
        }
        // Requisiti mai provati: senza queste righe la copertura sembrerebbe completa. Con un filtro sull'esito restano solo se comprende "da eseguire".
        var provati = rows.Values.Select(r => r.Req).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var nonTestati = reqById.Values.Where(q => !q.Archiviata && !provati.Contains(q.Id.Trim())
                && (filtroRequisiti == null || filtroRequisiti.Contains(q.Id)) && RequisitoNellaSelezione(q, righe))
            .OrderBy(q => q.Id, StringComparer.OrdinalIgnoreCase).ToList();
        if (Wave4ReportHelpers.PassaEsito(Esito.DaEseguire, filtroEsiti))
            foreach (var q in nonTestati)
            {
                ct.ThrowIfCancellationRequested();
                var valori = new object?[headers.Length];
                (valori[0], valori[1], valori[2], valori[5]) = (q.Id, q.Testo, RequisitoApplicabilita.ED4D(q) ? "Extra" : "Standard", EsitoNorma(Esito.DaEseguire));
                writer.AggiungiRiga(q.Id, valori);
            }
        writer.Completa();
        var senzaEsito = rows.Values.Where(r => EsitoNorma(r.Esito) == "Non Testato").Select(r => r.Req).Concat(nonTestati.Select(q => q.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        return new EsitoCopertura(provati.Count + nonTestati.Count, senzaEsito, senzaNc.ToList());
    }

    private static void ScriviTestOnBench(XLWorkbook wb, IReadOnlyList<VocePiano> voci, CancellationToken ct)
    {
        var headers = new[]
        {
            "Componente", "Veicolo / Banco", "Comando", "ID", "Risposta", "ADA", "SGW",
            "Componente Status", "Diagnostic Session", "Description ID", "Esito", "Note",
            "Funzionalità", "Requisiti", "Strumento", "Altri campi strumento", "Durata (min)", "ID Test", "REV", "Data", "Operatore"
        };
        var writer = new ExcelExportTableWriter(wb, "Test On Bench", headers);
        foreach (var voce in voci)
        {
            ct.ThrowIfCancellationRequested();
            var (tc, cond, esec) = (voce.Tc, voce.Op.Cond, voce.Op.Esec);
            if (cond.RiguardaDtc) continue;
            var reqs = string.Join(", ", tc.RequisitoId);
            var veicoli = string.Join(", ", voce.Veicoli);
            var data = voce.Op.DataVisibile(tc);
            var rev = esec?.Iterazione ?? 0;
            var componente = string.Join(", ", voce.Componente);
            writer.AggiungiRiga($"{tc.Id}/R{rev}", new object?[]
            {
                componente, veicoli,
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "Comando (Service)") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "ID/Sub-funzione") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "Risposta attesa/ottenuta") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "ADA") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "SGW") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "Componente Status") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "Diagnostic Session") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "ValidationTool", "Description ID") ?? "",
                cond.Esito.Label(),
                Wave4ReportHelpers.UnisciNote(cond.Nota, cond.DescrizioneDeviazione, cond.DescrizioneProblema, cond.MotivazioneNonApplicabile),
                cond.Funzionalita, reqs, cond.Strumento ?? string.Join(", ", tc.StrumentiUsati),
                Wave4ReportHelpers.AltriCampiStrumento(cond, "ValidationTool", CampiVenus), cond.DurataMinuti,
                tc.Id, rev, data, esec?.Operatore ?? tc.ModificatoDa ?? ""
            });
        }
        writer.Completa();
    }

    private static void ScriviDtcInjectionBanco(XLWorkbook wb, IReadOnlyList<VocePiano> voci, CancellationToken ct)
    {
        var headers = new[]
        {
            "ID", "Componente", "Veicolo / Banco", "Operazione", "Stato chiave/nottolino", "Scenario", "Transizioni",
            "Guasto atteso", "Parametri correlati", "Esito", "Note", "Guasto", "Passo", "Requisito",
            "ID Test", "REV", "Data", "Operatore"
        };
        var writer = new ExcelExportTableWriter(wb, "Guasto Injection", headers);
        // Numerazione del template: gruppo (il test) e progressivo della prova.
        var gruppi = new Dictionary<Guid, (int Gruppo, int Prova)>();
        foreach (var voce in voci)
        {
            ct.ThrowIfCancellationRequested();
            var (tc, cond, esec) = (voce.Tc, voce.Op.Cond, voce.Op.Esec);
            var usaDtc = DtcOperazioneRegole.UsaDtcInjection(tc.StrumentiUsati);
            if (!cond.RiguardaDtc && !(usaDtc && !string.IsNullOrWhiteSpace(cond.Guasto))) continue;
            var componente = string.Join(", ", voce.Componente);
            var veicoli = string.Join(", ", voce.Veicoli);
            var data = voce.Op.DataVisibile(tc);
            var rev = esec?.Iterazione ?? 0;
            var numero = gruppi.TryGetValue(tc.Uid, out var precedente) ? (precedente.Gruppo, Prova: precedente.Prova + 1) : (Gruppo: gruppi.Count, Prova: 1);
            gruppi[tc.Uid] = numero;
            writer.AggiungiRiga($"{tc.Id}/{cond.Guasto}", new object?[]
            {
                $"{numero.Gruppo}-{numero.Prova}", componente, veicoli,
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Operazione") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Stato chiave/nottolino") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Scenario") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Transizioni") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Atteso") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, DtcOperazioneRegole.StrumentoDtcInjection, "Guasto - Parametri correlati") ?? "",
                cond.Esito.Label(),
                Wave4ReportHelpers.UnisciNote(cond.Nota, cond.DescrizioneDeviazione, cond.DescrizioneProblema, cond.MotivazioneNonApplicabile),
                cond.Guasto ?? "", (cond.DtcPasso ?? PassoDtc.Validazione).ToString(), cond.DtcRequisitoId ?? "",
                tc.Id, rev, data, esec?.Operatore ?? tc.ModificatoDa ?? ""
            });
        }
        writer.Completa();
    }

    private static void ScriviTestAVeicolo(XLWorkbook wb, IReadOnlyList<VocePiano> voci, CancellationToken ct)
    {
        var headers = new[]
        {
            "Veicolo", "Componente", "Azione", "PIN", "Segnale inviato", "Segnali letti", "Risultato atteso", "Stato veicolo", "Reazione osservata",
            "Esito", "Note", "Matricola", "Baseline SW", "Baseline HW", "Funzionalità", "Requisiti", "Strumento", "Altri campi strumento", "Durata (min)",
            "ID Test", "REV", "Data", "Operatore"
        };
        var writer = new ExcelExportTableWriter(wb, "Test a Veicolo", headers);
        foreach (var voce in voci)
        {
            ct.ThrowIfCancellationRequested();
            var (tc, cond, esec) = (voce.Tc, voce.Op.Cond, voce.Op.Esec);
            var reqs = string.Join(", ", tc.RequisitoId);
            var data = voce.Op.DataVisibile(tc);
            var rev = esec?.Iterazione ?? 0;
            var componente = string.Join(", ", voce.Componente);
            var veicoli = string.Join(", ", voce.Veicoli);
            var funz = cond.RiguardaDtc ? $"Guasto {cond.Guasto}" : cond.Funzionalita;
            writer.AggiungiRiga($"{tc.Id}/R{rev}", new object?[]
            {
                veicoli, componente,
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Azione veicolo") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "PIN") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Segnale inviato") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Segnali letti") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Risultato atteso") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Stato veicolo") ?? "",
                Wave4ReportHelpers.LeggiCampoStrumento(tc, esec, cond, "Breakout Box", "Reazione osservata") ?? "",
                cond.Esito.Label(),
                Wave4ReportHelpers.UnisciNote(cond.Nota, cond.DescrizioneDeviazione, cond.DescrizioneProblema, cond.MotivazioneNonApplicabile),
                esec?.Matricola ?? "", esec?.BaselineSw ?? "", esec?.BaselineHw ?? "", funz, reqs,
                cond.Strumento ?? string.Join(", ", tc.StrumentiUsati),
                Wave4ReportHelpers.AltriCampiStrumento(cond, "Breakout Box", CampiBreakoutBox), cond.DurataMinuti,
                tc.Id, rev, data, esec?.Operatore ?? tc.ModificatoDa ?? ""
            });
        }
        writer.Completa();
    }

    private sealed record RigaConfronto(
        string Veicolo, string Gamma, string Componente, string Elemento, string Requisito,
        string EsitoBanco, string TestBancoId, DateTime? DataBanco,
        string EsitoVeicolo, string TestVeicoloId, DateTime? DataVeicolo,
        string StatoConfronto, string NoteBanco, string NoteVeicolo, Esito? EsitoB, Esito? EsitoV);

    private static List<RigaConfronto> CostruisciConfrontoBancoVeicolo(
        IReadOnlyList<VocePiano> vociBanco, IReadOnlyList<VocePiano> vociVeicolo,
        IReadOnlyDictionary<string, string> gammaPerVeicolo, HashSet<string>? veicoliBaseFiltro, CancellationToken ct)
    {
        Dictionary<string, RigaEsitoConfronto> EstraiUltimi(IReadOnlyList<VocePiano> voci)
        {
            var dict = new Dictionary<string, RigaEsitoConfronto>(StringComparer.OrdinalIgnoreCase);
            foreach (var voce in voci)
            {
                ct.ThrowIfCancellationRequested();
                if (voce.Op.NonRichiesta) continue;
                var (tc, cond) = (voce.Tc, voce.Op.Cond);
                var data = voce.Op.DataVisibile(tc);
                var ordine = voce.Op.Ordine(tc);
                var passo = cond.DtcPasso ?? PassoDtc.Validazione;
                var elemento = cond.RiguardaDtc ? $"Guasto:{cond.Guasto!.Trim()} ({passo})" : (cond.Funzionalita?.Trim() ?? "");
                // Per le operazioni non-guasto la chiave non dipende dall'ordine di tc.RequisitoId.
                var req = cond.RiguardaDtc ? (cond.DtcRequisitoId?.Trim() ?? "") : "";
                var note = Wave4ReportHelpers.UnisciNote(cond.Nota, cond.DescrizioneDeviazione, cond.DescrizioneProblema);
                foreach (var componente in voce.Componente)
                {
                    foreach (var vei in voce.Veicoli)
                    {
                        var vBase = Wave4ReportHelpers.NormalizzaVeicoloBase(vei);
                        var gamma = gammaPerVeicolo.TryGetValue(vei, out var g) ? g : "";
                        var chiave = $"{vBase.ToUpperInvariant()}\x1f{componente.ToUpperInvariant()}\x1f{elemento.ToUpperInvariant()}\x1f{req.ToUpperInvariant()}";
                        var riga = new RigaEsitoConfronto(vei, vBase, gamma, componente, elemento, req, cond.Esito, tc.Id, data, ordine, note);
                        if (!dict.TryGetValue(chiave, out var prev) || riga.Ordine.Prevale(prev.Ordine))
                            dict[chiave] = riga;
                    }
                }
            }
            return dict;
        }

        var bancoMap = EstraiUltimi(vociBanco);
        var veicoloMap = EstraiUltimi(vociVeicolo);

        var bancoPerGamma = bancoMap
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value.Gamma))
            .GroupBy(kv => (kv.Value.Gamma.ToUpperInvariant(), kv.Value.Componente.ToUpperInvariant(), kv.Value.Elemento.ToUpperInvariant(), kv.Value.Requisito.ToUpperInvariant()))
            .ToDictionary(
                g => g.Key,
                g => g.Aggregate((a, b) => b.Value.Ordine.Prevale(a.Value.Ordine) ? b : a));

        var bancoConsumati = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var risultato = new List<RigaConfronto>();

        // Primo passaggio: tutte le righe Veicolo (match diretto per nome base oppure fallback su stessa Gamma).
        foreach (var (chiave, v) in veicoloMap)
        {
            ct.ThrowIfCancellationRequested();
            RigaEsitoConfronto? b = null;
            if (bancoMap.TryGetValue(chiave, out var diretto))
            {
                b = diretto;
                bancoConsumati.Add(chiave);
            }
            else if (!string.IsNullOrWhiteSpace(v.Gamma)
                && bancoPerGamma.TryGetValue((v.Gamma.ToUpperInvariant(), v.Componente.ToUpperInvariant(), v.Elemento.ToUpperInvariant(), v.Requisito.ToUpperInvariant()), out var perGamma))
            {
                b = perGamma.Value;
                bancoConsumati.Add(perGamma.Key);
            }

            var stato = b == null ? "Solo Veicolo" : CalcolaStatoConfronto(b.Esito, v.Esito);
            risultato.Add(new RigaConfronto(v.Veicolo, v.Gamma, v.Componente, v.Elemento, v.Requisito,
                b?.Esito.Label() ?? "", b?.TestId ?? "", b?.Data,
                v.Esito.Label(), v.TestId, v.Data, stato, b?.Note ?? "", v.Note, b?.Esito, v.Esito));
        }

        // Secondo passaggio: sole righe Banco non abbinate ad alcun Veicolo (nessun duplicato "Solo Banco" dopo fallback gamma,
        // e se è attivo un filtro veicolo, solo i banchi del veicolo base selezionato).
        foreach (var (chiave, b) in bancoMap)
        {
            ct.ThrowIfCancellationRequested();
            if (bancoConsumati.Contains(chiave)) continue;
            if (veicoliBaseFiltro != null && !veicoliBaseFiltro.Contains(b.VeicoloBase)) continue;
            risultato.Add(new RigaConfronto(b.Veicolo, b.Gamma, b.Componente, b.Elemento, b.Requisito,
                b.Esito.Label(), b.TestId, b.Data, "", "", null, "Solo Banco", b.Note, "", b.Esito, null));
        }

        return risultato
            .OrderBy(r => r.StatoConfronto.StartsWith("Discrepanza", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Veicolo, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Componente, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Elemento, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string CalcolaStatoConfronto(Esito banco, Esito veicolo)
    {
        // Un lato non ancora eseguito non e' ne' allineato ne' discrepante.
        if (banco == Esito.DaEseguire || veicolo == Esito.DaEseguire) return "Da completare";
        if (banco == Esito.Conforme && veicolo == Esito.Conforme) return "Allineato OK";
        if (banco == Esito.ConformeConDeviazioni && veicolo == Esito.ConformeConDeviazioni) return "Allineato DEV";
        if (banco == Esito.NonConforme && veicolo == Esito.NonConforme) return "Allineato NOK";
        if (banco == Esito.Conforme && veicolo == Esito.NonConforme) return "Discrepanza (OK Banco / NOK Veicolo)";
        if (banco == Esito.NonConforme && veicolo == Esito.Conforme) return "Discrepanza (NOK Banco / OK Veicolo)";
        if (banco == veicolo) return $"Allineato ({banco.Label()})";
        return "Discrepanza (Altro)";
    }

    private static void ScriviFoglioConfronto(XLWorkbook wb, IReadOnlyList<RigaConfronto> righe, CancellationToken ct)
    {
        var headers = new[]
        {
            "Veicolo", "Gamma", "Componente", "Elemento", "Requisito",
            "Esito Banco", "Test Banco ID", "Data Banco",
            "Esito Veicolo", "Test Veicolo ID", "Data Veicolo",
            "Stato Confronto", "Note Banco", "Note Veicolo"
        };
        var writer = new ExcelExportTableWriter(wb, "Confronto con Banco", headers);
        foreach (var r in righe)
        {
            ct.ThrowIfCancellationRequested();
            writer.AggiungiRiga($"{r.Veicolo}/{r.Componente}/{r.Elemento}", new object?[]
            {
                r.Veicolo, r.Gamma, r.Componente, r.Elemento, r.Requisito,
                r.EsitoBanco, r.TestBancoId, r.DataBanco,
                r.EsitoVeicolo, r.TestVeicoloId, r.DataVeicolo,
                r.StatoConfronto, r.NoteBanco, r.NoteVeicolo
            });
        }
        writer.Completa();
    }
}
