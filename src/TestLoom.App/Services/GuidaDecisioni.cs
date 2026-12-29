using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>
/// Testi guidati per le decisioni che scartano o eliminano dati: cosa succede, cosa si perde, se si puo' tornare indietro.
/// Chi decide (spesso un Master che non conosce il funzionamento interno) deve leggere solo parole d'uso comune e solo
/// promesse vere: il cestino di recupero ripristina un record eliminato, ma una versione scartata mentre il record esiste
/// ancora si puo' soltanto rileggere.
/// </summary>
public static class GuidaDecisioni
{
    private const int MaxCampi = 8;
    private const int MaxValore = 70;

    private static string T(string it, string en, string fr) => LocalizationService.Instance.Scegli(it, en, fr);

    public static string TitoloPerdita => T("Cosa si perde", "What is lost", "Ce qui est perdu");
    public static string TitoloIndietro => T("Si può tornare indietro?", "Can it be undone?", "Peut-on revenir en arrière ?");

    /// <summary>Messaggio in blocchi separati; i blocchi vuoti non compaiono.</summary>
    public static string Componi(string cosaSuccede, string? cosaSiPerde, string tornareIndietro, string? consiglio = null)
    {
        var blocchi = new List<string> { T("Cosa succede", "What happens", "Ce qui se passe") + "\n" + cosaSuccede };
        if (!string.IsNullOrWhiteSpace(cosaSiPerde)) blocchi.Add(TitoloPerdita + "\n" + cosaSiPerde);
        blocchi.Add(TitoloIndietro + "\n" + tornareIndietro);
        if (!string.IsNullOrWhiteSpace(consiglio)) blocchi.Add(consiglio);
        return string.Join("\n\n", blocchi);
    }

    /// <summary>Una versione scartata resta in copia, ma il ripristino non sovrascrive mai un record esistente.</summary>
    public static string IndietroVersioneScartata => T(
        "Non con un clic. Una copia delle versioni scartate resta in Impostazioni → Cestino di recupero: con «Vedi contenuto» puoi rileggerla e riscrivere a mano ciò che ti serve.",
        "Not with one click. A copy of the discarded versions stays in Settings → Recovery bin: use \"View content\" to read it and retype what you need.",
        "Pas en un clic. Une copie des versions écartées reste dans Paramètres → Corbeille de récupération : « Voir le contenu » permet de la relire et de ressaisir ce qui est utile.");

    public static string IndietroRecordEliminato => T(
        "Sì. Una copia completa resta in Impostazioni → Cestino di recupero: da lì un Master può premere «Ripristina».",
        "Yes. A full copy stays in Settings → Recovery bin: a Master can press \"Restore\" there.",
        "Oui. Une copie complète reste dans Paramètres → Corbeille de récupération : un Master peut y cliquer sur « Restaurer ».");

    public static string IndietroVoceCatalogo => T(
        "No, non dall'app: le voci dei cataloghi non passano dal cestino di recupero. Per riaverla bisogna crearla di nuovo.",
        "No, not from the app: catalog entries do not go to the recovery bin. To have it back you must create it again.",
        "Non, pas depuis l'application : les entrées des catalogues ne passent pas par la corbeille de récupération. Il faudrait la recréer.");

    public static string ConsiglioConfronta => T(
        "Ti serve qualcosa da entrambe le versioni? Premi Annulla e usa «Confronta e risolvi».",
        "Do you need something from both versions? Press Cancel and use \"Compare and resolve\".",
        "Besoin d'éléments des deux versions ? Appuyez sur Annuler et utilisez « Comparer et résoudre ».");

