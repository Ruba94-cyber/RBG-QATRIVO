using System.Text.RegularExpressions;
using TestLoom.App.Services;

namespace TestLoom.App.Models;

/// <summary>Collegamento di un Requisito a un work item Ticketing: progetto + ID (es. "REQ_PROJ" / "REQ-123").</summary>
public readonly record struct RequisitoPolarionLink(string Progetto, string WorkItemId)
{
    /// <summary>Forma testuale di interscambio (Excel, campo di testo): "PROGETTO/ID".</summary>
    public override string ToString() => Progetto + RequisitoPolarionRegole.Separatore + WorkItemId;
}

/// <summary>
/// Regole uniche per il collegamento Requisito -> Ticketing: validazione (stessi pattern di
/// <see cref="PolarionReadClient"/>), parsing tollerante di quello che l'utente incolla e URL del browser.
/// Puro e senza I/O: usato da editor, import/export Excel, impostazioni e sincronizzazione.
/// </summary>
public static class RequisitoPolarionRegole
{
    public const char Separatore = '/';

    // Esempio: https://host/ticketing/#/project/REQ_PROJ/workitem?id=REQ-123
    // oppure   https://host/ticketing/redirect/project/REQ_PROJ/workitem?id=REQ-123
    private static readonly Regex UrlPattern = new(
        @"/project/(?<p>[A-Za-z][A-Za-z0-9_]*)/workitem\?(?:[^#]*&)?id=(?<i>[A-Za-z][A-Za-z0-9_]*-[0-9]+)(?![0-9A-Za-z_])",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool ProgettoValido(string? progetto) => PolarionReadClient.IsValidProjectId(progetto?.Trim());

    public static bool WorkItemValido(string? id) => PolarionReadClient.IsValidWorkItemId(id?.Trim());

    /// <summary>Collegamento valido e completo di un requisito, oppure null (nessun collegamento o dati incompleti/non validi).</summary>
    public static RequisitoPolarionLink? Di(Requisito? requisito)
    {
        if (requisito is null) return null;
        var p = requisito.PolarionProgetto?.Trim();
        var i = requisito.PolarionWorkItemId?.Trim();
        return ProgettoValido(p) && WorkItemValido(i) ? new RequisitoPolarionLink(p!, i!.ToUpperInvariant()) : null;
    }

    /// <summary>
    /// Interpreta il testo inserito dall'utente. Formati accettati: "PROGETTO/ID", un URL Ticketing con
    /// <c>/project/PROGETTO/workitem?id=ID</c>, oppure il solo "ID" se è indicato un progetto predefinito.
    /// Il testo vuoto non è un errore: significa "nessun collegamento" e restituisce (true, null).
    /// </summary>
    public static bool TryParse(string? testo, string? progettoPredefinito, out RequisitoPolarionLink? link, out string? errore)
    {
        link = null; errore = null;
        var t = (testo ?? "").Trim();
        if (t.Length == 0) return true;

        var url = UrlPattern.Match(t);
        if (url.Success)
        {
            link = new RequisitoPolarionLink(url.Groups["p"].Value, url.Groups["i"].Value.ToUpperInvariant());
            return true;
        }

        var parti = t.Split(Separatore, StringSplitOptions.TrimEntries);
        string progetto, id;
        if (parti.Length == 2) { progetto = parti[0]; id = parti[1]; }
        else if (parti.Length == 1 && !string.IsNullOrWhiteSpace(progettoPredefinito)) { progetto = progettoPredefinito.Trim(); id = parti[0]; }
        else { errore = "formato"; return false; }

        if (!ProgettoValido(progetto)) { errore = "progetto"; return false; }
        if (!WorkItemValido(id)) { errore = "id"; return false; }
        link = new RequisitoPolarionLink(progetto, id.ToUpperInvariant());
        return true;
    }

    /// <summary>Applica (o rimuove, con null) il PRIMO collegamento (campi scalari) su un requisito, normalizzando i campi
    /// vuoti a null. Non tocca i collegamenti aggiuntivi: per sostituirli tutti usare <see cref="ImpostaTutti"/>.</summary>
    public static void Imposta(Requisito requisito, RequisitoPolarionLink? link)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        requisito.PolarionProgetto = link?.Progetto;
        requisito.PolarionWorkItemId = link?.WorkItemId;
    }

