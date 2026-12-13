using TestLoom.App.Models;

namespace TestLoom.App.ViewModels;

/// <summary>
/// Divide i campi di uno strumento con un determinato Ambito tra quelli diretti (Gruppo vuoto, sempre
/// visibili) e quelli raggruppati (stesso Gruppo, dietro un pannello a tendina collassato con quel titolo).
/// Estratta da TestCaseEditorViewModel.SpaccaPerGruppo (feedback utente 2026-09-18: la stessa logica di
/// rendering dei campi va condivisa fra Test e Segnalazione di rete — "il più simile possibile
/// all'inserimento presente nei test") così i due editor non hanno due implementazioni che possono divergere
/// nel tempo. Pura: non dipende da AppState, solo dai default già risolti dal chiamante.
/// </summary>
public static class CampoStrumentoValoreLayout
{
    public static (List<CampoStrumentoValore> Diretti, List<GruppoCampiStrumento> Gruppi) SpaccaPerGruppo(
        IEnumerable<StrumentoDiagnostico> strumenti, Dictionary<string, string> valori, TipoAmbitoCampo ambito,
        IReadOnlyDictionary<string, string>? defaultsOperatore, bool materializzaDefault = true)
    {
        var diretti = new List<CampoStrumentoValore>();
        var gruppi = new Dictionary<string, GruppoCampiStrumento>();
        foreach (var strumento in strumenti)
        {
            // Test legacy (7.5.1): valore "Pacchetto + rev." ricavato nei campi separati. In modifica (materializzaDefault) il
            // dizionario viene aggiornato e il prossimo salvataggio lo persiste; in lettura si legge da una copia, mai scritta.
            var valoriStrumento = Services.RevisioneUdtService.CompatibilitaWorkingUnitLegacy(strumento, valori, ambito, applica: materializzaDefault);
            var (defWu, defVersioneWu) = CampiWorkingUnitSeparati(strumento);
            // OrderBy(Ordine) (revisione F1 .ai/artifacts/review_riordino.json): rende Ordine autoritativo
            // anche per il form REALE del Test/Segnalazione di rete, non solo per l'editor e l'anteprima —
            // stabile a parità di Ordine (dati esistenti, tutti a 0 finché nessuno riordina esplicitamente),
            // quindi nessun cambio visibile finché un utente non usa i pulsanti ▲/▼.
            foreach (var def in strumento.Campi.OrderBy(d => d.Ordine).Where(d => d.Ambito == ambito))
            {
                var chiave = $"{strumento.Nome}::{def.Nome}";
                var mioDefault = defaultsOperatore != null && defaultsOperatore.TryGetValue(chiave, out var v) ? v : null;
                var campo = new CampoStrumentoValore(valoriStrumento, strumento.Nome, def, mioDefault, materializzaDefault)
                {
                    RimuoviLegacyWorkingUnitAllaModifica = ReferenceEquals(def, defWu) || ReferenceEquals(def, defVersioneWu),
                };
                if (string.IsNullOrWhiteSpace(def.Gruppo)) { diretti.Add(campo); continue; }
                if (!gruppi.TryGetValue(def.Gruppo, out var gruppo))
                    gruppi[def.Gruppo] = gruppo = new GruppoCampiStrumento { Nome = def.Gruppo };
                gruppo.Campi.Add(campo);
            }
        }
        return (diretti, gruppi.Values.ToList());
    }

    /// <summary>Campi separati "Pacchetto"/"Versione Pacchetto" di uno strumento UnitLogger gia' migrato (senza campo unico): la loro
    /// modifica sostituisce un eventuale valore legacy del campo unico. Null per gli altri strumenti.</summary>
    private static (DefinizioneCampoStrumento? Nome, DefinizioneCampoStrumento? Versione) CampiWorkingUnitSeparati(StrumentoDiagnostico strumento)
    {
        if (!string.Equals(strumento.Nome, Services.RisolutoreCampiUdt.NomeStrumento, StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (Services.RisolutoreCampiUdt.Trova(strumento.Campi, Services.RisolutoreCampiUdt.WorkingUnitRev) != null) return (null, null);
        return (Services.RisolutoreCampiUdt.Trova(strumento.Campi, Services.RisolutoreCampiUdt.WorkingUnit),
            Services.RisolutoreCampiUdt.Trova(strumento.Campi, Services.RisolutoreCampiUdt.VersioneWorkingUnit));
    }
}
