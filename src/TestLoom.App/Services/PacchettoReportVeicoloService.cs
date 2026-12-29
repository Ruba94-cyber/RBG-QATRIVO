using System.IO.Compression;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Esporta in un unico archivio ZIP i tre report Excel dedicati per veicolo/contesto:
/// Diagnosi DFC/guasto, Piano Test a Banco e Piano Test a Veicolo (con confronto banco).</summary>
public static class PacchettoReportVeicoloService
{
    public static byte[] GeneraZip(
        ReportFilter filtro,
        AppState state,
        string operatoreGenerazione,
        FiltroReportDedicato? filtriExtra = null,
        string? suffissoContesto = null,
        CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        ScriviZip(ms, filtro, state, operatoreGenerazione, filtriExtra, suffissoContesto, ct);
        return ms.ToArray();
    }

    public static void ScriviZip(
        Stream output,
        ReportFilter filtro,
        AppState state,
        string operatoreGenerazione,
        FiltroReportDedicato? filtriExtra = null,
        string? suffissoContesto = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(filtro);
        ArgumentNullException.ThrowIfNull(state);
        ct.ThrowIfCancellationRequested();

        var suffisso = SanitizzaSuffisso(suffissoContesto);
        var ts = DateTime.Now.ToString("yyyyMMdd_HHmm");

        using var letturaMaster = MasterLetturaScope.Apri();
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        AggiungiEntry(zip, $"01_Diagnosi_DFC{suffisso}_{ts}.xlsx",
            ms => DiagnosiDfcReportService.ScriviExcel(ms, filtro, state, operatoreGenerazione,
                filtriExtra?.Gamme, filtriExtra: filtriExtra, ct: ct),
            ct);

        AggiungiEntry(zip, $"02_Piano_Test_Banco{suffisso}_{ts}.xlsx",
            ms => PianoTestReportService.ScriviExcelBanco(ms, filtro, state, operatoreGenerazione,
                filtriExtra?.Gamme, filtriExtra, ct),
            ct);

        AggiungiEntry(zip, $"03_Piano_Test_Veicolo{suffisso}_{ts}.xlsx",
            ms => PianoTestReportService.ScriviExcelVeicolo(ms, filtro, state, operatoreGenerazione,
                filtriExtra?.Gamme, filtriExtra, ct),
            ct);
    }

    private static void AggiungiEntry(ZipArchive zip, string nomeFile, Action<Stream> scriviSeekable, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // ClosedXML richiede uno stream seekable: usiamo un MemoryStream rilasciato subito dopo ogni singolo file.
        using var buffer = new MemoryStream();
        scriviSeekable(buffer);
        ct.ThrowIfCancellationRequested();
        buffer.Position = 0;
        var entry = zip.CreateEntry(nomeFile, CompressionLevel.Optimal);
        using var entryStream = entry.Open();
        buffer.CopyTo(entryStream);
    }

    private static string SanitizzaSuffisso(string? suffissoContesto)
    {
        if (string.IsNullOrWhiteSpace(suffissoContesto)) return "";
        var pulita = suffissoContesto.Trim().TrimEnd('.', ' ');
        if (pulita.Length == 0) return "";
        var invalidi = new HashSet<char>(Path.GetInvalidFileNameChars()) { '\\', '/', ':', '*', '?', '"', '<', '>', '|' };
        var sb = new System.Text.StringBuilder(pulita.Length + 1);
        if (!pulita.StartsWith('_')) sb.Append('_');
        foreach (var ch in pulita)
            sb.Append(char.IsWhiteSpace(ch) || invalidi.Contains(ch) ? '_' : ch);
        return sb.ToString();
    }
}
