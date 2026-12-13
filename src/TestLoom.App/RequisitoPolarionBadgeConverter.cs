using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.Views;

namespace TestLoom.App;

/// <summary>Badge Ticketing di un requisito per liste ed editor.</summary>
public sealed class RequisitoBadge
{
    public string Id { get; init; } = "";
    public string Testo { get; init; } = "";
    public string Tooltip { get; init; } = "";
    public IBrush Pennello { get; init; } = Brushes.Gray;
}

/// <summary>
/// Converter (DataPaths, versione cache) -> badge. Legge SOLO la cache in memoria <see cref="RequisitoPolarionCache"/>: nessun
/// I/O per riga e nessuna rete. Un requisito senza collegamento (o con cache non ancora pronta) non produce badge.
/// Valori: [0] TestCase o string (ID requisito), [1] DataPaths, [2] versione (serve solo a rinfrescare il binding).
/// Parametro per un singolo ID: "testo", "pennello", "tooltip", "visibile"; senza parametro con TestCase: elenco di <see cref="RequisitoBadge"/>.
/// </summary>
public sealed class RequisitoPolarionBadgeConverter : IMultiValueConverter
{
    public static readonly RequisitoPolarionBadgeConverter Instance = new();
    private const int MaxBadgePerRiga = 4;

    public static RequisitoBadge? Crea(DataPaths? paths, string id)
    {
        var tutti = RequisitoPolarionCache.TryGetTutti(paths, id);
        if (tutti is not { Count: > 0 } || !tutti[0].Collegato) return null;
        var s = tutti[0];
        var loc = LocalizationService.Instance;
        var testo = s.TestoBreve(loc) + (tutti.Count > 1 ? " (+" + (tutti.Count - 1) + ")" : "");
        var tip = id + "\n" + TooltipCollegamenti(tutti, loc) + "\n" + loc.Scegli("Clic per il dettaglio", "Click for details", "Clic pour le détail");
        return new RequisitoBadge { Id = id, Testo = id + " · " + testo, Tooltip = tip, Pennello = RequisitoPolarionUi.Pennello(s.Classe, s.Obsoleto) };
    }

    /// <summary>Una riga per collegamento: "PROGETTO/ID · classe · commenti" (7.5.0, collegamenti multipli).</summary>
    private static string TooltipCollegamenti(IReadOnlyList<RequisitoPolarionStato> stati, LocalizationService loc) =>
        string.Join("\n", stati.Where(s => s.Collegato).Select(s => s.Link + " · " + RequisitoPolarionUi.EtichettaClasse(s.Classe) +
            (s.Classe == PolarionStatoClasse.NonDisponibile ? "" : " · " + loc.Scegli("Commenti", "Comments", "Commentaires") + ": " + s.Commenti)));

    /// <summary>Testo della cella Ticketing della tabella Requisiti: tutti i collegamenti, ciascuno con lo stato in cache
    /// ("PROGETTO/ID: stato; ...") se la cache corrisponde ai collegamenti correnti, altrimenti i soli collegamenti.</summary>
    internal static string TestoCella(IReadOnlyList<RequisitoPolarionLink> links, IReadOnlyList<RequisitoPolarionStato>? stati, LocalizationService loc)
    {
        if (stati is null || !Coerente(links, stati)) return RequisitoPolarionRegole.FormattaElenco(links);
        return links.Count == 1 ? stati[0].TestoBreve(loc)
            : string.Join("; ", stati.Select(s => s.Link!.Value.WorkItemId + ": " + s.TestoBreve(loc)));
    }

    /// <summary>La cache descrive esattamente i collegamenti correnti (stesso ordine, senza maiuscole)?</summary>
    internal static bool Coerente(IReadOnlyList<RequisitoPolarionLink> links, IReadOnlyList<RequisitoPolarionStato>? stati) =>
        stati is not null && links.Count > 0 && stati.Count == links.Count &&
        links.Zip(stati).All(p => p.Second.Link is { } l && ConfrontoSenzaMaiuscole.Instance.Equals(l, p.First));

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var paths = values.Count > 1 ? values[1] as DataPaths : null;
        var modo = parameter?.ToString();
        if (values.Count > 0 && values[0] is string idSingolo)
        {
            var b = Crea(paths, idSingolo);
            return modo switch
            {
                "visibile" => b is not null,
                "pennello" => b?.Pennello ?? Brushes.Transparent,
                "tooltip" => b?.Tooltip ?? "",
                _ => b?.Testo ?? ""
            };
        }
        if (values.Count > 0 && values[0] is Requisito req)
        {
            // Cella della tabella Requisiti: i collegamenti possono essere appena stati modificati e non ancora salvati.
            var links = RequisitoPolarionRegole.Tutti(req);
            var inModifica = values.Count > 3 && values[3] is true;
            var loc = LocalizationService.Instance;
            var stati = links.Count == 0 ? null : RequisitoPolarionCache.TryGetTutti(paths, req.Id);
            var coerente = Coerente(links, stati);
            return modo switch
            {
                "pennello" => coerente ? RequisitoPolarionUi.Pennello(stati![0].Classe, stati[0].Obsoleto) : Brushes.Gray,
                "tooltip" => coerente ? req.Id + "\n" + TooltipCollegamenti(stati!, loc) + "\n" + loc.Scegli("Clic per il dettaglio", "Click for details", "Clic pour le détail")
                    : links.Count == 0
                    ? (inModifica ? loc.Scegli("Clic per collegare il requisito a uno o piu work item Ticketing (progetto e ID)", "Click to link the requirement to one or more Ticketing work items (project and ID)", "Cliquez pour lier l'exigence à un ou plusieurs work items Ticketing (projet et ID)")
                                  : loc.Scegli("Nessun collegamento Ticketing", "No Ticketing link", "Aucun lien Ticketing"))
                    : RequisitoPolarionRegole.FormattaElenco(links) + " · " + loc.Scegli("non ancora sincronizzato o non salvato", "not yet synced or not saved", "pas encore synchronisé ou enregistré"),
                _ => links.Count == 0 ? (inModifica ? loc.Scegli("Collega…", "Link…", "Lier…") : loc.Scegli("Non collegato", "Not linked", "Non lié")) : TestoCella(links, stati, loc)
            };
        }
        if (values.Count > 0 && values[0] is TestCase tc)
        {
            var elenco = new List<RequisitoBadge>();
            foreach (var id in tc.RequisitoId)
            {
                if (Crea(paths, id) is { } b) elenco.Add(b);
                if (elenco.Count == MaxBadgePerRiga) break;
            }
            return elenco;
        }
        return modo == "visibile" ? false : modo == "pennello" ? Brushes.Transparent : (object?)(modo == null ? new List<RequisitoBadge>() : "");
    }
}
