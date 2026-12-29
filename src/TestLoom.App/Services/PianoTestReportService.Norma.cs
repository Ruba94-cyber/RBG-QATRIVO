using ClosedXML.Excel;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

/// <summary>Parti dei piani di test a banco e a veicolo: Legenda, requisiti non ancora testati, baseline di
/// test di ogni esecuzione e criteri di completamento della campagna (capitoli 5-8).</summary>
public static partial class PianoTestReportService
{
    /// <summary>Requisiti della campagna: totale, codici senza un esito registrato e Non Conformi per cui manca la segnalazione.</summary>
    private sealed record EsitoCopertura(int Totale, IReadOnlyList<string> SenzaEsito, IReadOnlyList<string> NonConformiSenzaNc);

    private sealed record RigaBaseline(string TestId, IReadOnlyList<string> Mancanti);

    /// <summary>Esito nei termini del piano. "Accettato con Deviazione" richiede l'accordo del committente: lo ricorda la Legenda.</summary>
    internal static string EsitoNorma(Esito esito) => esito switch
    {
        Esito.Conforme => "Conforme",
        Esito.ConformeConDeviazioni => "Accettato con Deviazione",
        Esito.NonConforme => "Non Conforme",
        Esito.NonApplicabile or Esito.NonEseguitoNA => "Non applicabile",
        _ => "Non Testato"
    };

    private static void ScriviLegendaNorma(XLWorkbook wb, bool banco, string sottotitolo)
    {
        var ws = wb.Worksheets.Add("Legenda");
        Wave4ReportHelpers.StileTitolo(ws, banco ? "Validazione a Banco — Report" : "Validazione a Veicolo — Report", sottotitolo, 2);
        var riga = 4;
        void Sezione(string titolo, params (string Voce, string Testo)[] voci)
        {
            Wave4ReportHelpers.StileIntestazioneRiga(ws, riga++, new[] { titolo, "Significato" });
            foreach (var (voce, testo) in voci)
            {
                ws.Cell(riga, 1).Value = voce;
                ws.Cell(riga, 1).Style.Font.SetBold();
                ws.Cell(riga, 2).Value = testo;
                riga++;
            }
            riga++;
        }
        Sezione("Documento",
            ("Procedura", banco ? "Piano di Gestione Test a Banco" : "Piano di Gestione Test a Veicolo"),
            ("Documento gemello", banco ? "Piano di Gestione Test a Veicolo" : "Piano di Gestione Test a Banco"),
            ("Ambito", banco ? "Test su banco componente con ValidationTool e CaptureTool."
                : "Test su veicolo con ValidationTool, CaptureTool e break-out box."));
        if (banco)
            Sezione("Foglio",
                ("Copertura Requisiti (Banco)", "Requisiti con esito, riferimento al test e segnalazione. Quelli mai provati compaiono come «Non Testato»."),
                ("Test On Bench", "Step 1: comando e risposta sui servizi ODX, eseguiti con ValidationTool."),
                ("Guasto Injection", "Step 2: iniezione dei guasti con CaptureTool."));
        else
            Sezione("Foglio",
                ("Copertura Requisiti (Veicolo)", "Requisiti con esito, riferimento al test e segnalazione. Quelli mai provati compaiono come «Non Testato»."),
                ("Test a Veicolo", "Azioni sul veicolo: PIN, segnali, risultato atteso e reazione osservata."),
                ("Confronto con Banco", "Casi del banco da confermare a veicolo e confronto degli esiti: le discrepanze vanno investigate prima della chiusura."));
        Sezione("Altri fogli",
            ("Baseline di test", "HW/SW del componente, versioni degli strumenti, ODX/CDD, DBC, interfaccia e configurazione di ogni test. I dati non compilati sono elencati."),
            ("Criteri di completamento", "Verifica dei criteri del capitolo 8 del piano."),
            ("Riepilogo Management", "Conteggi e percentuali."),
            ("Anomalie (NC)", "Segnalazioni collegate ai test."));
        Sezione("Esito",
            ("Conforme", "Il comportamento osservato rispetta il requisito."),
            ("Non Conforme", "Il comportamento osservato non rispetta il requisito: va aperta una segnalazione."),
            ("Accettato con Deviazione", "In TestLoom è «Conforme con deviazioni». Va concordato con il committente."),
            ("Non Testato", "Il requisito non è ancora stato verificato in questa campagna."),
            ("Non applicabile", "La prova non si applica al componente o al veicolo."));
        Sezione("Nota",
            ("Baseline di test", "TestLoom legge HW, SW e matricola dalla revisione del Test. Gli altri dati arrivano dai campi degli strumenti: per compilarli, aggiungi nella pagina «Strumenti» (Master) i campi "
                + "«Versione» (a ValidationTool e a CaptureTool), «ODX/CDD», «File DBC», «Interfaccia hardware»" + (banco ? " e «Configurazione banco»." : " e «Configurazione veicolo».")),
            ("Requisiti documentali", "I requisiti verificati solo per revisione documentale non sono distinti nel catalogo di TestLoom: se presenti, compaiono come «Non Testato»."));
        ws.Column(1).Width = 34;
        ws.Column(2).Width = 110;
        ws.Column(2).Style.Alignment.WrapText = true;
        ws.Columns(1, 2).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
    }