    /// <summary>Elenco leggibile dei campi che cambiano tenendo una versione e scartando l'altra.</summary>
    public static string CampiPersi(RecordMergeKind kind, byte[]? tenuta, byte[]? scartata)
    {
        if (tenuta is not { Length: > 0 } || scartata is not { Length: > 0 }) return NonConfrontabile;
        IReadOnlyList<RecordMergeField>? diversi;
        try { diversi = RecordMergeEngine.Prepare(kind, tenuta, scartata).Plan?.Differences; }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or NotSupportedException or FormatException)
        {
            diversi = null;
        }
        if (diversi == null) return NonConfrontabile;
        if (diversi.Count == 0) return T("• Nulla: i dati sono uguali.", "• Nothing: the data is the same.", "• Rien : les données sont identiques.");
        var righe = diversi.Take(MaxCampi).Select(d => string.Format(
            T("• {0}: resta «{1}», si perde «{2}»", "• {0}: \"{1}\" stays, \"{2}\" is lost", "• {0} : « {1} » reste, « {2} » est perdu"),
            d.Label, Estratto(d.MiaTesto, d.LoroTesto), Estratto(d.LoroTesto, d.MiaTesto))).ToList();
        if (diversi.Count > MaxCampi)
            righe.Add(string.Format(T("• …e altri {0} campi: li vedi tutti con «Confronta e risolvi»", "• …and {0} more fields: see them all with \"Compare and resolve\"", "• …et {0} autres champs : voyez-les tous avec « Comparer et résoudre »"), diversi.Count - MaxCampi));
        return string.Join("\n", righe);
    }

    public static string NonConfrontabile => T(
        "• Tutto ciò che è diverso in quella versione: qui non è possibile elencarlo campo per campo.",
        "• Everything that differs in that version: it cannot be listed field by field here.",
        "• Tout ce qui diffère dans cette version : impossible de le détailler champ par champ ici.");

    public static string ContenutoNonArrivato => T(
        "• Non si può sapere: il contenuto di questa versione non è ancora arrivato su questo PC e non sarà copiato nel cestino di recupero. Meglio aspettare: apri TestLoom sul PC che l'ha salvata, attendi la sincronizzazione e premi Aggiorna.",
        "• Unknown: the content of this version has not reached this PC yet and will not be copied to the recovery bin. It is better to wait: open TestLoom on the PC that saved it, wait for synchronization and press Refresh.",
        "• Inconnu : le contenu de cette version n'est pas encore arrivé sur ce PC et ne sera pas copié dans la corbeille de récupération. Mieux vaut attendre : ouvrez TestLoom sur le PC qui l'a enregistrée, attendez la synchronisation et cliquez sur Actualiser.");

    /// <summary>Come <see cref="Accorcia"/>, ma parte vicino al primo punto diverso: due testi lunghi uguali all'inizio
    /// altrimenti apparirebbero identici.</summary>
    internal static string Estratto(string? testo, string? altro)
    {
        string a = Compatta(testo), b = Compatta(altro);
        var uguali = 0;
        while (uguali < a.Length && uguali < b.Length && a[uguali] == b[uguali]) uguali++;
        if (Math.Max(a.Length, b.Length) <= MaxValore || uguali < MaxValore / 2) return Accorcia(a);
        return "…" + Accorcia(a[(uguali - 20)..]);
    }

    private static string Compatta(string? testo) =>
        string.Join(" ", (testo ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Si puo' tornare indietro dopo aver scartato delle versioni? Dice il vero anche quando il contenuto di alcune non
    /// e' ancora arrivato (non puo' essere copiato) e quando il record e' eliminato (il ripristino allora funziona).</summary>
    public static string IndietroDopoScelta(int nonArrivate, bool recordPresente)
    {
        var testo = recordPresente ? IndietroVersioneScartata : T(
            "Sì. Una copia delle versioni scartate resta in Impostazioni → Cestino di recupero: da lì un Master può premere «Ripristina».",
            "Yes. A copy of the discarded versions stays in Settings → Recovery bin: a Master can press \"Restore\" there.",
            "Oui. Une copie des versions écartées reste dans Paramètres → Corbeille de récupération : un Master peut y cliquer sur « Restaurer ».");
        return nonArrivate == 0 ? testo : testo + "\n" + AvvisoNonCopiate(nonArrivate);
    }

    public static string AvvisoNonCopiate(int n) => string.Format(T(
        "Attenzione: versioni non ancora arrivate su questo PC e quindi NON copiate nel cestino: {0}.",
        "Warning: versions that have not reached this PC yet and are therefore NOT copied to the bin: {0}.",
        "Attention : versions pas encore arrivées sur ce PC et donc NON copiées dans la corbeille : {0}."), n);

    internal static string Accorcia(string? testo)
    {
        var t = Compatta(testo);
        if (t.Length == 0) return T("vuoto", "empty", "vide");
        return t.Length <= MaxValore ? t : t[..MaxValore].TrimEnd() + "…";
    }

    /// <summary>A quali dati appartiene un file illeggibile, dedotto dalla sua cartella.</summary>
    public static string DescriviFile(string? percorso)
    {
        var parti = (percorso ?? "").Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool In(string cartella) => parti.Any(p => p.Equals(cartella, StringComparison.OrdinalIgnoreCase));
        if (In("cestino")) return T("Un Test archiviato", "An archived Test", "Un Test archivé");
        if (In("testcases")) return T("Un Test", "A Test", "Un Test");
        if (In("nonconformita")) return T("Una non conformità", "A non-conformity", "Une non-conformité");
        if (In("change-requests")) return T("Una Change Request", "A Change Request", "Une Change Request");
        if (In("segnalazioni")) return T("Una segnalazione", "A report", "Un signalement");
        if (In("notifiche")) return T("Le notifiche", "Notifications", "Les notifications");
        return T("Un file di dati condiviso", "A shared data file", "Un fichier de données partagé");
    }
}
