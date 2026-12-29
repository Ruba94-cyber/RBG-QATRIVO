using System.Text.Json;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.UITests.Infrastructure;
using TestLoom.App.UITests.PageObjects;

namespace TestLoom.App.UITests.Tests;

/// <summary>Prova di rilascio, da eseguire con l'eseguibile pubblicato (TestLoom_EXE_PATH) e quello della versione precedente
/// (TestLoom_EXE_PRECEDENTE): vecchia, nuova e di nuovo vecchia versione sulla stessa cartella sintetica. Nessun file e nessun
/// valore devono sparire, neppure i campi nuovi che la versione precedente non conosce.</summary>
[Collection("TestLoom UI")]
public sealed class AggiornamentoVersioneSenzaPerditaUiTests
{
    [Fact]
    public void VecchiaNuovaVecchia_NessunDatoPerso()
    {
        var precedente = Environment.GetEnvironmentVariable("TestLoom_EXE_PRECEDENTE");
        if (string.IsNullOrWhiteSpace(precedente)) return; // prova di rilascio: serve l'eseguibile gia' distribuito
        var nuova = TestLoomExeLocator.Resolve();
        var originale = Environment.GetEnvironmentVariable("TestLoom_EXE_PATH");
        using var workspace = TestWorkspace.CreateDemoCompleta("Aggiornamento");
        try
        {
            Apri(precedente, workspace);
            var prima = Fotografa(workspace.WorkspaceDir);
            Assert.True(prima.Count > 20, $"file nella cartella: {prima.Count}");

            Apri(nuova, workspace);
            NessunaPerdita(prima, Fotografa(workspace.WorkspaceDir), "dopo l'aggiornamento");

            // Un dato che esiste solo nella versione nuova, scritto con i suoi servizi reali.
            const string motivo = "Prova di aggiornamento: funzionalita' non rilasciata";
            using (var state = new AppState(new AppConfigService(workspace.ConfigPath), runBackgroundMaintenance: false))
            {
                var stati = state.Master.StatiFunzionalitaEcuVeicolo.Load();
                stati.Add(new StatoFunzionalitaEcuVeicolo
                {
                    Funzionalita = state.Master.Funzionalita.Load().First(f => !f.Archiviata).Nome,
                    Componente = state.Master.Componente.Load().First(e => !e.Archiviata).Nome,
                    Veicolo = state.Master.Veicoli.Load().First(v => !v.Archiviata).Nome,
                    Esito = Esito.DaEseguire, Rilascio = StatoRilascio.NonRilasciato, DueDate = new DateTime(2027, 3, 31),
                    Nota = "Prova di aggiornamento", Operatore = "Prova", DataDecisione = DateTime.UtcNow,
                });
                state.Master.StatiFunzionalitaEcuVeicolo.Save(stati);
            }
            var conNovita = Fotografa(workspace.WorkspaceDir);
            Assert.Contains(conNovita.Values, valori => valori.Any(v => v.Contains("NonRilasciato", StringComparison.Ordinal)));

            Apri(precedente, workspace);
            NessunaPerdita(conNovita, Fotografa(workspace.WorkspaceDir), "dopo il ritorno alla versione precedente");
            Apri(nuova, workspace);
            NessunaPerdita(conNovita, Fotografa(workspace.WorkspaceDir), "dopo il secondo aggiornamento");
        }
        finally { Environment.SetEnvironmentVariable("TestLoom_EXE_PATH", originale); }
    }

    private static void Apri(string eseguibile, TestWorkspace workspace)
    {
        Environment.SetEnvironmentVariable("TestLoom_EXE_PATH", eseguibile);
        using var app = TestLoomApplication.Launch(workspace);
        var window = app.WaitForMainWindow(TimeSpan.FromSeconds(90));
        new MainShellPage(window, app).GoToReport();
        Thread.Sleep(4000); // manutenzione in background e scritture differite
    }

    /// <summary>Percorso relativo → insieme dei valori foglia ("percorso JSON = valore").</summary>
    private static Dictionary<string, HashSet<string>> Fotografa(string cartella) =>
        Directory.EnumerateFiles(cartella, "*", SearchOption.AllDirectories)
            .Where(f => !f.EndsWith(".lock", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .ToDictionary(f => Path.GetRelativePath(cartella, f), Valori, StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> Valori(string file)
    {
        var valori = new HashSet<string>(StringComparer.Ordinal);
        if (file.EndsWith(".ndjson", StringComparison.OrdinalIgnoreCase)) // registri solo in aggiunta: ogni riga deve restare
            return File.ReadAllLines(file).Where(r => r.Length > 0).ToHashSet(StringComparer.Ordinal);
        if (!file.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            valori.Add(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file))));
            return valori;
        }
        using var documento = JsonDocument.Parse(File.ReadAllBytes(file));
        Visita(documento.RootElement, "", valori);
        return valori;
    }

    private static void Visita(JsonElement e, string percorso, HashSet<string> valori)
    {
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject()) Visita(p.Value, percorso + "/" + p.Name, valori);
        else if (e.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var x in e.EnumerateArray()) Visita(x, $"{percorso}[{i++}]", valori);
        }
        else valori.Add($"{percorso} = {e.GetRawText()}");
    }

    private static void NessunaPerdita(Dictionary<string, HashSet<string>> prima, Dictionary<string, HashSet<string>> dopo, string quando)
    {
        var persi = prima.Keys.Where(k => !dopo.ContainsKey(k)).Select(k => $"file sparito: {k}")
            .Concat(prima.Where(p => dopo.ContainsKey(p.Key))
                .SelectMany(p => p.Value.Where(v => !dopo[p.Key].Contains(v)).Select(v => $"{p.Key}: {v}")))
            .ToList();
        Console.WriteLine($"{quando}: {prima.Count} file, {prima.Values.Sum(v => v.Count)} valori, mancanti o cambiati {persi.Count}");
        Assert.True(persi.Count == 0, $"{quando}: {persi.Count} valori mancanti o cambiati\n" + string.Join("\n", persi.Take(40)));
    }
}
