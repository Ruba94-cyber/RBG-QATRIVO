using ClosedXML.Excel;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Export Excel dei requisiti nel formato di interscambio letto dall'import posizionale di RequisitiViewModel
/// (riga 1 intestazioni, dati da riga 2), stesso ordine di colonne dell'import cosi export->import fa round-trip (7.5.0):
/// A Id, B Testo, C "Veicolo-componente Extra" (coppie <see cref="Requisito.VeicoliEcuD4D"/> "Veicolo|componente; Veicolo|componente"),
/// D "Sottoveicoli Extra" (nomi separati da "; "), E "Ticketing" (tutti i collegamenti "PROGETTO/ID" separati da "; ").
/// Le vecchie colonne Banco/Veicolo sono state rimosse dal prodotto.</summary>
public static class RequisitiExcelExportService
{
    public const string NomeFoglio = "Requisiti";
    public const string IntestazioneCoppieD4D = "Veicolo-componente Extra";
    public const string IntestazioneSottoveicoliD4D = "Sottoveicoli Extra";
    public const string IntestazionePolarion = "Ticketing";

    /// <summary>True se la riga di intestazione e' del layout obsoleto: colonna C "Banco" o colonna D "Veicolo" (IT/EN/FR).
    /// Confronto esatto senza maiuscole: "Veicolo-componente Extra" e "Sottoveicoli Extra" non sono "Veicolo" e non fanno scattare il controllo.</summary>
    public static bool FormatoImportObsoleto(IReadOnlyList<string> intestazioni)
    {
        ArgumentNullException.ThrowIfNull(intestazioni);
        static bool Corrisponde(IReadOnlyList<string> h, int indice, params string[] nomi) =>
            indice < h.Count && nomi.Contains((h[indice] ?? "").Trim(), StringComparer.OrdinalIgnoreCase);
        return Corrisponde(intestazioni, 2, "Banco", "Bench", "Banc") || Corrisponde(intestazioni, 3, "Veicolo", "Vehicle", "Véhicule");
    }

    public static void Esporta(IEnumerable<Requisito> requisiti, string percorso)
    {
        using var wb = new XLWorkbook();
        var ws = wb.Worksheets.Add(NomeFoglio);
        ws.Cell(1, 1).Value = "Id";
        ws.Cell(1, 2).Value = "Testo";
        ws.Cell(1, 3).Value = IntestazioneCoppieD4D;
        ws.Cell(1, 4).Value = IntestazioneSottoveicoliD4D;
        ws.Cell(1, 5).Value = IntestazionePolarion;
        var r = 2;
        foreach (var q in requisiti.Where(x => !x.Archiviata))
        {
            ws.Cell(r, 1).SetValue(q.Id);
            ws.Cell(r, 2).SetValue(q.Testo);
            ws.Cell(r, 3).SetValue(q.VeicoliEcuD4DTesto);
            ws.Cell(r, 4).SetValue(q.SottoveicoliD4DTesto);
            ws.Cell(r, 5).SetValue(q.PolarionTesto);
            r++;
        }
        // Solo presentazione: il file si reimporta con le stesse colonne.
        double[] larghezze = { 16, 90, 45, 45, 30 };
        for (var c = 0; c < larghezze.Length; c++) ws.Column(c + 1).Width = larghezze[c];
        ws.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        ws.Columns(2, 5).Style.Alignment.WrapText = true;
        ws.Row(1).Style.Font.Bold = true;
        ws.SheetView.FreezeRows(1);
        wb.SaveAs(percorso);
    }
}
