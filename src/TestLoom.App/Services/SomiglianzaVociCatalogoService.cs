using System.Globalization;
using System.Text;

namespace TestLoom.App.Services;

/// <summary>Voce di catalogo simile a quella che l'utente sta per creare (feedback 2026-11-27 §4).
/// <see cref="DuplicatoCerto"/> = identica dopo normalizzazione (maiuscole, spazi, punteggiatura, accenti).</summary>
public sealed record VoceSimile(string Nome, double Punteggio, bool DuplicatoCerto);

/// <summary>
/// Servizio puro (nessuno stato, nessun I/O) che trova le voci di catalogo simili a un nome digitato, usato dalla
/// creazione guidata dall'editor test per suggerire un duplicato prima di crearlo (feedback 2026-11-27 §4).
/// Normalizzazione: minuscole, accenti/diacritici rimossi, spazi e punteggiatura eliminati ("defensive 110" ==
/// "DEFENSIVE110"). Fuzzy: distanza di Levenshtein limitata (refusi) e contenimento (sottostringa compatta o tutte le
/// parole della voce più corta presenti nell'altra). Pensato per cataloghi da migliaia di voci: la query è normalizzata
/// una volta, le voci in un buffer riusato (nessuna stringa per voce), Levenshtein solo se la differenza di lunghezza
/// lo consente e con righe su stack.
/// </summary>
public static class SomiglianzaVociCatalogoService
{
    public const int MaxSuggerimenti = 5;

    /// <summary>Lunghezza minima (normalizzata) perché il contenimento conti: evita che "ab" suggerisca mezzo catalogo.</summary>
    private const int LunghezzaMinimaContenimento = 4;

    /// <summary>Oltre questa lunghezza normalizzata si salta Levenshtein (stackalloc limitato); restano uguaglianza e contenimento.</summary>
    private const int LunghezzaMassimaLevenshtein = 128;

    /// <summary>Sotto questa lunghezza un carattere diverso non è un refuso ma un'altra sigla ("ABS"/"ABC", "EBS"/"ESS").</summary>
    private const int LunghezzaMinimaRefuso = 5;

    private const int PrimoCarattereMappato = 0x00C0;
    private const int UltimoCarattereMappato = 0x024F;

    /// <summary>Tabella precalcolata (una volta) per i caratteri latini accentati: carattere base minuscolo o '\0' se il
    /// carattere non è alfanumerico. Evita string.Normalize per ogni voce.</summary>
    private static readonly char[] MappaLatina = CostruisciMappaLatina();

    private static char[] CostruisciMappaLatina()
    {
        var mappa = new char[UltimoCarattereMappato - PrimoCarattereMappato + 1];
        for (var c = PrimoCarattereMappato; c <= UltimoCarattereMappato; c++)
        {
            var scomposto = ((char)c).ToString().Normalize(NormalizationForm.FormD);
            var baseChar = '\0';
            foreach (var ch in scomposto)
            {
                if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
                baseChar = char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '\0';
                break;
            }
            mappa[c - PrimoCarattereMappato] = baseChar;
        }
        return mappa;
    }

