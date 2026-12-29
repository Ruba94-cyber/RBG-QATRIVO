// Neutral stand-ins for the few types of removed, tool-specific integrations that shared code still names.
// They only keep the shared code compiling; the removed features themselves are not part of this edition.
using System;
using System.Collections.Generic;
using System.Linq;
using TestLoom.App.Models;

namespace TestLoom.App.Services;

public enum ModoLetturaUdt { PerChiave, ChiaveReale, WorkingUnitCombinata, RevisioneWorkingUnit }

public sealed record LetturaUdt(ModoLetturaUdt Modo, string? ChiaveReale = null)
{
    public static readonly LetturaUdt Invariata = new(ModoLetturaUdt.PerChiave);
}

/// <summary>Role of a tool field in the removed integration (stand-in: no role is ever found in this edition).</summary>
public sealed record RuoloCampoUdt(string Canonico);

public static class RisolutoreCampiUdt
{
    public const string NomeStrumento = "UnitLogger";

    public static readonly RuoloCampoUdt WorkingUnit = new("WorkingUnit");
    public static readonly RuoloCampoUdt VersioneWorkingUnit = new("VersioneWorkingUnit");
    public static readonly RuoloCampoUdt WorkingUnitRev = new("WorkingUnitRev");

    public static DefinizioneCampoStrumento? Trova(IEnumerable<DefinizioneCampoStrumento>? campi, RuoloCampoUdt ruolo) => null;

    public static RuoloCampoUdt? RuoloDelNome(string nome) => null;

    public static LetturaUdt LetturaColonna(string chiaveColonna, IEnumerable<DefinizioneCampoStrumento>? campi) => LetturaUdt.Invariata;
}

public static class RevisioneUdtService
{
    // Keys of the instrument fields the scale-test data generators still write; the values are the generic spelling.
    public const string ChiaveCampoNome = "UnitLogger::Pacchetto";
    public const string ChiaveCampoVersione = "UnitLogger::Versione Pacchetto";

    public static string ValoreCombinato(IReadOnlyDictionary<string, string> valori) => "";

    // Legacy single-field compatibility of the removed integration: nothing to convert in this edition.
    public static T CompatibilitaWorkingUnitLegacy<T>(StrumentoDiagnostico strumento, T valori, object? ambito, bool applica) => valori;

    public static (string? Nome, string? Versione) NomeERevisione(IReadOnlyDictionary<string, string> valori) => (null, null);

    public static ScritturaCampoUdt? ScritturaRimozioneLegacy(object? destinazione) => null;

    public static void RimuoviChiaveLegacy(Dictionary<string, string> valori) { }

    public static bool EChiaveCampoSeparato(string chiave) => false;

    public static bool EChiaveCampoUnico(string chiave) => false;

    public static string VersioneDelValoreCombinato(string valore) => "";

    public static IReadOnlyList<(string WorkingUnitRev, string Firma)> WuDaDecidere(IEnumerable<RevisioneUdt> revisioni, IEnumerable<TestCase> test) =>
        Array.Empty<(string WorkingUnitRev, string Firma)>();

    public static void Sincronizza(MasterDataRepository<RevisioneUdt> repo, TestCase testCase, string operatore) { }
}

public static class UdtLogImportService
{
    // The log import itself is not part of this edition; these two helpers are plain text utilities that shared code uses.
    public static string NormalizzaPerConfronto(string s)
    {
        // Same result as s.ToUpperInvariant().Where(char.IsLetterOrDigit), without LINQ (called for every entry).
        var upper = s.ToUpperInvariant();
        var result = new System.Text.StringBuilder(upper.Length);
        foreach (var c in upper)
            if (char.IsLetterOrDigit(c)) result.Append(c);
        return result.ToString();
    }

    public static List<TCoppia> CoppieDoppioni<TCoppia>(IEnumerable<string> valori, Func<string, string> chiave,
        Func<string, string, TCoppia> crea)
    {
        var gruppi = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ordineGruppi = new List<string>();
        foreach (var valore in valori)
        {
            var k = chiave(valore);
            if (!gruppi.TryGetValue(k, out var voci))
            {
                voci = new List<string>(1);
                gruppi.Add(k, voci);
                ordineGruppi.Add(k);
            }
            voci.Add(valore);
        }
        var coppie = new List<TCoppia>();
        foreach (var k in ordineGruppi)
        {
            var voci = gruppi[k];
            for (var i = 0; i < voci.Count; i++)
                for (var j = i + 1; j < voci.Count; j++)
                    if (!voci[i].Equals(voci[j], StringComparison.Ordinal)) coppie.Add(crea(voci[i], voci[j]));
        }
        return coppie;
    }

    public static string? TrovaOpzioneSimile(string testo, IEnumerable<string> opzioni)
    {
        var normTesto = NormalizzaPerConfronto(testo);
        if (normTesto.Length == 0) return null;
        foreach (var opzione in opzioni)
        {
            var normOpzione = NormalizzaPerConfronto(opzione);
            if (normOpzione.Length == 0) continue;
            if (normOpzione.Contains(normTesto) || normTesto.Contains(normOpzione)) return opzione;
        }
        return null;
    }
}

/// <summary>Outcome of a catalogue migration of the removed integration (stand-in: nothing to migrate).</summary>
public sealed record RisultatoMigrazioneRimossa(string Esito, bool MarcatorePendente);

public static class UdtWorkingUnitMigrationService
{
    public const string IdCampiWuSeparatiV1 = "removed-integration-fields-v1";
    public const string IdRiferimentiCampiWuV1 = "removed-integration-references-v1";

    public static RisultatoMigrazioneRimossa Esegui(object paths, object strumenti, object locks, string operatore) => new("NonApplicabile", false);

    public static RisultatoMigrazioneRimossa EseguiRiferimenti(object paths, object strumenti, object template, object operatori, object locks, string operatore) => new("NonApplicabile", false);

    public static bool RiprovaMarcatore(object paths, string id) => true;
}

/// <summary>Scope of a test for the ready-made reports.</summary>
public enum AmbitoTestReport { Banco, Veicolo, Altro }

/// <summary>Bench or vehicle scope of a test. The removed integration had a scope of its own: no test ever has it in this edition.</summary>
public static class UdtAmbienteLicenzaService
{
    public static bool EUdtTest(TestCase tc, IReadOnlyDictionary<Guid, TestTemplate>? templateByUid = null) => false;

    public static AmbitoTestReport ClassificaAmbitoTest(TestCase tc, IReadOnlyDictionary<Guid, TestTemplate>? templateByUid = null)
    {
        static bool Has(string text, params string[] words) => words.Any(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
        static bool Is(string text, params string[] names) => names.Any(n => text.Trim().Equals(n, StringComparison.OrdinalIgnoreCase));
        var template = templateByUid != null && templateByUid.TryGetValue(tc.TestTemplateUid, out var found) ? found.Nome : "";
        var tools = tc.StrumentiUsati.Where(s => s != null).ToList();
        // The vehicle comes first: a vehicle test may also list the bench tools.
        if (Has(template, "veicolo", "vehicle", "prodotto", "product") || tools.Any(s => Has(s, "breakout", "break-out"))) return AmbitoTestReport.Veicolo;
        if (Has(template, "banco", "bench") || tools.Any(s => Is(s, "ValidationTool", "CaptureTool", DtcOperazioneRegole.StrumentoDtcInjection))
            || tc.VeicoliEffettivi.Any(v => v.StartsWith("Banco", StringComparison.OrdinalIgnoreCase))) return AmbitoTestReport.Banco;
        return AmbitoTestReport.Altro;
    }
}
