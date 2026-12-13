using CommunityToolkit.Mvvm.ComponentModel;

namespace TestLoom.App.Services;

/// <summary>Tipi di voce di catalogo creabili dall'editor test con creazione guidata (feedback 2026-11-27 §4; 2026-11-30 B2:
/// OpzioneUdt = opzione Lista del catalogo UnitLogger aggiunta dall'import log, Guasto = guasto manuale fuori dall'elenco dei requisiti).</summary>
public enum TipoVoceCatalogo { Veicolo, Componente, Funzionalita, Strumento, OpzioneUdt, Guasto }

/// <summary>Quante opzioni di un gruppo di associazioni servono per confermare la creazione.</summary>
public enum RegolaAssociazioni
{
    /// <summary>Facoltative: anche nessuna.</summary>
    Facoltative,
    /// <summary>Almeno una (es. Funzionalità: almeno un componente oppure "Tutti i componenti").</summary>
    AlmenoUna,
    /// <summary>Esattamente una, scelta esclusiva (es. Veicolo: la Gamma).</summary>
    EsattamenteUna,
}

/// <summary>Una casella del dialog: un valore (nome componente/veicolo/gamma) da associare alla voce nuova.</summary>
public sealed partial class OpzioneAssociazione : ObservableObject
{
    public string Valore { get; init; } = "";
    public string Etichetta { get; init; } = "";
    /// <summary>Opzione che esclude le altre del gruppo (es. "Tutti i componenti").</summary>
    public bool Esclusiva { get; init; }
    /// <summary>Precompilata perché già scelta nel test (solo informativo nel dialog).</summary>
    public bool DaContesto { get; init; }
    [ObservableProperty] private bool selezionata;
}

/// <summary>Gruppo di associazioni (componente, Veicoli, Gamma...) con la sua regola di obbligatorietà. Mantiene da sé le
/// esclusività (EsattamenteUna, opzioni Esclusive) quando una casella cambia.</summary>
public sealed class GruppoAssociazioni
{
    public const string ValoreTutteLeEcu = "*";

    public string Chiave { get; }
    public string Titolo { get; }
    public RegolaAssociazioni Regola { get; }
    public IReadOnlyList<OpzioneAssociazione> Opzioni { get; }
    private bool _riallineando;

    public event EventHandler? Cambiato;

    public GruppoAssociazioni(string chiave, string titolo, RegolaAssociazioni regola, IReadOnlyList<OpzioneAssociazione> opzioni)
    {
        Chiave = chiave; Titolo = titolo; Regola = regola; Opzioni = opzioni;
        foreach (var o in opzioni)
            o.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(OpzioneAssociazione.Selezionata)) return;
                Riallinea(o);
                Cambiato?.Invoke(this, EventArgs.Empty);
            };
    }

    public bool Obbligatorio => Regola != RegolaAssociazioni.Facoltative;

    public bool Soddisfatto => Regola switch
    {
        RegolaAssociazioni.AlmenoUna => Opzioni.Any(o => o.Selezionata),
        RegolaAssociazioni.EsattamenteUna => Opzioni.Count(o => o.Selezionata) == 1,
        _ => true,
    };

    public IReadOnlyList<string> ValoriSelezionati => Opzioni.Where(o => o.Selezionata).Select(o => o.Valore).ToList();

    private void Riallinea(OpzioneAssociazione cambiata)
    {
        if (_riallineando || !cambiata.Selezionata) return;
        _riallineando = true;
        try
        {
            foreach (var altra in Opzioni)
            {
                if (ReferenceEquals(altra, cambiata) || !altra.Selezionata) continue;
                if (Regola == RegolaAssociazioni.EsattamenteUna || cambiata.Esclusiva || altra.Esclusiva) altra.Selezionata = false;
            }
        }
        finally { _riallineando = false; }
    }
}

/// <summary>Cosa il dialog deve mostrare: nome proposto, voci simili, associazioni precompilate dal test.</summary>
public sealed class RichiestaCreazioneGuidata
{
    public TipoVoceCatalogo Tipo { get; init; }
    public string NomeProposto { get; init; } = "";
    /// <summary>Id del test da cui parte la creazione (vuoto per un test non ancora salvato).</summary>
    public string IdTest { get; init; } = "";
    public IReadOnlyList<VoceSimile> Simili { get; init; } = Array.Empty<VoceSimile>();
    public IReadOnlyList<GruppoAssociazioni> Gruppi { get; init; } = Array.Empty<GruppoAssociazioni>();

    /// <summary>"Crea comunque nuova" abilitato solo con tutte le associazioni obbligatorie scelte.</summary>
    public bool Confermabile => Gruppi.All(g => g.Soddisfatto);

    public GruppoAssociazioni? Gruppo(string chiave) => Gruppi.FirstOrDefault(g => g.Chiave == chiave);
}

public enum AzioneCreazioneGuidata { Annulla, UsaEsistente, CreaNuova }

/// <summary>Scelta dell'utente. Per CreaNuova le associazioni sono quelle selezionate nella richiesta stessa.</summary>
public sealed record EsitoCreazioneGuidata(AzioneCreazioneGuidata Azione, string? NomeEsistente = null)
{
    public static EsitoCreazioneGuidata Annullato { get; } = new(AzioneCreazioneGuidata.Annulla);
    public static EsitoCreazioneGuidata CreaNuova { get; } = new(AzioneCreazioneGuidata.CreaNuova);
    public static EsitoCreazioneGuidata Usa(string nome) => new(AzioneCreazioneGuidata.UsaEsistente, nome);
}

/// <summary>Ponte ViewModel -> dialog di creazione guidata, stesso pattern di <see cref="SelezionaDialogService"/>: la
/// MainWindow registra la finestra reale all'avvio. Null (test, nessuna UI) = flusso storico senza dialog.</summary>
public static class CreazioneGuidataDialogService
{
    /// <summary>Restituisce null se il dialog è stato chiuso senza scelta (equivale ad Annulla).</summary>
    public static Func<RichiestaCreazioneGuidata, Task<EsitoCreazioneGuidata?>>? Handler { get; set; }
}