    /// <summary>Carattere normalizzato (minuscolo, senza accento) o '\0' se è un separatore (spazio, punteggiatura).</summary>
    private static char NormalizzaCarattere(char c)
    {
        if (c < 128)
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') return c;
            if (c is >= 'A' and <= 'Z') return (char)(c + 32);
            return '\0';
        }
        if (c >= PrimoCarattereMappato && c <= UltimoCarattereMappato) return MappaLatina[c - PrimoCarattereMappato];
        return char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : '\0';
    }

    /// <summary>Forma compatta: solo lettere/cifre minuscole senza accenti, separatori eliminati.</summary>
    public static string Normalizza(string? testo)
    {
        if (string.IsNullOrEmpty(testo)) return "";
        Span<char> buffer = testo.Length <= 256 ? stackalloc char[testo.Length] : new char[testo.Length];
        return new string(buffer[..ScriviCompatta(testo, buffer)]);
    }

    private static int ScriviCompatta(ReadOnlySpan<char> testo, Span<char> dest)
    {
        var n = 0;
        foreach (var c in testo)
        {
            var m = NormalizzaCarattere(c);
            if (m != '\0') dest[n++] = m;
        }
        return n;
    }

    /// <summary>Forma "a parole": come la compatta ma ogni sequenza di separatori diventa un singolo spazio, con uno spazio
    /// in testa e in coda (" defensive 110 "), così "tutte le parole contenute" è una ricerca " parola " senza split.</summary>
    private static int ScriviAParole(ReadOnlySpan<char> testo, Span<char> dest)
    {
        var n = 0;
        dest[n++] = ' ';
        foreach (var c in testo)
        {
            var m = NormalizzaCarattere(c);
            if (m != '\0') dest[n++] = m;
            else if (dest[n - 1] != ' ') dest[n++] = ' ';
        }
        if (dest[n - 1] != ' ') dest[n++] = ' ';
        return n;
    }

    /// <summary>Al più <paramref name="max"/> voci simili a <paramref name="query"/>, per punteggio decrescente (a parità,
    /// per nome). Le voci vuote sono ignorate; i duplicati di nome nel catalogo compaiono una volta sola.</summary>
    public static IReadOnlyList<VoceSimile> TrovaSimili(string? query, IEnumerable<string> voci, int max = MaxSuggerimenti)
    {
        ArgumentNullException.ThrowIfNull(voci);
        if (max <= 0 || string.IsNullOrWhiteSpace(query)) return Array.Empty<VoceSimile>();

        var q = query.AsSpan();
        var qCompatta = new char[q.Length];
        var qLen = ScriviCompatta(q, qCompatta);
        if (qLen == 0) return Array.Empty<VoceSimile>();
        var qParole = new char[q.Length * 2 + 2];
        var qParoleLen = ScriviAParole(q, qParole);

        var risultati = new List<VoceSimile>();
        var visti = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        char[] bufCompatta = new char[64];
        char[] bufParole = new char[130];

        foreach (var voce in voci)
        {
            if (string.IsNullOrWhiteSpace(voce)) continue;
            if (bufCompatta.Length < voce.Length) bufCompatta = new char[voce.Length * 2];
            var vLen = ScriviCompatta(voce, bufCompatta);
            if (vLen == 0) continue;
            var vCompatta = new ReadOnlySpan<char>(bufCompatta, 0, vLen);
            var qSpan = new ReadOnlySpan<char>(qCompatta, 0, qLen);

            double punteggio;
            var duplicato = false;
            if (vCompatta.SequenceEqual(qSpan))
            {
                punteggio = 1.0;
                duplicato = true;
            }
            else
            {
                punteggio = PunteggioFuzzy(qSpan, vCompatta);
                if (punteggio <= 0)
                {
                    if (bufParole.Length < voce.Length * 2 + 2) bufParole = new char[voce.Length * 2 + 2];
                    var vParoleLen = ScriviAParole(voce, bufParole);
                    punteggio = PunteggioParole(new ReadOnlySpan<char>(qParole, 0, qParoleLen), new ReadOnlySpan<char>(bufParole, 0, vParoleLen));
                }
            }
            if (punteggio <= 0 || !visti.Add(voce)) continue;
            risultati.Add(new VoceSimile(voce, punteggio, duplicato));
        }

        risultati.Sort((a, b) =>
        {
            var c = b.Punteggio.CompareTo(a.Punteggio);
            return c != 0 ? c : StringComparer.OrdinalIgnoreCase.Compare(a.Nome, b.Nome);
        });
        if (risultati.Count > max) risultati.RemoveRange(max, risultati.Count - max);
        return risultati;
    }

    /// <summary>Distanza massima accettata come refuso: 1 fino a 11 caratteri, poi una ogni 6, al più 3 ("Diagnosi CAN"/"Diagnosi LIN": 2 su 11, parole diverse).</summary>
    internal static int DistanzaMassima(int lunghezza) => Math.Clamp(lunghezza / 6, 1, 3);

    /// <summary>Contenimento compatto (0.6..0.9 secondo il rapporto di lunghezza) o refuso (0.5..0.95 secondo la distanza).
    /// 0 = non simile.</summary>
    private static double PunteggioFuzzy(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var corta = a.Length <= b.Length ? a : b;
        var lunga = a.Length <= b.Length ? b : a;
        var punteggio = 0.0;
        if (corta.Length >= LunghezzaMinimaContenimento && lunga.IndexOf(corta, StringComparison.Ordinal) >= 0)
            punteggio = 0.6 + 0.3 * corta.Length / lunga.Length;

        var soglia = DistanzaMassima(lunga.Length);
        if (lunga.Length - corta.Length <= soglia && lunga.Length <= LunghezzaMassimaLevenshtein
            && corta.Length >= LunghezzaMinimaRefuso && StesseCifre(a, b))
        {
            var d = LevenshteinLimitata(a, b, soglia);
            if (d <= soglia) punteggio = Math.Max(punteggio, Math.Max(0.5, 0.95 - 0.15 * d));
        }
        return punteggio;
    }

    /// <summary>Le cifre in ordine coincidono? "BCM1"/"BCM2" o "Dalia MY23"/"Dalia MY24" sono voci diverse, non refusi.</summary>
    private static bool StesseCifre(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int i = 0, j = 0;
        while (true)
        {
            while (i < a.Length && !char.IsAsciiDigit(a[i])) i++;
            while (j < b.Length && !char.IsAsciiDigit(b[j])) j++;
            if (i == a.Length || j == b.Length) return i == a.Length && j == b.Length;
            if (a[i++] != b[j++]) return false;
        }
    }

    /// <summary>Tutte le parole (≥ 3 caratteri) della forma più corta presenti come parole intere nell'altra: 0.55.
    /// Le parole corte da sole (es. "abs") non bastano, per non suggerire voci che condividono solo un prefisso.</summary>
    private static double PunteggioParole(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        var corta = a.Length <= b.Length ? a : b;
        var lunga = a.Length <= b.Length ? b : a;
        var parole = 0;
        var inizio = 1;
        for (var i = 1; i < corta.Length; i++)
        {
            if (corta[i] != ' ') continue;
            var parola = corta[(inizio - 1)..(i + 1)]; // " parola " con gli spazi di contorno
            inizio = i + 1;
            if (parola.Length - 2 < 3) continue;
            if (lunga.IndexOf(parola, StringComparison.Ordinal) < 0) return 0;
            parole++;
        }
        return parole > 0 ? 0.55 : 0;
    }

    /// <summary>Levenshtein con uscita anticipata: restituisce soglia+1 appena tutte le celle di una riga la superano.</summary>
    internal static int LevenshteinLimitata(ReadOnlySpan<char> a, ReadOnlySpan<char> b, int soglia)
    {
        if (Math.Abs(a.Length - b.Length) > soglia) return soglia + 1;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        Span<int> precedente = b.Length <= 256 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
        Span<int> corrente = b.Length <= 256 ? stackalloc int[b.Length + 1] : new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) precedente[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            corrente[0] = i;
            var minimoRiga = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var costo = a[i - 1] == b[j - 1] ? 0 : 1;
                var v = Math.Min(Math.Min(corrente[j - 1] + 1, precedente[j] + 1), precedente[j - 1] + costo);
                corrente[j] = v;
                if (v < minimoRiga) minimoRiga = v;
            }
            if (minimoRiga > soglia) return soglia + 1;
            var tmp = precedente; precedente = corrente; corrente = tmp;
        }
        return precedente[b.Length];
    }
}
