using System.Text;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Esito della rigenerazione dell'indice allegati.</summary>
/// <param name="EtichetteScritte">Etichette "TEST &lt;ID&gt; - &lt;titolo&gt;.txt" create o aggiornate durante la rigenerazione.</param>
/// <param name="EtichetteNonScritte">Cartelle di Test noti per cui l'etichetta non è stata scritta per un errore (tollerato).</param>
public sealed record EsitoIndiceAllegati(bool Riuscito, int Righe, string? Errore, int EtichetteScritte = 0, int EtichetteNonScritte = 0)
{
    public static EsitoIndiceAllegati Fallito(string errore) => new(false, 0, errore);
}

/// <summary>
/// Indice leggibile <c>allegati/test/_INDICE_ALLEGATI.csv</c> (feedback 2026-11-30, sezione C): una riga per cartella
/// allegati di Test con ID, UID, componente, titolo, cartella e numero di allegati. Non è autorevole (la fonte resta il JSON
/// del Test) e NON viene riscritto a ogni salvataggio da tutti i PC: si rigenera su comando da Impostazioni.
///
/// - I dati dei Test arrivano dalla fotografia in memoria del repository (indice locale), mai rileggendo tutti i JSON;
///   del file system si enumera soltanto l'elenco delle cartelle bucket (metadati, nessuna idratazione OneDrive).
/// - Scrittura atomica sotto <see cref="DomainRecordCommitLock"/> sul file indice: due istanze sullo stesso PC sono
///   serializzate; fra PC diversi una sostituzione concorrente viene rilevata da WriteBytesAtomic e riportata come
///   errore tollerato (l'indice resta comunque un CSV completo, scritto dall'altra postazione).
/// - Ogni errore viene restituito nell'esito e registrato: mai un'eccezione verso il chiamante.
/// - Prima dell'indice crea/aggiorna l'etichetta leggibile di ogni cartella di un Test noto (review C, L2): le cartelle
///   di Test non più salvati dalla 7.7.0 altrimenti non la riceverebbero mai. Le etichette già corrette non vengono
///   riscritte; gli errori sono contati, mai bloccanti.
/// </summary>
public static class IndiceAllegatiTestService
{
    private static readonly string[] Intestazioni = { "ID", "UID", "Componente", "Titolo", "Cartella", "Numero allegati" };
    private const char Separatore = ';';

    public static EsitoIndiceAllegati Rigenera(DataPaths paths, IReadOnlyList<TestCase> testCases, TimeSpan? lockTimeout = null)
    {
        try
        {
            if (!WorkspaceWritePolicy.CanWrite(paths))
                return EsitoIndiceAllegati.Fallito("cartella condivisa in sola lettura");
            var root = paths.AllegatiTestRootDir;
            if (!Directory.Exists(root))
                return EsitoIndiceAllegati.Fallito("cartella allegati dei Test non presente");

            var testConCartella = new List<TestCase>();
            var righe = CostruisciRighe(paths, testCases, testConCartella);
            var (scritte, nonScritte) = AggiornaEtichette(paths, testConCartella);
            var bytes = Codifica(righe);
            var file = paths.IndiceAllegatiTestFile;
            using (DomainRecordCommitLock.Acquire("Indice allegati", "_INDICE_ALLEGATI", file, lockTimeout ?? TimeSpan.FromSeconds(5)))
                JsonIo.WriteBytesAtomic(file, bytes, overwrite: true);
            DiagnosticTraceService.Registra("Allegati.Indice", $"rigenerato righe={righe.Count} etichette={scritte} etichetteErrore={nonScritte}");
            return new EsitoIndiceAllegati(true, righe.Count, null, scritte, nonScritte);
        }
        catch (Exception ex)
        {
            CrashLogService.Registra("Rigenerazione indice allegati Test", ex);
            return EsitoIndiceAllegati.Fallito(ex.Message);
        }
    }

    private static (int Scritte, int NonScritte) AggiornaEtichette(DataPaths paths, IEnumerable<TestCase> testCases)
    {
        int scritte = 0, nonScritte = 0;
        foreach (var tc in testCases)
        {
            try { if (EtichettaAllegatiTestService.Aggiorna(paths, tc, DateTime.Now)) scritte++; }
            catch (Exception ex)
            {
                nonScritte++;
                CrashLogService.Registra($"Etichetta cartella allegati Test {tc.Id} (rigenerazione indice)", ex);
            }
        }
        return (scritte, nonScritte);
    }

    internal static List<string[]> CostruisciRighe(DataPaths paths, IReadOnlyList<TestCase> testCases,
        List<TestCase>? testConCartella = null)
    {
        var perUid = new Dictionary<Guid, TestCase>();
        foreach (var tc in testCases)
        {
            // In caso di duplicati (copia di conflitto) vince il record attivo.
            if (!perUid.TryGetValue(tc.Uid, out var esistente) || (esistente.Eliminato && !tc.Eliminato))
                perUid[tc.Uid] = tc;
        }

        var righe = new List<string[]>();
        foreach (var dir in Directory.EnumerateDirectories(paths.AllegatiTestRootDir, "*", SearchOption.TopDirectoryOnly))
        {
            if (EtichettaAllegatiTestService.UidDaCartella(dir) is not { } uid) continue;
            var cartella = Path.GetFileName(dir);
            if (perUid.TryGetValue(uid, out var tc))
            {
                testConCartella?.Add(tc);
                var titolo = tc.Eliminato ? $"{tc.DescrizioneBreve} (nel cestino)".Trim() : tc.DescrizioneBreve;
                righe.Add(new[]
                {
                    tc.Id, uid.ToString("N"), string.Join(", ", tc.Componente.AsEnumerable()), titolo, cartella,
                    tc.Allegati.Count(a => !a.Archiviata).ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            }
            else
            {
                // Cartella senza Test noto a questa postazione (eliminato definitivamente o non ancora sincronizzato):
                // la si elenca comunque, contando i file presenti tranne le etichette TestLoom e i file tecnici.
                righe.Add(new[]
                {
                    "", uid.ToString("N"), "", "(Test non trovato)", cartella,
                    ContaFileUtente(dir, uid).ToString(System.Globalization.CultureInfo.InvariantCulture)
                });
            }
        }
        return righe.OrderBy(r => r[0].Length == 0 ? 1 : 0)
            .ThenBy(r => r[0], StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r[1], StringComparer.Ordinal)
            .ToList();
    }

    private static int ContaFileUtente(string dir, Guid uid)
    {
        try
        {
            return Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly)
                .Count(f => !Path.GetFileName(f).Contains(".tmp", StringComparison.OrdinalIgnoreCase) &&
                            !EtichettaAllegatiTestService.EEtichettaDi(f, uid));
        }
        catch { return 0; }
    }

    private static byte[] Codifica(List<string[]> righe)
    {
        var sb = new StringBuilder();
        sb.Append(string.Join(Separatore, Intestazioni.Select(Campo))).Append("\r\n");
        foreach (var r in righe) sb.Append(string.Join(Separatore, r.Select(Campo))).Append("\r\n");
        return new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    }

    /// <summary>Campo CSV: neutralizza le formule (CSV injection in Excel) e applica il quoting RFC 4180.</summary>
    internal static string Campo(string? valore)
    {
        var v = (valore ?? "").Replace("\r", " ").Replace("\n", " ");
        if (v.Length > 0 && "=+-@\t".Contains(v[0])) v = "'" + v;
        return v.IndexOfAny(new[] { Separatore, '"' }) >= 0 ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }
}