    /// <summary>Separatore dei collegamenti multipli nella forma testuale (Excel): "P/ID; P/ID" (accettati anche gli a capo).</summary>
    public const char SeparatoreElenco = ';';

    /// <summary>
    /// TUTTI i collegamenti validi del requisito (API unica, 7.5.0): prima quello scalare (primo collegamento, l'unico che i
    /// client piu vecchi conoscono), poi quelli di <see cref="Requisito.PolarionCollegamentiAggiuntivi"/>, senza duplicati
    /// (confronto senza maiuscole). Le voci incomplete/non valide sono ignorate, non sollevano eccezioni. Se un client vecchio
    /// ha rimosso il primo collegamento gli aggiuntivi restano comunque visibili.
    /// </summary>
    public static IReadOnlyList<RequisitoPolarionLink> Tutti(Requisito? requisito)
    {
        if (requisito is null) return Array.Empty<RequisitoPolarionLink>();
        var primo = Di(requisito);
        var aggiuntivi = requisito.PolarionCollegamentiAggiuntivi;
        if (aggiuntivi is not { Count: > 0 }) return primo is { } solo ? new[] { solo } : Array.Empty<RequisitoPolarionLink>();
        var visti = new HashSet<RequisitoPolarionLink>(ConfrontoSenzaMaiuscole.Instance);
        var result = new List<RequisitoPolarionLink>(aggiuntivi.Count + 1);
        if (primo is { } p && visti.Add(p)) result.Add(p);
        foreach (var r in aggiuntivi)
        {
            if (r is null) continue;
            var progetto = r.Progetto?.Trim();
            var id = r.WorkItemId?.Trim();
            if (!ProgettoValido(progetto) || !WorkItemValido(id)) continue;
            var l = new RequisitoPolarionLink(progetto!, id!.ToUpperInvariant());
            if (visti.Add(l)) result.Add(l);
        }
        return result;
    }

