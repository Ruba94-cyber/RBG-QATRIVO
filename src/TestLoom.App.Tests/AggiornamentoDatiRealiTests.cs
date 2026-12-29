using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Tests;

/// <summary>Prova di rilascio senza interfaccia, da lanciare a mano: apre una COPIA usa e getta dei dati (TestLoom_DATI_COPIA), salva alcuni
/// record e genera i report con i servizi reali della versione in cui e' compilata. Usa solo API presenti anche nella 7.9.5, cosi' lo
/// stesso file si esegue nelle due versioni. L'elenco dei record letti finisce in TestLoom_DATI_ESITO, per il confronto fra versioni.</summary>
[Collection("SharedGuardStatics")]
public sealed class AggiornamentoDatiRealiTests
{
    private const string Operatore = "Prova Rilascio";

    [Fact]
    public void ApreSalvaEGeneraReport_SullaCopia()
    {
        var copia = Environment.GetEnvironmentVariable("TestLoom_DATI_COPIA");
        var esito = Environment.GetEnvironmentVariable("TestLoom_DATI_ESITO");
        if (string.IsNullOrWhiteSpace(copia) || string.IsNullOrWhiteSpace(esito)) return;
        Directory.CreateDirectory(esito);
        AttendiSalvataggiInterrotti(copia, esito);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(copia);
        var operatori = state.Master.Operatori.Load();
        if (operatori.All(o => o.Nome != Operatore))
        {
            operatori.Add(TestOperatori.Sigilla(new Operatore { Nome = Operatore, Iniziali = "PR", Ruolo = RuoloOperatore.Master, PinHash = PinService.Hash("4242") }));
            state.Master.Operatori.Save(operatori);
        }
        Assert.True(state.ImpostaOperatore(Operatore, "4242"));
        state.RicaricaTutto();
        Assert.True(state.PuoScrivere, "la versione deve poter scrivere su questi dati");

        // Lettura completa di record e cataloghi, prima di toccare qualcosa.
        var letti = new Dictionary<string, object>
        {
            ["test"] = state.TestCases.GetAll(true), ["nc"] = state.NonConformita.GetAll(), ["cr"] = state.ChangeRequests.GetAll(),
            ["segnalazioni"] = state.Segnalazioni.GetAll(), ["componente"] = state.Master.Componente.Load(), ["veicoli"] = state.Master.Veicoli.Load(),
            ["funzionalita"] = state.Master.Funzionalita.Load(), ["requisiti"] = state.Master.Requisiti.Load(), ["template"] = state.Master.TestTemplate.Load(),
            ["strumenti"] = state.Master.Strumenti.Load(), ["operatori"] = state.Master.Operatori.Load(), ["wu"] = state.Master.RevisioniUdt.Load(),
            ["stati"] = state.Master.StatiFunzionalitaEcuVeicolo.Load(),
        };
        foreach (var (nome, valori) in letti) File.WriteAllText(Path.Combine(esito, nome + ".json"), JsonSerializer.Serialize(valori, JsonIo.Options));

        // Salvataggi reali, senza cambiare il contenuto.
        foreach (var tc in state.TestCases.GetAll().Where(t => t.Esecuzioni.Count > 0).OrderBy(t => t.Id, StringComparer.Ordinal).Take(15).ToList())
            state.TestCases.Save(JsonSerializer.Deserialize<TestCase>(JsonSerializer.Serialize(tc, JsonIo.Options), JsonIo.Options)!, false, tc.RevisioneDati);
        foreach (var nc in state.NonConformita.GetAll().OrderBy(n => n.Id, StringComparer.Ordinal).Take(15).ToList()) state.NonConformita.Save(nc, nc.RevisioneDati);
        foreach (var cr in state.ChangeRequests.GetAll().OrderBy(n => n.Id, StringComparer.Ordinal).Take(10).ToList()) state.ChangeRequests.Save(cr, cr.RevisioneDati);

        // Dato che esiste solo nella 7.10.0: la versione precedente deve conservarlo.
        if (typeof(StatoFunzionalitaEcuVeicolo).GetProperty("Rilascio") is { } rilascio)
        {
            var stati = state.Master.StatiFunzionalitaEcuVeicolo.Load();
            if (stati.All(s => s.Nota != "PROVA-RILASCIO"))
            {
                var nuovo = new StatoFunzionalitaEcuVeicolo
                {
                    Funzionalita = state.Master.Funzionalita.Load().First(f => !f.Archiviata).Nome, Componente = state.Master.Componente.Load().First(e => !e.Archiviata).Nome,
                    Veicolo = state.Master.Veicoli.Load().First(v => !v.Archiviata).Nome, Nota = "PROVA-RILASCIO", Operatore = Operatore, DataDecisione = DateTime.UtcNow,
                };
                rilascio.SetValue(nuovo, Enum.ToObject(Nullable.GetUnderlyingType(rilascio.PropertyType) ?? rilascio.PropertyType, 0));
                typeof(StatoFunzionalitaEcuVeicolo).GetProperty("DueDate")!.SetValue(nuovo, new DateTime(2027, 3, 31));
                stati.Add(nuovo);
                state.Master.StatiFunzionalitaEcuVeicolo.Save(stati);
            }
        }

        File.WriteAllBytes(Path.Combine(esito, "report.xlsx"), ReportService.GeneraExcel(new ReportFilter(), state, Operatore));
        File.WriteAllBytes(Path.Combine(esito, "report.pdf"), PdfReportService.GeneraPdf(new ReportFilter(), state, Operatore));
        foreach (var servizio in new[] { "StatusUdtReportService.GeneraExcel", "DiagnosiDfcReportService.GeneraExcel", "PianoTestReportService.GeneraExcelBanco", "PianoTestReportService.GeneraExcelVeicolo" })
        {
            var parti = servizio.Split('.');
            var metodo = typeof(ReportService).Assembly.GetType("TestLoom.App.Services." + parti[0])?.GetMethod(parti[1]);
            if (metodo == null) continue; // non presente nella 7.9.5
            var argomenti = metodo.GetParameters().Select((p, i) => i switch
            {
                0 => new ReportFilter(), 1 => state, 2 => (object?)Operatore,
                _ => p.HasDefaultValue && p.DefaultValue is not null ? p.DefaultValue : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null,
            }).ToArray();
            File.WriteAllBytes(Path.Combine(esito, servizio + ".xlsx"), (byte[])metodo.Invoke(null, argomenti)!);
        }
    }