    /// <summary>Un requisito Extra riguarda solo i suoi veicoli ed componente; gli altri valgono per tutti.</summary>
    private static bool RequisitoNellaSelezione(Requisito requisito, FiltroRighe righe)
    {
        if (requisito.VeicoliEcuD4D is { Count: > 0 } coppie) return coppie.Any(c => righe.Veicolo(c.Veicolo) && righe.Componente(c.Componente));
        var veicoli = RequisitoApplicabilita.SottoveicoliDi(requisito);
        return veicoli.Count == 0 || veicoli.Any(v => righe.Veicolo(v));
    }

    private static List<RigaBaseline> ScriviBaseline(XLWorkbook wb, IReadOnlyList<TestCase> tests, FiltroRighe righe, bool banco, CancellationToken ct)
    {
        var writer = new ExcelExportTableWriter(wb, "Baseline di test", new[]
        {
            "ID Test", "REV", "Data", "Componente", banco ? "Veicolo / Banco" : "Veicolo", "Matricola", "Baseline HW", "Baseline SW", "Versione ValidationTool", "Versione CaptureTool",
            "ODX/CDD", "DBC", "Interfaccia hardware", banco ? "Configurazione banco" : "Configurazione veicolo", "Dati mancanti"
        });
        var risultato = new List<RigaBaseline>();
        foreach (var tc in tests.OrderBy(t => t.Id, StringComparer.OrdinalIgnoreCase))
        {
            ct.ThrowIfCancellationRequested();
            var esec = tc.RevisioniNeiReport().LastOrDefault();
            if (esec == null) continue;
            var valori = esec.CondizioniEffettive.SelectMany(c => c.ValoriStrumenti).Concat(esec.ValoriStrumenti).Concat(tc.ValoriStrumentiTest)
                .Where(v => !string.IsNullOrWhiteSpace(v.Value)).ToList();
            string Cerca(string? strumento, params string[] parole) => string.Join(", ", valori.Where(v =>
                {
                    var parti = v.Key.Split("::", 2);
                    return (strumento == null || parti.Length == 2 && parti[0].Contains(strumento, StringComparison.OrdinalIgnoreCase))
                        && parole.Any(p => parti[^1].Contains(p, StringComparison.OrdinalIgnoreCase));
                })
                .Select(v => v.Value!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
            bool Usa(string strumento) => tc.StrumentiUsati.Concat(esec.CondizioniEffettive.Select(c => c.Strumento ?? ""))
                .Any(s => s.Contains(strumento, StringComparison.OrdinalIgnoreCase));

            var validationtool = Cerca("ValidationTool", "versione");
            var capturetool = Cerca("CaptureTool", "versione");
            var odx = Cerca(null, "odx", "cdd");
            var dbc = Cerca(null, "dbc");
            var interfaccia = Cerca(null, "interfaccia", "vci");
            var configurazione = Cerca(null, banco ? "configurazione banco" : "configurazione veicolo");
            var mancanti = new List<string>();
            void Serve(string valore, string nome) { if (string.IsNullOrWhiteSpace(valore)) mancanti.Add(nome); }
            Serve(esec.BaselineHw, "HW");
            Serve(esec.BaselineSw, "SW");
            if (Usa("ValidationTool")) Serve(validationtool, "Versione ValidationTool");
            if (Usa("CaptureTool")) { Serve(capturetool, "Versione CaptureTool"); Serve(dbc, "DBC"); }
            Serve(odx, "ODX/CDD");
            Serve(interfaccia, "Interfaccia hardware");
            if (banco) Serve(configurazione, "Configurazione banco"); else Serve(esec.Matricola, "Matricola");
            risultato.Add(new RigaBaseline(tc.Id, mancanti));
            writer.AggiungiRiga(tc.Id, new object?[]
            {
                tc.Id, esec.Iterazione, esec.Data == default ? null : esec.Data, string.Join(", ", tc.Componente.Where(righe.Componente)), string.Join(", ", tc.VeicoliEffettivi.Where(v => righe.Veicolo(v))),
                esec.Matricola, esec.BaselineHw, esec.BaselineSw, validationtool, capturetool, odx, dbc, interfaccia, configurazione, string.Join(", ", mancanti)
            });
        }
        writer.Completa();
        return risultato;
    }

    private static void ScriviCriteri(XLWorkbook wb, bool banco, EsitoCopertura copertura, IReadOnlyList<RigaBaseline> baseline,
        IReadOnlyList<NonConformita> ncs, IReadOnlyList<VocePiano> voci, IReadOnlyList<RigaConfronto> confronti, bool filtriAttivi, string sottotitolo)
    {
        var ws = wb.Worksheets.Add("Criteri di completamento");
        Wave4ReportHelpers.StileTitolo(ws, "Criteri di completamento della campagna (capitolo 8 del piano)", sottotitolo, 4);
        if (filtriAttivi)
        {
            ws.Cell(3, 1).Value = "Con i filtri attivi il report contiene solo una parte della campagna: nessun criterio può risultare soddisfatto. Esporta senza filtri per la chiusura.";
            ws.Cell(3, 1).Style.Font.SetBold().Font.FontColor = XLColor.DarkRed;
        }
        Wave4ReportHelpers.StileIntestazioneRiga(ws, 4, new[] { "Criterio", "Stato", "Valore", "Da completare" });
        var riga = 5;
        void Criterio(string testo, bool? soddisfatto, string valore, IEnumerable<string> dettagli, string? neutro = null)
        {
            if (filtriAttivi && soddisfatto == true) (soddisfatto, neutro) = (null, "Non valutabile con filtri");
            var voci = dettagli.Where(d => !string.IsNullOrWhiteSpace(d)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ws.Cell(riga, 1).Value = testo;
            var stato = ws.Cell(riga, 2);
            stato.Value = soddisfatto switch { true => "Soddisfatto", false => "Non soddisfatto", null => neutro ?? "Nessun dato" };
            stato.Style.Fill.BackgroundColor = soddisfatto switch { true => Wave4ReportHelpers.ColOk, false => Wave4ReportHelpers.ColNok, null => Wave4ReportHelpers.ColNt };
            stato.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws.Cell(riga, 3).Value = Wave4ReportHelpers.TestoSicuro(valore);
            // I fogli di dettaglio hanno l'elenco intero: qui bastano i primi, con il totale dichiarato.
            const int massimo = 40;
            ws.Cell(riga, 4).Value = Wave4ReportHelpers.TestoSicuro(string.Join(", ", voci.Take(massimo)) + (voci.Count > massimo ? $" … e altri {voci.Count - massimo}" : ""));
            riga++;
        }

        var registrati = copertura.Totale - copertura.SenzaEsito.Count;
        Criterio(banco ? "100% dei requisiti applicabili a banco con esito registrato" : "100% dei requisiti applicabili a veicolo con esito registrato",
            copertura.Totale == 0 ? null : copertura.SenzaEsito.Count == 0,
            $"{registrati} su {copertura.Totale}" + (copertura.Totale == 0 ? "" : $" ({Wave4ReportHelpers.Percentuale(registrati, copertura.Totale):0.0}%)"), copertura.SenzaEsito);

        // Il piano veicolo considera le sole NC bloccanti; quello a banco tutte.
        var aperte = ncs.Where(n => n.Stato == StatoNonConformita.Aperta
            && (banco || n.Priorita >= PrioritaOperativa.Major || n.Severita >= SeveritaAnomalia.High)).ToList();
        static List<string> Carenze(NonConformita n)
        {
            var c = new List<string>();
            if (Wave4ReportHelpers.TicketDiNc(n).Length == 0) c.Add("segnalazione");
            if (string.IsNullOrWhiteSpace(n.Azione)) c.Add("piano di azione");
            if (string.IsNullOrWhiteSpace(n.Owner)) c.Add("owner");
            if (n.Scadenza == null) c.Add("data");
            return c;
        }
        var incomplete = aperte.Select(n => (n.Id, Mancano: Carenze(n))).Where(n => n.Mancano.Count > 0).ToList();
        Criterio(banco ? "0 non conformità aperte senza segnalazione formale e piano di azione con owner e data"
                : "0 non conformità bloccanti aperte (priorità Major/Critical o severità alta) senza segnalazione formale e piano di azione con owner e data",
            baseline.Count == 0 && aperte.Count == 0 ? null : incomplete.Count == 0 && copertura.NonConformiSenzaNc.Count == 0,
            $"{incomplete.Count} su {aperte.Count} aperte" + (copertura.NonConformiSenzaNc.Count > 0 ? $"; {copertura.NonConformiSenzaNc.Count} requisiti Non Conformi senza NC" : ""),
            copertura.NonConformiSenzaNc.Select(r => $"{r} (Non Conforme senza NC)").Concat(incomplete.Select(n => $"{n.Id} (manca: {string.Join(", ", n.Mancano)})")));

        var senzaBaseline = baseline.Where(b => b.Mancanti.Count > 0).Select(b => b.TestId).ToList();
        Criterio("Baseline di test documentata per ogni esecuzione", baseline.Count == 0 ? null : senzaBaseline.Count == 0,
            $"{baseline.Count - senzaBaseline.Count} su {baseline.Count} test completi", senzaBaseline);

        if (banco)
        {
            var aperti = voci.Where(v => !v.Op.NonRichiesta && EsitoNorma(v.Op.Cond.Esito) is "Non Testato" or "Non applicabile").Select(v => v.Tc.Id).ToList();
            Criterio("Casi non conclusivi o non riproducibili a banco tracciati nel «Confronto con Banco» del report a veicolo", voci.Count > 0 && aperti.Count == 0 ? true : null,
                $"{aperti.Count} operazioni da riprendere a veicolo", aperti, voci.Count == 0 ? null : "Da verificare nel report a veicolo");
        }
        else
        {
            var daChiudere = confronti.Where(c => c.StatoConfronto is "Solo Banco" or "Da completare").ToList();
            Criterio("Tutti i casi del «Confronto con Banco» chiusi con un esito", confronti.Count == 0 ? null : daChiudere.Count == 0,
                $"{confronti.Count - daChiudere.Count} su {confronti.Count} chiusi", daChiudere.Select(c => $"{c.Componente} / {c.Elemento}"));
            var discrepanze = confronti.Where(c => c.StatoConfronto.StartsWith("Discrepanza", StringComparison.OrdinalIgnoreCase)).ToList();
            Criterio("Discrepanze tra banco e veicolo investigate e chiuse", confronti.Count == 0 ? null : discrepanze.Count == 0,
                $"{discrepanze.Count} discrepanze", discrepanze.Select(c => $"{c.Componente} / {c.Elemento}"));
        }
        ws.Column(1).Width = 62;
        ws.Column(2).Width = 18;
        ws.Column(3).Width = 32;
        ws.Column(4).Width = 90;
        ws.Columns(1, 4).Style.Alignment.WrapText = true;
        ws.Columns(1, 4).Style.Alignment.Vertical = XLAlignmentVerticalValues.Top;
        ws.SheetView.FreezeRows(4);
    }
}
