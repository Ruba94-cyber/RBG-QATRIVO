using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace TestLoom.App.Services;

/// <summary>Dati essenziali del report UDST (report_*.txt, oppure il .udst che e' uno zip che lo contiene). La matricola e' null se il
/// report porta solo punti interrogativi (veicolo non letto). La durata e' l'ultimo valore della colonna "time" in secondi.</summary>
public sealed record UdstReport(string? Titolo, string? SoftwareProject, string? VersioneApp, string? Matricola, string? SparePn,
    string? DatasetId, string? VersioneSwEcu, double? DurataSecondi)
{
    public int? DurataMinuti => DurataSecondi is { } s && s > 0 && s < 60.0 * Models.DurataOperazione.MassimoMinuti
        ? (int?)Math.Max(1, (int)Math.Round(s / 60.0, MidpointRounding.AwayFromZero))
        : null;
}

/// <summary>Lettura in streaming del report UDST: intestazione "//* Chiave: valore" e tabella dei campioni. La riga JSON enorme
/// ("//* {...") e i dati dei grafici non vengono interpretati; il file non viene mai caricato per intero in memoria.</summary>
public static class UdstReportService
{
    private static readonly Regex RegexChiaveValore = new(@"^//\*\s*(?<k>[A-Za-z][A-Za-z .\-]*?):\s*(?<v>.*?)\s*$", RegexOptions.Compiled);
    private static readonly Regex RegexTitolo = new(@"^//\*\s{2,}(?<t>\S.*?)\s*$", RegexOptions.Compiled);
    private static readonly Regex RegexVinVuoto = new(@"^[?\s]*$", RegexOptions.Compiled);

    /// <summary>Tetto ai byte del report dentro uno zip .udst (i report reali sono decine di KB).</summary>
    public const long MassimoByteReport = 64L * 1024 * 1024;

    public static bool EReportUdst(string percorso)
    {
        var nome = Path.GetFileName(percorso);
        return nome.EndsWith(".udst", StringComparison.OrdinalIgnoreCase)
            || (nome.StartsWith("report_", StringComparison.OrdinalIgnoreCase) && nome.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Null se il file non e' un report UDST riconoscibile (nessuna intestazione "//*"). I/O e zip corrotti non lanciano.</summary>
    public static UdstReport? Leggi(string percorso)
    {
        try
        {
            if (percorso.EndsWith(".udst", StringComparison.OrdinalIgnoreCase))
            {
                using var zip = ZipFile.Open(percorso, ZipArchiveMode.Read);
                var voce = zip.Entries.FirstOrDefault(e => e.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
                if (voce == null) return null;
                // Limite sui byte DECOMPRESSI realmente letti (la dimensione dichiarata nell'header non e' affidabile): niente zip bomb.
                if (voce.Length > MassimoByteReport) return null;
                using var s = voce.Open();
                var memoria = new MemoryStream();
                var buffer = new byte[81920];
                int letti;
                while ((letti = s.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (memoria.Length + letti > MassimoByteReport) return null;
                    memoria.Write(buffer, 0, letti);
                }
                memoria.Position = 0;
                return Interpreta(new StreamReader(memoria, detectEncodingFromByteOrderMarks: true));
            }
            using var fs = new FileStream(percorso, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > MassimoByteReport) return null;
            return Interpreta(new StreamReader(fs, detectEncodingFromByteOrderMarks: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    private static UdstReport? Interpreta(StreamReader sr)
    {
        string? titolo = null, progetto = null, versioneApp = null, matricola = null, spare = null, dataset = null, swEcu = null;
        var intestazione = false;
        var inTabella = false;
        var colonnaTime = false;
        double? ultimo = null;
        string? riga;
        while ((riga = sr.ReadLine()) != null)
        {
            if (!inTabella)
            {
                if (riga.StartsWith("//*", StringComparison.Ordinal))
                {
                    intestazione = true;
                    if (riga.Length > 2000 || riga.Contains("{\"")) continue; // blocco JSON: non interpretato
                    var m = RegexChiaveValore.Match(riga);
                    if (m.Success)
                    {
                        var v = m.Groups["v"].Value;
                        switch (m.Groups["k"].Value.Trim().ToLowerInvariant())
                        {
                            case "software project": progetto = NullSeVuoto(v); break;
                            case "sw app version": versioneApp = NullSeVuoto(v); break;
                            case "matricola-code": matricola = RegexVinVuoto.IsMatch(v) ? null : v.Trim(); break;
                            case "spare pn": spare = NullSeVuoto(v); break;
                            case "dataset id": dataset = NullSeVuoto(v); break;
                            case "componente sw version number": swEcu = NullSeVuoto(v); break;
                        }
                    }
                    else if (titolo == null && RegexTitolo.Match(riga) is { Success: true } t && !t.Groups["t"].Value.StartsWith("***")
                             && !t.Groups["t"].Value.StartsWith("Generated by", StringComparison.OrdinalIgnoreCase))
                        titolo = t.Groups["t"].Value;
                    continue;
                }
                if (riga.StartsWith("sampleCount", StringComparison.OrdinalIgnoreCase)) continue;
                if (riga.StartsWith("time\t", StringComparison.OrdinalIgnoreCase) || riga.Equals("time", StringComparison.OrdinalIgnoreCase))
                { inTabella = true; colonnaTime = true; }
                continue;
            }
            if (!colonnaTime || riga.Length == 0) continue;
            var cella = riga.AsSpan();
            var tab = cella.IndexOf('\t');
            if (tab > 0) cella = cella[..tab];
            if (double.TryParse(cella, NumberStyles.Float, CultureInfo.InvariantCulture, out var secondi)) ultimo = secondi;
        }
        if (!intestazione) return null;
        return new UdstReport(titolo, progetto, versioneApp, matricola, spare, dataset, swEcu, ultimo);
    }

    private static string? NullSeVuoto(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