    /// <summary>Rigioca la creazione dei Test in ordine di data: per ognuno, cosa avrebbe proposto il suggeritore con i soli Test gia' esistenti.</summary>
    [Fact]
    public void Suggerimenti_RigiocatiSuiTestReali()
    {
        var copia = Environment.GetEnvironmentVariable("TestLoom_DATI_COPIA");
        var esito = Environment.GetEnvironmentVariable("TestLoom_DATI_ESITO");
        if (string.IsNullOrWhiteSpace(copia) || string.IsNullOrWhiteSpace(esito)) return;
        Directory.CreateDirectory(esito);
        var state = TestStateFactory.Create();
        state.InizializzaCartella(copia);
        var tutti = state.TestCases.GetAll().OrderBy(t => t.DataCreazione).ToList();
        var righe = new List<string>();
        for (var i = 0; i < tutti.Count; i++)
        {
            var t = tutti[i];
            var ultima = t.Esecuzioni.LastOrDefault();
            var candidati = DuplicateDetectionService.TrovaCandidatiIterazione(tutti.Take(i).ToList(), t.Componente, t.RequisitoId, t.Funzionalita,
                t.TestTemplateUid, ultima?.BaselineSw ?? "", ultima?.BaselineHw ?? "", t.Id, t.VeicoliEffettivi);
            righe.Add($"{t.Id}\t{string.Join(",", t.Componente.ToList())}\t{string.Join(",", (IEnumerable<string>)t.VeicoliEffettivi)}\t{string.Join(",", (IEnumerable<string>)t.Funzionalita)}\t=>\t" + string.Join(" || ", (IEnumerable<string>)candidati.Select(c =>
                $"{c.TestCase.Id} {(c.Identico ? "IDENTICO" : "aperto")} da eseguire {c.DaEseguire} na {c.NonApplicabili} mancanti {c.FunzionalitaMancanti.Count}")));
        }
        File.WriteAllLines(Path.Combine(esito, "suggerimenti.txt"), righe);
    }

    /// <summary>I dati reali possono contenere segnali di salvataggi interrotti: l'app li scioglie dopo un'osservazione prolungata. Il tempo
    /// e' simulato con gli stessi seam dei test Chaos; i minuti necessari finiscono nell'esito.</summary>
    private static void AttendiSalvataggiInterrotti(string copia, string esito)
    {
        var (osservatore, ora) = (SharedWorkflowTransactionGuard.Osservatore, SharedWorkflowTransactionGuard.OraUtc);
        var clock = new TestMonotonicClock();
        var minuti = 0;
        try
        {
            SharedWorkflowTransactionGuard.Osservatore = clock.CreateTracker();
            SharedWorkflowTransactionGuard.OraUtc = () => DateTime.UtcNow + TimeSpan.FromMinutes(minuti);
            while (true)
            {
                try { SharedWorkflowTransactionGuard.EnsureNoBlockingTransaction(new DataPaths(copia), "prova"); break; }
                catch (IOException) when (minuti < 180) { minuti += 5; clock.Advance(TimeSpan.FromMinutes(5)); }
            }
        }
        finally { SharedWorkflowTransactionGuard.Osservatore = osservatore; SharedWorkflowTransactionGuard.OraUtc = ora; }
        File.WriteAllText(Path.Combine(esito, "minuti-sblocco.txt"), minuti.ToString());
    }
}
