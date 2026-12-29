using TestLoom.App.Models;

namespace TestLoom.App.Services;

public enum TipoExportVeicolo { Banco, Veicolo, Pacchetto }

/// <summary>Veicolo proposto dall'export guidato: i nomi reali da filtrare (il banco usa anche "Banco-Test-…"), i Test che entrano nel
/// report.</summary>
public sealed record VeicoloEsportabile(string Nome, IReadOnlyList<string> NomiReali, int Test, IReadOnlyList<(string Ambiente, int Test)> Ambienti);

/// <summary>Scelta confermata. <see cref="Veicoli"/> null = tutti; <see cref="Ambienti"/> null = tutti.</summary>
public sealed record SceltaExportVeicolo(string? NomeVeicolo, IReadOnlyList<string>? Veicoli, IReadOnlyList<string>? Ambienti, bool ApplicaFiltriPagina);

/// <summary>Veicoli e ambienti effettivamente presenti nei Test del report richiesto, con le stesse regole di classificazione dei report.</summary>
public static class ExportVeicoloCatalogoService
{
    /// <summary>Voce usata dai report per le operazioni senza ambiente: selezionabile come gli altri ambienti.</summary>
    public const string AmbienteNonIndicato = "(non indicato)";

    public static IReadOnlyList<VeicoloEsportabile> Carica(AppState state, TipoExportVeicolo tipo, CancellationToken ct = default)
    {
        var templateByUid = Wave4ReportHelpers.MappaTemplatePerUid(state);
        var gruppi = new Dictionary<string, (string Nome, HashSet<string> Reali, HashSet<TestCase> Test)>(StringComparer.OrdinalIgnoreCase);

        (string Nome, HashSet<string> Reali, HashSet<TestCase> Test) Gruppo(string reale)
        {
            // A banco il veicolo e' quello simulato: "Banco-Test-Dalia" e "Dalia" sono la stessa scelta.
            var nome = tipo is TipoExportVeicolo.Banco or TipoExportVeicolo.Pacchetto ? Wave4ReportHelpers.NormalizzaVeicoloBase(reale) : reale;
            if (nome.Length == 0) nome = reale;
            if (!gruppi.TryGetValue(nome, out var g))
                gruppi[nome] = g = (nome, new(StringComparer.OrdinalIgnoreCase), new());
            // Il nome base serve anche se in anagrafica esiste solo il banco: i requisiti Extra citano il veicolo.
            g.Reali.Add(nome);
            g.Reali.Add(reale);
            return g;
        }

        foreach (var v in state.Master.Veicoli.LoadSnapshot())
            if (!v.Archiviata && !string.IsNullOrWhiteSpace(v.Nome)) Gruppo(v.Nome.Trim());

        foreach (var tc in state.TestCases.GetAll())
        {
            ct.ThrowIfCancellationRequested();
            var ambito = UdtAmbienteLicenzaService.ClassificaAmbitoTest(tc, templateByUid);
            var incluso = tipo switch
            {
                TipoExportVeicolo.Banco => ambito == AmbitoTestReport.Banco,
                TipoExportVeicolo.Veicolo => ambito == AmbitoTestReport.Veicolo,
                _ => ambito != AmbitoTestReport.Altro
            };
            if (!incluso) continue;
            foreach (var veicolo in tc.VeicoliEffettivi.Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v.Trim()))
            {
                var g = Gruppo(veicolo);
                g.Test.Add(tc);
            }
        }

        return gruppi.Values
            .OrderBy(g => g.Test.Count == 0).ThenBy(g => g.Nome, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new VeicoloEsportabile(g.Nome, g.Reali.ToList(), g.Test.Count, Array.Empty<(string Ambiente, int Test)>()))
            .ToList();
    }

}
