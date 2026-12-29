using ClosedXML.Excel;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Filtri aggiuntivi provenienti dalla matrice della pagina Report (mantenuti su tutti i report dedicati
/// così da non perdere alcun filtro manuale già disponibile nella pagina Report).</summary>
public sealed class FiltroReportDedicato
{
    public IReadOnlyCollection<string>? Veicoli { get; init; }
    public IReadOnlyCollection<string>? Gamme { get; init; }
    public IReadOnlyCollection<string>? AmbientiUdt { get; init; }
    public IReadOnlyCollection<string>? Categorie { get; init; }
    public IReadOnlyCollection<string>? Funzionalita { get; init; }
    public IReadOnlyCollection<string>? Assegnatari { get; init; }
    public IReadOnlyCollection<string>? Requisiti { get; init; }
    public IReadOnlyCollection<string>? Esiti { get; init; }
    public IReadOnlyCollection<string>? WorkingUnit { get; init; }
    public IReadOnlyCollection<string>? RevisioniWu { get; init; }
    /// <summary>Filtri attivi nella pagina che esistono solo nella matrice (es. filtro stati): nessun report li applica, li dichiara.</summary>
    public IReadOnlyCollection<string>? SoloMatrice { get; init; }

    public bool HaFiltri =>
        NonVuoto(Veicoli) || NonVuoto(Gamme) || NonVuoto(AmbientiUdt) || NonVuoto(Categorie)
        || NonVuoto(Funzionalita) || NonVuoto(Assegnatari) || NonVuoto(Requisiti)
        || NonVuoto(Esiti) || NonVuoto(WorkingUnit) || NonVuoto(RevisioniWu) || NonVuoto(SoloMatrice);

    private static bool NonVuoto(IReadOnlyCollection<string>? c) => c is { Count: > 0 };

    public string Descrizione()
    {
        var parti = new List<string>();
        void Add(string label, IReadOnlyCollection<string>? vals)
        {
            if (vals is { Count: > 0 })
                parti.Add($"{label}: {string.Join(", ", vals.Where(v => !string.IsNullOrWhiteSpace(v)))}");
        }
        Add("Veicoli", Veicoli);
        Add("Gamma", Gamme);
        Add("Ambiente UnitLogger", AmbientiUdt);
        Add("Categoria", Categorie);
        Add("Funzionalità", Funzionalita);
        Add("Assegnatario", Assegnatari);
        Add("Requisito", Requisiti);
        Add("Esito", Esiti);
        Add("WU", WorkingUnit);
        Add("Rev. WU", RevisioniWu);
        return string.Join(" · ", parti);
    }

    /// <summary>Filtri attivi che il report non puo' applicare. Ambiente UnitLogger e Pacchetto esistono solo per lo strumento UnitLogger.</summary>
    public IReadOnlyList<string> NonApplicabili(bool reportUdt)
    {
        var esclusi = new List<string>();
        if (!reportUdt)
        {
            if (NonVuoto(AmbientiUdt)) esclusi.Add("Ambiente UnitLogger");
            if (NonVuoto(WorkingUnit)) esclusi.Add("WU");
            if (NonVuoto(RevisioniWu)) esclusi.Add("Rev. WU");
        }
        if (SoloMatrice != null) esclusi.AddRange(SoloMatrice);
        return esclusi;
    }

    /// <summary>Parte di sottotitolo comune ai report: filtri applicati e, a parte, quelli non applicati.</summary>
    internal string Sottotitolo(bool reportUdt)
    {
        var applicati = new FiltroReportDedicato
        {
            Veicoli = Veicoli, Gamme = Gamme, Categorie = Categorie, Funzionalita = Funzionalita,
            Assegnatari = Assegnatari, Requisiti = Requisiti, Esiti = Esiti,
            AmbientiUdt = reportUdt ? AmbientiUdt : null,
            WorkingUnit = reportUdt ? WorkingUnit : null,
            RevisioniWu = reportUdt ? RevisioniWu : null,
        }.Descrizione();
        var esclusi = NonApplicabili(reportUdt);
        return (applicati.Length > 0 ? $" · {applicati}" : "")
            + (esclusi.Count > 0 ? $" · ATTENZIONE, filtri NON applicati a questo report: {string.Join(", ", esclusi)}" : "");
    }
}

/// <summary>Ordine di prevalenza fra due esiti sulla stessa chiave, identico a quello della matrice della pagina Report
/// (<see cref="ReportMatriceService.CombinazioneAccumulatore"/>): l'eseguito vince sempre sul non eseguito, poi Data, Id del
/// Test (ordinale), indice di revisione e di tentativo.</summary>
internal readonly record struct OrdineEsito(bool Eseguito, DateTime Data, string TestId, int Revisione, int Tentativo)
{
    public bool Prevale(in OrdineEsito attuale) => Eseguito != attuale.Eseguito
        ? Eseguito
        : ReportMatriceService.CombinazioneAccumulatore.Successivo(Data, TestId, Revisione, Tentativo,
            attuale.Data, attuale.TestId, attuale.Revisione, attuale.Tentativo);
}

/// <summary>Operazione dell'ultima revisione di un Test, oppure operazione "prevista" costruita dai dati dichiarati.</summary>
internal sealed record OpReport(Esecuzione? Esec, int Revisione, Condizione Cond, int Tentativo, bool Prevista, bool NonRichiesta)
{
    public DateTime DataVisibile(TestCase tc) => Esec == null || Esec.Data == default ? tc.UltimaModifica : Esec.Data;
    public OrdineEsito Ordine(TestCase tc) => new(Cond.Esito.EEseguito(), Esec?.Data ?? DateTime.MinValue, tc.Id, Revisione, Tentativo);
}

/// <summary>Filtri di riga: ogni veicolo/componente/funzionalita' espanso deve soddisfare sia il filtro di pagina sia quello della
/// matrice (la selezione dei Test da sola farebbe entrare le righe degli altri veicoli/componente di un Test multiplo).</summary>
internal sealed class FiltroRighe
{
    private readonly HashSet<string>? _veicoliPagina, _veicoliMatrice, _gamme, _ecu, _categorie, _funzionalita;
    private readonly IReadOnlyDictionary<string, string> _gammaDi;
    private readonly Dictionary<string, Funzionalita> _funzioneDi = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _categorieDi = new(StringComparer.OrdinalIgnoreCase);

    public FiltroRighe(AppState state, ReportFilter filtro, FiltroReportDedicato? extra, HashSet<string>? gamme,
        IReadOnlyDictionary<string, string> gammaDi)
    {
        _veicoliPagina = Wave4ReportHelpers.CreaFiltroSet(filtro.Veicoli);
        _veicoliMatrice = Wave4ReportHelpers.CreaFiltroSet(extra?.Veicoli);
        _ecu = Wave4ReportHelpers.CreaFiltroSet(filtro.Componente);
        _categorie = Wave4ReportHelpers.CreaFiltroSet(extra?.Categorie);
        _funzionalita = Wave4ReportHelpers.CreaFiltroSet(extra?.Funzionalita);
        _gamme = gamme;
        _gammaDi = gammaDi;
        foreach (var f in state.Master.Funzionalita.LoadSnapshot())
        {
            if (string.IsNullOrWhiteSpace(f.Nome)) continue;
            _funzioneDi[f.Nome] = f;
            var cat = f.Categorie.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).ToList();
            if (cat.Count > 0) _categorieDi[f.Nome.Trim()] = cat;
        }
    }

    /// <summary>Solo Diagnosi DFC: un veicolo banco passa il filtro veicolo anche con il nome del veicolo base.</summary>
    public bool BancoComeBase { get; init; }

    public bool Veicolo(string veicolo, bool diBanco = false)
    {
        var nomeBase = diBanco ? Wave4ReportHelpers.NormalizzaVeicoloBase(veicolo) : veicolo;
        return (_veicoliPagina == null || _veicoliPagina.Contains(veicolo) || _veicoliPagina.Contains(nomeBase))
            && (_veicoliMatrice == null || _veicoliMatrice.Contains(veicolo) || _veicoliMatrice.Contains(nomeBase))
            && (_gamme == null || (_gammaDi.TryGetValue(veicolo, out var g) && _gamme.Contains(g)));
    }

    public bool Componente(string componente) => _ecu == null || _ecu.Contains(componente);

    /// <summary>Stessa regola della matrice sulle coppie componente x funzionalita' del catalogo, per le righe previste. La matrice non
    /// restringe per veicolo le righe dichiarate da un Test (VeicoliPerEcu vale solo per le combinazioni di catalogo).</summary>
    public bool Coppia(TestCase tc, string funzionalita, string componente) =>
        tc.Id.StartsWith(ReportMatriceService.ManualePrefisso, StringComparison.Ordinal)
        || ReportMatriceService.CoppiaEcuFunzionalitaAmmessa(funzionalita, componente, _funzioneDi);

    public bool HaFiltroFunzione => _categorie != null || _funzionalita != null;

    /// <summary>La categoria filtrata puo' essere una qualunque di quelle della funzionalita'.</summary>
    public bool Funzione(string funzionalita)
    {
        if (_funzionalita != null && !_funzionalita.Contains(funzionalita)) return false;
        if (_categorie == null) return true;
        return _categorieDi.TryGetValue(funzionalita, out var cat) ? cat.Any(_categorie.Contains) : _categorie.Contains("Altro");
    }

    /// <summary>Categoria mostrata: quella che soddisfa il filtro, altrimenti la prima.</summary>
    public string Categoria(string funzionalita) =>
        !_categorieDi.TryGetValue(funzionalita, out var cat) ? "Altro"
        : _categorie == null ? cat[0] : cat.FirstOrDefault(_categorie.Contains) ?? cat[0];

    /// <summary>Una NC segnalata solo su componente/veicoli/funzionalita' esclusi non appartiene al report filtrato.</summary>
    public bool Nc(NonConformita nc) =>
        (nc.EcuSegnalate.Count == 0 || nc.EcuSegnalate.Any(e => Componente(e?.Trim() ?? "")))
        && (nc.VeicoliSegnalati.Count == 0 || nc.VeicoliSegnalati.Any(v => Veicolo(v?.Trim() ?? "", BancoComeBase)))
        && (!HaFiltroFunzione || nc.FunzionalitaSegnalate.Count == 0 || nc.FunzionalitaSegnalate.Any(f => Funzione(f?.Trim() ?? "")));
}

