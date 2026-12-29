using System.Text.RegularExpressions;

namespace TestLoom.App.Tests;

/// <summary>Guardia: ogni ComboBox legata a un elenco deve passare al dialog con ricerca oltre soglia
/// (ElencoConRicerca, oppure ComboBox/ListaPickerButton con ListaEntroSogliaConverter), salvo gli elenchi fissi qui sotto.</summary>
public class ElencoConRicercaGuardiaTests
{
    /// <summary>Enum e scelte fisse dell'app: non crescono coi dati dell'utente.</summary>
    private static readonly HashSet<string> ElenchiFissi = new(StringComparer.Ordinal)
    {
        "StatiWorkflow", "SeveritaDisponibili", "PrioritaDisponibili", "Destinatari", "CauseProbabili", "StatiDettaglio",
        "Esiti", "EsitiTecnici", "StatiLavoro", "OpzioniOrigine", "Tipi", "TipiDisponibili", "PassiFiltro", "PassiDtc",
        "ValoriPunteggioConformita", "Ambiti", "Ruoli", "RuoliAnteprimaOnboarding", "OpzioniModoRiepilogo",
        "OpzioniBrowserPolarion", "OpzioniModalitaCondivisione", "StatiNonConformita", "OpzioniFiltroTicketEsta",
        "UnitaDurataDisponibili", "StatiChangeRequest", "StatiDisponibili", "OpzioniFiltroPolarione", "PolarionReportDateDimensions", "OpzioniAmbienteUdt",
    };

    private static readonly Regex TagComboBox = new(@"<ComboBox(?=[\s/>])(?:""[^""]*""|'[^']*'|[^>""'])*>", RegexOptions.Compiled);
    private static readonly Regex Sorgente = new(@"\bItemsSource=""\{(?:Binding|x:Static)\s+([^,}]+(?:\([^)]*\)[^,}]*)*)", RegexOptions.Compiled);

    private static string ViewsDir()
    {
        for (var dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName(dir))
            foreach (var candidata in new[] { Path.Combine(dir, "TestLoom.App", "Views"), Path.Combine(dir, "src", "TestLoom.App", "Views") })
                if (Directory.Exists(candidata)) return candidata;
        throw new DirectoryNotFoundException("Cartella Views non trovata a partire da " + AppContext.BaseDirectory);
    }

    [Fact]
    public void OgniComboBoxSuElencoDiDati_HaLaRicercaOltreSoglia()
    {
        var violazioni = new List<string>();
        var controllate = 0;
        foreach (var file in Directory.GetFiles(ViewsDir(), "*.axaml", SearchOption.AllDirectories))
        {
            // Import UnitLogger: riscritta separatamente.
            if (Path.GetFileName(file).StartsWith("ImportUdtOperazioni", StringComparison.Ordinal)) continue;
            foreach (Match tag in TagComboBox.Matches(File.ReadAllText(file)))
            {
                var sorgente = Sorgente.Match(tag.Value);
                if (!sorgente.Success) continue;
                controllate++;
                if (tag.Value.Contains("ElencoConRicerca.Attivo=\"True\"") || tag.Value.Contains("ListaEntroSogliaConverter")) continue;
                var nome = sorgente.Groups[1].Value.Trim().Split('.')[^1];
                if (!ElenchiFissi.Contains(nome)) violazioni.Add($"{Path.GetFileName(file)}: {nome}");
            }
        }

        Assert.True(controllate > 50, "scansione troppo piccola: " + controllate);
        Assert.True(violazioni.Count == 0,
            "ComboBox su elenchi che possono crescere senza controls:ElencoConRicerca.Attivo=\"True\": " + string.Join("; ", violazioni));
    }
}