    /// <summary>Sostituisce TUTTI i collegamenti del requisito: il primo nei campi scalari (compatibilita con i client piu
    /// vecchi), gli altri nella lista aggiuntiva (null se non ce ne sono). Deduplica senza maiuscole mantenendo l'ordine.</summary>
    public static void ImpostaTutti(Requisito requisito, IEnumerable<RequisitoPolarionLink> links)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        ArgumentNullException.ThrowIfNull(links);
        var visti = new HashSet<RequisitoPolarionLink>(ConfrontoSenzaMaiuscole.Instance);
        var elenco = links.Where(l => ProgettoValido(l.Progetto) && WorkItemValido(l.WorkItemId) && visti.Add(l)).ToList();
        Imposta(requisito, elenco.Count == 0 ? null : elenco[0]);
        requisito.PolarionCollegamentiAggiuntivi = elenco.Count <= 1 ? null
            : elenco.Skip(1).Select(l => new RequisitoPolarionRiferimento { Progetto = l.Progetto, WorkItemId = l.WorkItemId }).ToList();
    }

    /// <summary>Unione additiva: aggiunge al requisito i collegamenti di <paramref name="nuovi"/> non ancora presenti, senza
    /// mai rimuovere o riordinare quelli esistenti (il primo resta il primo). Ritorna i collegamenti effettivamente aggiunti.</summary>
    public static IReadOnlyList<RequisitoPolarionLink> Unisci(Requisito requisito, IEnumerable<RequisitoPolarionLink> nuovi)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        ArgumentNullException.ThrowIfNull(nuovi);
        var attuali = Tutti(requisito).ToList();
        var visti = new HashSet<RequisitoPolarionLink>(attuali, ConfrontoSenzaMaiuscole.Instance);
        var aggiunti = nuovi.Where(l => ProgettoValido(l.Progetto) && WorkItemValido(l.WorkItemId) && visti.Add(l)).ToList();
        if (aggiunti.Count == 0) return aggiunti;
        if (attuali.Count == 0 && (!string.IsNullOrWhiteSpace(requisito.PolarionProgetto) || !string.IsNullOrWhiteSpace(requisito.PolarionWorkItemId)))
        {
            // Campi scalari valorizzati ma non validi (dato manuale/legacy): non vanno sovrascritti in silenzio. I nuovi
            // collegamenti finiscono tutti tra gli aggiuntivi, il primo resta com'e.
            requisito.PolarionCollegamentiAggiuntivi = (requisito.PolarionCollegamentiAggiuntivi ?? new())
                .Concat(aggiunti.Select(l => new RequisitoPolarionRiferimento { Progetto = l.Progetto, WorkItemId = l.WorkItemId })).ToList();
            return aggiunti;
        }
        // Le voci aggiuntive non valide gia presenti si conservano (mai perdere dati in silenzio).
        var nonValide = (requisito.PolarionCollegamentiAggiuntivi ?? new())
            .Where(r => r is not null && (!ProgettoValido(r.Progetto?.Trim()) || !WorkItemValido(r.WorkItemId?.Trim()))).ToList();
        ImpostaTutti(requisito, attuali.Concat(aggiunti));
        if (nonValide.Count > 0)
            requisito.PolarionCollegamentiAggiuntivi = (requisito.PolarionCollegamentiAggiuntivi ?? new()).Concat(nonValide).ToList();
        return aggiunti;
    }

    /// <summary>Rimuove SOLO il collegamento indicato (tutte le sue occorrenze valide, senza distinguere le maiuscole). Le altre voci
    /// restano nello stesso ordine, comprese quelle non valide o incomplete (anche nel campo scalare): come in <see cref="Unisci"/>
    /// non si perde mai un dato in silenzio. Se si toglie il primo collegamento, il successivo valido diventa il primo.</summary>
    public static void Rimuovi(Requisito requisito, RequisitoPolarionLink link)
    {
        ArgumentNullException.ThrowIfNull(requisito);
        var senzaLink = Tutti(requisito).Where(l => !ConfrontoSenzaMaiuscole.Instance.Equals(l, link)).ToList();
        var scalareValido = Di(requisito) is not null;
        if (scalareValido) Imposta(requisito, senzaLink.FirstOrDefault()); // Tutti() mette il primo in testa: il successivo diventa primo.
        var daMantenere = new HashSet<RequisitoPolarionLink>(scalareValido ? senzaLink.Skip(1) : senzaLink, ConfrontoSenzaMaiuscole.Instance);
        // Si ricostruisce la lista aggiuntiva nell'ordine originale: le voci non valide restano al loro posto, quelle valide
        // restano solo se ancora da mantenere (prima occorrenza, niente duplicati).
        var emessi = new HashSet<RequisitoPolarionLink>(ConfrontoSenzaMaiuscole.Instance);
        var nuovi = new List<RequisitoPolarionRiferimento>();
        foreach (var r in requisito.PolarionCollegamentiAggiuntivi ?? new List<RequisitoPolarionRiferimento>())
        {
            if (r is null) continue;
            var progetto = r.Progetto?.Trim();
            var id = r.WorkItemId?.Trim();
            if (!ProgettoValido(progetto) || !WorkItemValido(id)) { nuovi.Add(r); continue; }
            var l = new RequisitoPolarionLink(progetto!, id!.ToUpperInvariant());
            if (daMantenere.Contains(l) && emessi.Add(l))
                nuovi.Add(new RequisitoPolarionRiferimento { Progetto = l.Progetto, WorkItemId = l.WorkItemId });
        }
        requisito.PolarionCollegamentiAggiuntivi = nuovi.Count == 0 ? null : nuovi;
    }

    /// <summary>Forma testuale di un elenco di collegamenti: "PROGETTO/ID; PROGETTO/ID" (vuota se nessuno).</summary>
    public static string FormattaElenco(IEnumerable<RequisitoPolarionLink> links) =>
        string.Join(SeparatoreElenco + " ", links.Select(l => l.ToString()));

    /// <summary>
    /// Interpreta un elenco di collegamenti separati da ";" o a capo (ogni segmento con le regole di <see cref="TryParse"/>).
    /// Ritorna false se almeno un segmento non e interpretabile: i segmenti validi sono comunque in <paramref name="links"/>
    /// (deduplicati, in ordine) e quelli non validi in <paramref name="nonValidi"/>, mai scartati in silenzio. Vuoto = (true, []).
    /// </summary>
    public static bool TryParseElenco(string? testo, string? progettoPredefinito, out List<RequisitoPolarionLink> links, out List<string> nonValidi)
    {
        links = new List<RequisitoPolarionLink>();
        nonValidi = new List<string>();
        var visti = new HashSet<RequisitoPolarionLink>(ConfrontoSenzaMaiuscole.Instance);
        foreach (var segmento in (testo ?? "").Split(new[] { SeparatoreElenco, '\n', '\r' }, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (!TryParse(segmento, progettoPredefinito, out var link, out _) || link is null) { nonValidi.Add(segmento); continue; }
            if (visti.Add(link.Value)) links.Add(link.Value);
        }
        return nonValidi.Count == 0;
    }

    /// <summary>URL del work item nel browser (sul host dell'API root), o null se l'API root non è HTTPS valida.</summary>
    public static Uri? UrlBrowser(string? apiRoot, RequisitoPolarionLink link)
    {
        if (!Uri.TryCreate(apiRoot, UriKind.Absolute, out var api) || api.Scheme != Uri.UriSchemeHttps) return null;
        if (!ProgettoValido(link.Progetto) || !WorkItemValido(link.WorkItemId)) return null;
        return new Uri(new Uri(api.GetLeftPart(UriPartial.Authority)),
            "/ticketing/redirect/project/" + Uri.EscapeDataString(link.Progetto) +
            "/workitem?id=" + Uri.EscapeDataString(link.WorkItemId));
    }

    /// <summary>Elenco (senza duplicati) dei collegamenti validi dei requisiti NON archiviati, ordinato in modo stabile.</summary>
    public static IReadOnlyList<RequisitoPolarionLink> CollegamentiAttivi(IEnumerable<Requisito> requisiti)
    {
        ArgumentNullException.ThrowIfNull(requisiti);
        var set = new HashSet<RequisitoPolarionLink>(ConfrontoSenzaMaiuscole.Instance);
        foreach (var r in requisiti)
        {
            if (r.Archiviata) continue;
            foreach (var l in Tutti(r)) set.Add(l);
        }
        return set.OrderBy(l => l.Progetto, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.WorkItemId, StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>Uguaglianza dei collegamenti senza distinguere le maiuscole (Ticketing e il file system le trattano allo stesso modo).</summary>
public sealed class ConfrontoSenzaMaiuscole : IEqualityComparer<RequisitoPolarionLink>
{
    public static readonly ConfrontoSenzaMaiuscole Instance = new();
    public bool Equals(RequisitoPolarionLink x, RequisitoPolarionLink y) =>
        string.Equals(x.Progetto, y.Progetto, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(x.WorkItemId, y.WorkItemId, StringComparison.OrdinalIgnoreCase);
    public int GetHashCode(RequisitoPolarionLink l) => HashCode.Combine(
        StringComparer.OrdinalIgnoreCase.GetHashCode(l.Progetto), StringComparer.OrdinalIgnoreCase.GetHashCode(l.WorkItemId));
}

/// <summary>Famiglia di stato Ticketing usata per colore e filtro (indipendente dal vocabolario esatto del progetto).</summary>
public enum PolarionStatoClasse
{
    /// <summary>Il requisito non ha un collegamento Ticketing.</summary>
    NonCollegato = 0,
    /// <summary>Collegato ma nessuno stato letto (non ancora sincronizzato, offline, progetto non configurato).</summary>
    NonDisponibile = 1,
    Aperto = 2,
    InLavorazione = 3,
    Chiuso = 4
}

/// <summary>Classificazione degli stati Ticketing (stessa logica del colore dello stato TICKET nelle tabelle NC/CR).</summary>
public static class PolarionStatoClassificatore
{
    public static PolarionStatoClasse Classifica(string? status)
    {
        var t = (status ?? "").Trim().ToLowerInvariant();
        if (t.Length == 0) return PolarionStatoClasse.NonDisponibile;
        if (t.Contains("clos") || t.Contains("chius") || t.Contains("resol") || t.Contains("verif") || t.Contains("done") || t.Contains("rejected") || t.Contains("rifiut")
            || t.Contains("approv") || t.Contains("accept") || t.Contains("complet") || t.Contains("releas") || t.Contains("obsolet"))
            return PolarionStatoClasse.Chiuso;
        if (t.Contains("test") || t.Contains("progress") || t.Contains("lavoraz") || t.Contains("review") || t.Contains("analy") || t.Contains("implement"))
            return PolarionStatoClasse.InLavorazione;
        return PolarionStatoClasse.Aperto;
    }
}