/// <summary>Piccole utility condivise dai report dedicati Wave 4/5 (Status UnitLogger, Diagnosi DFC, Piano Banco/Veicolo).</summary>
internal static class Wave4ReportHelpers
{
    internal static readonly XLColor ColIntestazione = XLColor.FromHtml("#1F3A5F");
    internal static readonly XLColor ColSottoIntestazione = XLColor.FromHtml("#E8EEF5");
    // Colori degli stati: OK verde, da provare giallo, non OK rosso, parziale arancio.
    internal static readonly XLColor ColOk = XLColor.FromHtml("#92D050");
    internal static readonly XLColor ColDev = XLColor.FromHtml("#FFC000");
    internal static readonly XLColor ColNok = XLColor.FromHtml("#FF5050");
    internal static readonly XLColor ColNa = XLColor.FromHtml("#E9ECEF");
    internal static readonly XLColor ColNt = XLColor.FromHtml("#FFFF66");
    internal static readonly XLColor ColNonRilasciato = XLColor.FromHtml("#FED7AA");

    internal static Dictionary<string, string> MappaGammaPerVeicolo(AppState state)
    {
        var mappa = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in state.Master.Veicoli.LoadSnapshot())
            if (!string.IsNullOrWhiteSpace(v.Nome) && !string.IsNullOrWhiteSpace(v.GammaNome))
                mappa[v.Nome.Trim()] = v.GammaNome.Trim();
        return mappa;
    }

    internal static Dictionary<Guid, TestTemplate> MappaTemplatePerUid(AppState state) =>
        state.Master.TestTemplate.LoadSnapshot().ToDictionary(t => t.Uid);

    /// <summary>Operazioni effettive dell'ultima revisione (indice di tentativo come nella matrice della pagina).</summary>
    internal static List<OpReport> Operazioni(TestCase tc)
    {
        var esec = tc.RevisioniNeiReport().LastOrDefault();
        if (esec == null) return new List<OpReport>();
        var effettive = esec.CondizioniEffettive;
        var nonRichieste = DevalidazioniNonRichieste(effettive);
        return effettive.Select((c, i) => new OpReport(esec, tc.Esecuzioni.Count - 1, c, i, false, nonRichieste.Contains(c.Uid))).ToList();
    }

    /// <summary>Operazioni previste per le funzionalita' dichiarate da un Test senza operazioni. Come la matrice della pagina
    /// (CandidatiDichiarati), una revisione senza operazioni effettive vale con il proprio Esito (dati storici/importati).</summary>
    internal static List<OpReport> OperazioniDichiarate(TestCase tc)
    {
        var esec = tc.RevisioniNeiReport().LastOrDefault();
        var esito = esec is { CondizioniEffettive.Count: 0 } ? esec.Esito : Esito.DaEseguire;
        return tc.Funzionalita.DefaultIfEmpty("")
            .Select((f, i) => new OpReport(esec, tc.Esecuzioni.Count - 1,
                new Condizione { Funzionalita = f, Esito = esito }, i, true, false))
            .ToList();
    }

    /// <summary>Stessa regola di Esecuzione.AggiornaDevalidazioniNascoste (flag solo runtime, non valorizzati in lettura):
    /// la devalidazione "Da eseguire" non e' richiesta se la validazione dello stesso guasto non e' conforme.</summary>
    internal static HashSet<Guid> DevalidazioniNonRichieste(IReadOnlyList<Condizione> effettive)
    {
        var risultato = new HashSet<Guid>();
        if (!effettive.Any(c => c.RiguardaDtc && c.DtcPasso == PassoDtc.Devalidazione)) return risultato;
        static string Chiave(Condizione c) => string.Join('#', (c.DtcRequisitoId ?? "").Trim(), (c.DtcVeicolo ?? "").Trim(),
            string.Join(",", c.Componente.Select(e => (e ?? "").Trim()).Where(e => e.Length > 0).OrderBy(e => e, StringComparer.OrdinalIgnoreCase)),
            (c.Guasto ?? "").Trim()).ToUpperInvariant();
        var validazioni = new Dictionary<string, Esito>();
        foreach (var c in effettive)
            if (c.RiguardaDtc && (c.DtcPasso ?? PassoDtc.Validazione) == PassoDtc.Validazione)
                validazioni[Chiave(c)] = c.Esito;
        foreach (var c in effettive)
            if (c.RiguardaDtc && c.DtcPasso == PassoDtc.Devalidazione && c.Esito == Esito.DaEseguire
                && validazioni.TryGetValue(Chiave(c), out var v) && v is not (Esito.Conforme or Esito.ConformeConDeviazioni))
                risultato.Add(c.Uid);
        return risultato;
    }

    /// <summary>NC dei Test indicati pertinenti alla riga: le segnalazioni su componente/veicolo/funzionalita' devono coincidere.</summary>
    internal static List<NonConformita> FiltraNcPerRiga(IReadOnlyDictionary<Guid, List<NonConformita>> ncPerTestUid,
        IEnumerable<Guid> testUids, string componente, string veicolo, string funzionalita)
    {
        static bool Coincide(IEnumerable<string> segnalati, string valore) =>
            !segnalati.Any() || string.IsNullOrWhiteSpace(valore)
            || segnalati.Any(s => string.Equals(s?.Trim(), valore.Trim(), StringComparison.OrdinalIgnoreCase));
        var risultato = new List<NonConformita>();
        var viste = new HashSet<Guid>();
        foreach (var uid in testUids)
        {
            if (uid == Guid.Empty || !ncPerTestUid.TryGetValue(uid, out var candidate)) continue;
            foreach (var nc in candidate)
                if (Coincide(nc.EcuSegnalate.AsEnumerable(), componente) && Coincide(nc.VeicoliSegnalati, veicolo)
                    && Coincide(nc.FunzionalitaSegnalate, funzionalita) && viste.Add(nc.Uid))
                    risultato.Add(nc);
        }
        return risultato;
    }

    /// <summary>Operazioni del Test a cui la NC e' collegata in modo preciso. Null = nessun collegamento preciso: la NC vale per
    /// tutto il Test, come prima. Le sole evidenze di confronto non contano se esiste una prova vera.</summary>
    internal static List<Condizione>? OperazioniDellaNc(NonConformita nc, TestCase tc)
    {
        var prove = nc.ProveCollegate.Select(p => (Prova: p, Op: AnomaliaWorkflowService.RisolviProva(tc, AnomaliaWorkflowService.ProvaConIdentita(nc, p))))
            .Where(x => x.Op != null).ToList();
        if (prove.Any(x => !x.Prova.EvidenzaComparativa)) prove.RemoveAll(x => x.Prova.EvidenzaComparativa);
        return prove.Count == 0 ? null : prove.Select(x => x.Op!.Value.Condizione).ToList();
    }

    internal static bool PassaGamma(TestCase tc, IReadOnlyDictionary<string, string> gammaPerVeicolo, HashSet<string>? gammeFiltro)
    {
        if (gammeFiltro == null || gammeFiltro.Count == 0) return true;
        foreach (var v in tc.VeicoliEffettivi)
            if (gammaPerVeicolo.TryGetValue(v.Trim(), out var g) && gammeFiltro.Contains(g))
                return true;
        return false;
    }

    internal static HashSet<string>? CreaFiltroSet(IReadOnlyCollection<string>? valori) =>
        valori == null || valori.Count == 0
            ? null
            : new HashSet<string>(valori.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()), StringComparer.OrdinalIgnoreCase);

    internal static HashSet<string>? UnisciFiltri(IReadOnlyCollection<string>? a, IReadOnlyCollection<string>? b)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (a != null) foreach (var v in a) if (!string.IsNullOrWhiteSpace(v)) set.Add(v.Trim());
        if (b != null) foreach (var v in b) if (!string.IsNullOrWhiteSpace(v)) set.Add(v.Trim());
        return set.Count == 0 ? null : set;
    }

    internal static bool PassaTestVeicoli(TestCase tc, HashSet<string>? veicoliFiltro)
    {
        if (veicoliFiltro == null || veicoliFiltro.Count == 0) return true;
        foreach (var v in tc.VeicoliEffettivi)
            if (veicoliFiltro.Contains(v.Trim())) return true;
        return false;
    }

    internal static bool PassaAssegnatario(TestCase tc, HashSet<string>? assegnatari) =>
        assegnatari == null || assegnatari.Count == 0
        || (!string.IsNullOrWhiteSpace(tc.Assegnatario) && assegnatari.Contains(tc.Assegnatario.Trim()));

    internal static bool PassaRequisitiTest(TestCase tc, HashSet<string>? requisiti)
    {
        if (requisiti == null || requisiti.Count == 0) return true;
        foreach (var r in tc.RequisitoId)
            if (!string.IsNullOrWhiteSpace(r) && requisiti.Contains(r.Trim())) return true;
        return false;
    }

    internal static bool PassaEsito(Esito esito, HashSet<string>? esitiFiltro)
    {
        if (esitiFiltro == null || esitiFiltro.Count == 0) return true;
        var etichetta = esito.EEseguito() ? esito.Label() : "Non testato";
        return esitiFiltro.Contains(etichetta) || esitiFiltro.Contains(esito.Label()) || esitiFiltro.Contains(CodiceStatusUdt(esito));
    }

    internal static List<NonConformita> FiltraNcPerTest(IReadOnlyList<NonConformita> tutteNc, IReadOnlyList<TestCase> tests)
    {
        if (tests.Count == 0 || tutteNc.Count == 0) return new List<NonConformita>();
        var testUids = new HashSet<Guid>(tests.Where(tc => tc.Uid != Guid.Empty).Select(tc => tc.Uid));
        var testIds = new HashSet<string>(tests.Where(tc => !string.IsNullOrWhiteSpace(tc.Id)).Select(tc => tc.Id), StringComparer.OrdinalIgnoreCase);
        return tutteNc.Where(nc =>
            (nc.TestUid is { } u && u != Guid.Empty
                ? testUids.Contains(u)
                : !string.IsNullOrWhiteSpace(nc.TestCaseId) && testIds.Contains(nc.TestCaseId)) ||
            nc.ProveCollegate.Any(p =>
                p.TestUid is { } pu && pu != Guid.Empty
                    ? testUids.Contains(pu)
                    : !string.IsNullOrWhiteSpace(p.TestId) && testIds.Contains(p.TestId)))
            .ToList();
    }

    internal static Dictionary<Guid, List<NonConformita>> IndiceNcPerTestUid(IEnumerable<NonConformita> ncs, IReadOnlyList<TestCase> tests)
    {
        var mappa = new Dictionary<Guid, List<NonConformita>>();
        var vistiPerTest = new Dictionary<Guid, HashSet<Guid>>();
        var idToUid = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tests)
            if (t.Uid != Guid.Empty && !string.IsNullOrWhiteSpace(t.Id))
                idToUid.TryAdd(t.Id, t.Uid);

        void Aggiungi(Guid uid, NonConformita nc)
        {
            if (!mappa.TryGetValue(uid, out var lista))
            {
                mappa[uid] = lista = new List<NonConformita>();
                vistiPerTest[uid] = new HashSet<Guid>();
            }
            if (vistiPerTest[uid].Add(nc.Uid)) lista.Add(nc);
        }

        foreach (var nc in ncs)
        {
            if (nc.TestUid is { } u && u != Guid.Empty) Aggiungi(u, nc);
            else if (!string.IsNullOrWhiteSpace(nc.TestCaseId) && idToUid.TryGetValue(nc.TestCaseId, out var resolved))
                Aggiungi(resolved, nc);
            foreach (var p in nc.ProveCollegate)
            {
                if (p.TestUid is { } pu && pu != Guid.Empty) Aggiungi(pu, nc);
                else if (!string.IsNullOrWhiteSpace(p.TestId) && idToUid.TryGetValue(p.TestId, out var pResolved))
                    Aggiungi(pResolved, nc);
            }
        }
        return mappa;
    }

    /// <summary>Colora i valori di stato di una colonna di un foglio tabellare. Usa la formattazione condizionale: un solo stile per colonna
    /// anche con centinaia di migliaia di righe, e resta corretta se l'utente ordina o filtra.</summary>
    internal static void ColoraStati(XLWorkbook wb, string foglio, params string[] colonne)
    {
        var ws = wb.Worksheet(foglio);
        var ultima = ws.LastRowUsed()?.RowNumber() ?? 1;
        if (ultima < 2) return;
        foreach (var cella in ws.Row(1).CellsUsed().Where(c => colonne.Contains(c.GetString())).ToList())
        {
            var colonna = cella.Address.ColumnNumber;
            var range = ws.Range(2, colonna, ultima, colonna);
            foreach (var (valori, colore) in new[]
            {
                (new[] { "OK", "Conforme", "Soddisfatto" }, ColOk), (new[] { "DEV", "Accettato con Deviazione", Esito.ConformeConDeviazioni.Label() }, ColDev),
                (new[] { "NOK", "Non Conforme", Esito.NonConforme.Label() }, ColNok), (new[] { "NT", "Non Testato", Esito.DaEseguire.Label() }, ColNt),
                (new[] { "N/A", "Non applicabile" }, ColNa), (new[] { "NR" }, ColNonRilasciato)
            })
                foreach (var valore in valori.Distinct(StringComparer.OrdinalIgnoreCase))
                    range.AddConditionalFormat().WhenEquals(valore).Fill.SetBackgroundColor(colore);
        }
    }

    internal static string TicketDiTest(TestCase tc) =>
        string.Join(", ", tc.TicketCollegati.Select(t => t.Riferimento).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase));

    internal static string TicketDiNc(NonConformita nc) =>
        string.Join(", ", nc.CollegamentiPolarion.Select(c => c.Codice).Where(r => !string.IsNullOrWhiteSpace(r)).Distinct(StringComparer.OrdinalIgnoreCase));

    internal static string? LeggiCampoStrumento(TestCase tc, Esecuzione? esec, Condizione? cond, string strumento, string campo)
    {
        var chiave = $"{strumento}::{campo}";
        if (cond != null && TryGetCi(cond.ValoriStrumenti, chiave, out var vCond)) return vCond;
        if (esec != null && TryGetCi(esec.ValoriStrumenti, chiave, out var vRev)) return vRev;
        if (TryGetCi(tc.ValoriStrumentiTest, chiave, out var vTest)) return vTest;
        return null;
    }

    internal static string UnisciNote(params string?[] parti) =>
        string.Join(" | ", parti.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));

    internal static string AltriCampiStrumento(Condizione cond, string strumentoEscluso, IReadOnlyCollection<string> campiEsclusi)
    {
        var prefisso = strumentoEscluso + "::";
        var escl = new HashSet<string>(campiEsclusi, StringComparer.OrdinalIgnoreCase);
        var parti = new List<string>();
        foreach (var kv in cond.ValoriStrumenti)
        {
            if (string.IsNullOrWhiteSpace(kv.Value)) continue;
            if (kv.Key.StartsWith(prefisso, StringComparison.OrdinalIgnoreCase))
            {
                var nomeCampo = kv.Key[prefisso.Length..];
                if (escl.Contains(nomeCampo)) continue;
            }
            if (kv.Key.Equals(DurataOperazione.ChiaveValoriStrumenti, StringComparison.OrdinalIgnoreCase)) continue;
            parti.Add($"{kv.Key}={kv.Value.Trim()}");
        }
        return string.Join("; ", parti);
    }

    internal static string TestoSicuro(string? testo) => ExcelExportTableWriter.SanitizeExcelText(testo ?? "");

    internal static void StileTitolo(IXLWorksheet ws, string titolo, string sottotitolo, int colonne = 8)
    {
        ws.Cell(1, 1).Value = TestoSicuro(titolo);
        ws.Cell(1, 1).Style.Font.SetBold().Font.SetFontSize(14).Font.FontColor = ColIntestazione;
        ws.Range(1, 1, 1, Math.Max(1, colonne)).Merge();
        ws.Cell(2, 1).Value = TestoSicuro(sottotitolo);
        ws.Cell(2, 1).Style.Font.SetItalic().Font.SetFontSize(9).Font.FontColor = XLColor.Gray;
        ws.Range(2, 1, 2, Math.Max(1, colonne)).Merge();
    }

    internal static void StileIntestazioneRiga(IXLWorksheet ws, int riga, IReadOnlyList<string> intestazioni)
    {
        for (var i = 0; i < intestazioni.Count; i++)
        {
            var c = ws.Cell(riga, i + 1);
            c.Value = TestoSicuro(intestazioni[i]);
            c.Style.Font.SetBold().Font.FontColor = XLColor.White;
            c.Style.Fill.BackgroundColor = ColIntestazione;
            c.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            c.Style.Alignment.WrapText = true;
            c.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }
    }

    internal static void ColoraEsito(IXLCell cella, string codice)
    {
        var upper = (codice ?? "").Trim().ToUpperInvariant();
        if (upper is "OK" or "PASSED" or "CONFORME" || upper.StartsWith("ALLINEATO OK"))
            cella.Style.Fill.BackgroundColor = ColOk;
        else if (upper is "DEV" or "DEVIATION" or "CONFORME CON DEVIAZIONI" or "RETEST REQUIRED" || upper.StartsWith("ALLINEATO DEV"))
            cella.Style.Fill.BackgroundColor = ColDev;
        else if (upper is "NOK" or "FAILED" or "NON CONFORME" || upper.StartsWith("DISCREPANZA"))
            cella.Style.Fill.BackgroundColor = ColNok;
        else if (upper is "N/A" or "NON APPLICABILE")
            cella.Style.Fill.BackgroundColor = ColNa;
        else
            cella.Style.Fill.BackgroundColor = ColNt;
    }

    internal static string NormalizzaVeicoloBase(string? veicolo)
    {
        if (string.IsNullOrWhiteSpace(veicolo)) return "";
        var v = veicolo.Trim();
        foreach (var pref in new[] { "Banco-Test-", "Banco Test ", "Banco-", "Bench-Test-", "Bench-" })
            if (v.StartsWith(pref, StringComparison.OrdinalIgnoreCase))
                return v[pref.Length..].Trim();
        return v;
    }

    internal static bool TryGetCi(Dictionary<string, string>? dict, string chiave, out string valore)
    {
        valore = "";
        if (dict == null || dict.Count == 0) return false;
        if (dict.TryGetValue(chiave, out var diretto) && !string.IsNullOrWhiteSpace(diretto))
        {
            valore = diretto.Trim();
            return true;
        }
        if (dict.Comparer == StringComparer.OrdinalIgnoreCase)
            return false;
        foreach (var pair in dict)
            if (string.Equals(pair.Key, chiave, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                valore = pair.Value.Trim();
                return true;
            }
        return false;
    }

    internal static string CodiceStatusUdt(Esito esito) => esito switch
    {
        Esito.Conforme => "OK",
        Esito.ConformeConDeviazioni => "DEV",
        Esito.NonConforme => "NOK",
        Esito.NonApplicabile or Esito.NonEseguitoNA => "N/A",
        _ => "NT",
    };

    internal static double Percentuale(int num, int den) => den <= 0 ? 0d : Math.Round(100d * num / den, 1);

    internal static void ScriviPercentuale(IXLCell cella, int num, int den, string formato = "0.0%", string testoVuoto = "—")
    {
        if (den <= 0)
        {
            cella.Value = testoVuoto;
            return;
        }
        cella.Value = (double)num / den;
        cella.Style.NumberFormat.Format = formato;
    }

    internal static void ScriviTabellaNc(XLWorkbook wb, string nomeFoglio, IReadOnlyList<NonConformita> ncs,
        IReadOnlyDictionary<Guid, TestCase> testPerUid, IReadOnlyDictionary<string, TestCase> testPerId, FiltroRighe righe, CancellationToken ct)
    {
        var headers = new[]
        {
            "ID NC", "Stato", "Stato Workflow", "Priorità", "Severità", "Componente", "Veicolo",
            "Descrizione", "Azione", "Owner", "Destinatario", "Ticket TICKET/Ticketing", "Data apertura", "ID Test"
        };
        var writer = new ExcelExportTableWriter(wb, nomeFoglio, headers);
        foreach (var nc in ncs
            .OrderBy(n => n.Stato == StatoNonConformita.Aperta ? 0 : 1)
            .ThenByDescending(n => (int)n.Priorita)
            .ThenByDescending(n => (int)(n.Severita ?? SeveritaAnomalia.NA))
            .ThenByDescending(n => n.DataApertura))
        {
            ct.ThrowIfCancellationRequested();
            TestCase? tc = null;
            if (nc.TestUid is { } u && u != Guid.Empty) testPerUid.TryGetValue(u, out tc);
            if (tc == null && !string.IsNullOrWhiteSpace(nc.TestCaseId)) testPerId.TryGetValue(nc.TestCaseId, out tc);
            var componente = nc.EcuSegnalate.Count > 0 ? string.Join(", ", nc.EcuSegnalate.AsEnumerable()) : tc != null ? string.Join(", ", tc.Componente.Where(righe.Componente)) : "";
            var veicolo = nc.VeicoliSegnalati.Count > 0 ? string.Join(", ", nc.VeicoliSegnalati) : tc != null ? string.Join(", ", tc.VeicoliEffettivi.Where(v => righe.Veicolo(v, righe.BancoComeBase))) : "";
            writer.AggiungiRiga(nc.Id, new object?[]
            {
                nc.Id, nc.Stato.ToString(), nc.StatoWorkflow.Label(), nc.Priorita.Label(),
                nc.Severita?.Label() ?? "", componente, veicolo, nc.Descrizione, nc.Azione,
                nc.Owner, nc.Destinatario?.Label() ?? "", TicketDiNc(nc), nc.DataApertura, nc.TestCaseId
            });
        }
        writer.Completa();
    }
}

