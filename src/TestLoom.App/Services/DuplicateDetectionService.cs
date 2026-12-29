using TestLoom.App.Models;

namespace TestLoom.App.Services;

public class TestCaseCandidato
{
    public TestCase TestCase { get; set; } = null!;
    public bool BaselineDiversa { get; set; }

    /// <summary>Stesso tipo, stesse componente, veicoli, funzionalità e requisiti del Test che si sta creando.</summary>
    public bool Identico { get; init; }
    /// <summary>Operazioni dell'ultima revisione non ancora eseguite / N/A sulle voci in comune col nuovo Test.</summary>
    public int DaEseguire { get; init; }
    public int NonApplicabili { get; init; }
    /// <summary>Funzionalità in comune ancora aperte (con operazioni da eseguire o N/A, oppure mai provate).</summary>
    public IReadOnlyList<string> FunzionalitaAperte { get; init; } = Array.Empty<string>();
    /// <summary>Funzionalità del nuovo Test che questo non contiene: si possono aggiungere lì.</summary>
    public IReadOnlyList<string> FunzionalitaMancanti { get; init; } = Array.Empty<string>();

    /// <summary>Perché conviene riusarlo, in parole semplici.</summary>
    public string Motivo
    {
        get
        {
            var loc = LocalizationService.Instance;
            var parti = new List<string>();
            if (Identico) parti.Add(loc.Traduci("SuggTestIdentico"));
            if (DaEseguire > 0) parti.Add(string.Format(loc.Traduci("SuggTestDaEseguireFmt"), DaEseguire));
            if (NonApplicabili > 0) parti.Add(string.Format(loc.Traduci("SuggTestNaFmt"), NonApplicabili));
            if (FunzionalitaAperte.Count > 0) parti.Add(string.Format(loc.Traduci("SuggTestAperteFmt"), Elenco(FunzionalitaAperte)));
            if (FunzionalitaMancanti.Count > 0) parti.Add(string.Format(loc.Traduci("SuggTestMancantiFmt"), Elenco(FunzionalitaMancanti)));
            return string.Join(" ", parti);
        }
    }

    private static string Elenco(IReadOnlyList<string> voci) =>
        string.Join(", ", voci.Take(4)) + (voci.Count > 4 ? $" (+{voci.Count - 4})" : "");

    /// <summary>Include componente e Descrizione breve (feedback utente 2026-08-20), non solo l'Id: senza contesto
    /// l'operatore doveva aprire ogni candidato al buio per capire se è davvero lo stesso test.</summary>
    public string Etichetta
    {
        get
        {
            var etichetta = TestCase.Id;
            if (!string.IsNullOrWhiteSpace(TestCase.DescrizioneBreve)) etichetta += $"  —  {TestCase.DescrizioneBreve}";
            if (BaselineDiversa) etichetta += "  —  " + string.Format(LocalizationService.Instance.Traduci("SuggTestBaselineDiversaFmt"), UltimaBaseline(TestCase));
            return etichetta;
        }
    }

    private static string UltimaBaseline(TestCase tc) => tc.Esecuzioni.Count > 0 ? tc.Esecuzioni[^1].BaselineSw : "";
}

/// <summary>Suggerimento del Test da riusare (§6.2) e proposta di test correlati (§6.3). Include la baseline
/// SW/HW (dell'ultima revisione) nel confronto ma non la usa per bloccare: se la baseline differisce il
/// candidato resta proposto, con l'indicazione esplicita della differenza (Addendum §16.4), lasciando la
/// decisione all'operatore.</summary>
public static class DuplicateDetectionService
{
    public static List<TestCaseCandidato> TrovaCandidatiIterazione(
        IReadOnlyList<TestCase> archivio, string componente, IEnumerable<string> requisitoId, IEnumerable<string> funzionalita,
        Guid testTemplateUid, string baselineSw, string baselineHw, string? escludiId = null)
        => TrovaCandidatiIterazione(archivio, new[] { componente }, requisitoId, funzionalita, testTemplateUid, baselineSw, baselineHw, escludiId);

    /// <summary>Quanti suggerimenti al massimo: un elenco lungo non viene letto.</summary>
    public const int MassimoSuggerimenti = 3;

    /// <summary>Test da riusare invece di crearne uno nuovo (feedback utente 2026-12-22). Solo due casi: il Test e' identico
    /// (tipo, componente, veicoli, funzionalita', requisiti), oppure copre tipo, componente e veicoli e ha ancora lavoro aperto (da eseguire, N/A,
    /// mai provato) su almeno una delle voci scelte. Una semplice voce in comune non basta: produceva suggerimenti ignorati.
    /// <paramref name="veicoli"/> null = il chiamante non conosce i veicoli, il confronto li salta.</summary>
    public static List<TestCaseCandidato> TrovaCandidatiIterazione(
        IReadOnlyList<TestCase> archivio, IEnumerable<string> componente, IEnumerable<string> requisitoId, IEnumerable<string> funzionalita,
        Guid testTemplateUid, string baselineSw, string baselineHw, string? escludiId = null, IEnumerable<string>? veicoli = null)
    {
        var ecuSet = Insieme(componente);
        var reqSet = Insieme(requisitoId);
        var funzSet = Insieme(funzionalita);
        var veicoliSet = veicoli == null ? null : Insieme(veicoli);
        if (ecuSet.Count == 0 || (reqSet.Count == 0 && funzSet.Count == 0)) return new List<TestCaseCandidato>();

        var trovati = new List<TestCaseCandidato>();
        foreach (var tc in archivio)
        {
            if (tc.Eliminato || tc.Id == escludiId || tc.TestTemplateUid != testTemplateUid || tc.StatoLavoro == StatoLavoroTest.Annullato) continue;
            if (!tc.Funzionalita.Any(funzSet.Contains) && !tc.RequisitoId.Any(reqSet.Contains)) continue;
            var ecuTest = Insieme(tc.Componente);
            if (!ecuSet.IsSubsetOf(ecuTest)) continue;
            var veicoliTest = Insieme(tc.VeicoliEffettivi);
            // Veicolo non ancora scelto e Test con veicolo: non si puo' ancora dire se e' lo stesso caso.
            if (veicoliSet != null && (veicoliSet.Count == 0 ? veicoliTest.Count > 0 : !veicoliSet.IsSubsetOf(veicoliTest))) continue;

            var funzTest = Insieme(tc.Funzionalita);
            var identico = ecuSet.SetEquals(ecuTest) && (veicoliSet == null || veicoliSet.SetEquals(veicoliTest))
                && funzSet.SetEquals(funzTest) && reqSet.SetEquals(Insieme(tc.RequisitoId));

            var ultima = tc.Esecuzioni.Count > 0 ? tc.Esecuzioni[^1] : null;
            var operazioni = (ultima?.Condizioni ?? new List<Condizione>())
                .Where(o => o.Componente.Count == 0 || o.Componente.Any(ecuSet.Contains)).ToList();
            var aperte = new List<string>();
            var considerate = new HashSet<Condizione>();
            foreach (var funz in tc.Funzionalita.Where(funzSet.Contains).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                // Un'operazione senza funzionalita' vale per l'unica del Test; con piu' funzionalita' non si sa quale copra.
                var proprie = operazioni.Where(o => string.Equals(o.Funzionalita, funz, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrWhiteSpace(o.Funzionalita) && funzTest.Count == 1)).ToList();
                considerate.UnionWith(proprie);
                // Senza operazioni proprie e' "mai provata" solo se le altre dichiarano la loro: altrimenti resta un dubbio e non si propone.
                if (proprie.Count == 0 ? operazioni.All(o => !string.IsNullOrWhiteSpace(o.Funzionalita)) : proprie.Any(o => !o.Esito.EEseguito()))
                    aperte.Add(funz);
            }
            if (funzSet.Count == 0) considerate.UnionWith(operazioni);
            var na = considerate.Count(o => o.Esito == Esito.NonApplicabile);
            var daEseguire = considerate.Count(o => !o.Esito.EEseguito()) - na;
            var daCompletare = aperte.Count > 0 || na + daEseguire > 0 || (funzSet.Count == 0 && operazioni.Count == 0);
            if (!identico && !daCompletare) continue;

            trovati.Add(new TestCaseCandidato
            {
                TestCase = tc,
                BaselineDiversa = ultima != null && (ultima.BaselineSw != baselineSw || ultima.BaselineHw != baselineHw),
                Identico = identico,
                DaEseguire = daEseguire,
                NonApplicabili = na,
                FunzionalitaAperte = aperte,
                FunzionalitaMancanti = funzSet.Where(f => !funzTest.Contains(f)).ToList()
            });
        }
        return trovati
            .OrderByDescending(x => x.Identico)
            .ThenBy(x => x.FunzionalitaMancanti.Count)
            .ThenByDescending(x => x.FunzionalitaAperte.Count)
            .ThenBy(x => x.BaselineDiversa)
            .ThenByDescending(x => x.TestCase.UltimaModifica)
            .Take(MassimoSuggerimenti)
            .ToList();
    }

    private static HashSet<string> Insieme(IEnumerable<string> valori) =>
        valori.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Propone come testCorrelati eventuali test su altro template (es. banco -> veicolo) che coprono
    /// lo stesso requisito/funzionalità (§6.3).</summary>
    public static List<TestCase> TrovaCandidatiCorrelati(
        IReadOnlyList<TestCase> archivio, string componente, IEnumerable<string> requisitoId, IEnumerable<string> funzionalita,
        Guid testTemplateUid, string? escludiId = null)
        => TrovaCandidatiCorrelati(archivio, new[] { componente }, requisitoId, funzionalita, testTemplateUid, escludiId);

    public static List<TestCase> TrovaCandidatiCorrelati(
        IReadOnlyList<TestCase> archivio, IEnumerable<string> componente, IEnumerable<string> requisitoId, IEnumerable<string> funzionalita,
        Guid testTemplateUid, string? escludiId = null)
    {
        var ecuSet = componente.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var reqSet = requisitoId.ToHashSet();
        var funzSet = funzionalita.ToHashSet();
        if (reqSet.Count == 0 && funzSet.Count == 0) return new List<TestCase>();

        return archivio
            .Where(tc => !tc.Eliminato && tc.Id != escludiId && tc.Componente.Any(ecuSet.Contains) && tc.TestTemplateUid != testTemplateUid)
            .Where(tc => tc.RequisitoId.Any(reqSet.Contains) || tc.Funzionalita.Any(funzSet.Contains))
            .ToList();
    }

    /// <summary>Rileva ID duplicati tra più file — tipicamente una copia di conflitto SharePoint/OneDrive
    /// creata quando due operatori hanno scritto lo stesso test case in una finestra di sync troppo
    /// ravvicinata: entrambi i file sono JSON validi (non intercettati da "file con problemi"), ma risolvono
    /// allo stesso TestCase.Id, rendendo ambiguo qualunque riferimento incrociato finché non vengono
    /// riconciliati manualmente.</summary>
    public static List<TestCaseDuplicato> TrovaIdDuplicati(IEnumerable<(string Percorso, string Id)> file) =>
        file.GroupBy(f => f.Id)
            .Where(g => g.Count() > 1)
            .Select(g => new TestCaseDuplicato { Id = g.Key, Percorsi = g.Select(f => f.Percorso).OrderBy(p => p).ToList() })
            .OrderBy(d => d.Id)
            .ToList();
}
