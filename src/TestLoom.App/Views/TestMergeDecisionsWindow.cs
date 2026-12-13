using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TestLoom.App.Models;
using TestLoom.App.Services;

namespace TestLoom.App.Views;

/// <summary>
/// Risoluzione semplificata di un conflitto fra due copie di un Test. Se l'unione delle REV e' automatica non chiede nulla:
/// mostra una frase di riepilogo e una conferma. Se restano decisioni (campi di testata diversi, REV non ordinabili) mostra SOLO
/// quelle, una riga per campo con i due valori affiancati, autore e data, scelta con un clic e preselezione del valore piu'
/// recente. "Conferma" si abilita solo a scelte complete. Il valore non scelto va comunque nel recovery-bin (fatto dal servizio
/// di risoluzione) ed e' elencato nella cronologia del Test.
/// </summary>
public sealed class TestMergeDecisionsWindow : Window
{
    private readonly IReadOnlyList<DecisioneManuale> _decisioni;
    private readonly RecordMergeChoices _scelte = new();
    private readonly Button _conferma = new();
    private readonly TextBlock _stato = new() { TextWrapping = TextWrapping.Wrap };

    public MergeUiResult? Esito { get; private set; }
    private IReadOnlyDictionary<Guid, SceltaOperazione>? _scelteUnione;

    private static string T(string it, string en, string fr) => LocalizationService.Instance.Scegli(it, en, fr);

    public TestMergeDecisionsWindow(MergeUiRequest richiesta)
    {
        var _plan = richiesta.Plan;
        _decisioni = _plan.DecisioniManuali;
        Title = T("Conflitto fra copie del Test", "Test copies conflict", "Conflit entre copies du Test") + " · " + richiesta.Titolo;
        Width = 900; Height = 600; MinWidth = 640; MinHeight = 420; MaxWidth = 1024; MaxHeight = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "TestMerge_Window");
        AdattamentoDialogo.Registra(this);

        var decisioni = _plan.DecisioniManuali;
        var corpo = new StackPanel { Spacing = 10 };
        corpo.Children.Add(new TextBlock { Text = richiesta.Titolo, FontWeight = FontWeight.Bold, FontSize = 18 });

        var riepilogo = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = 15 };
        AutomationProperties.SetAutomationId(riepilogo, "TestMerge_Riepilogo");
        if (_plan.RevisioniUnite is { } unite)
            riepilogo.Text = string.Format(T("Unite {0} REV da 2 copie, nessun dato scartato.",
                "{0} REV merged from 2 copies, no data discarded.", "{0} REV fusionnées à partir de 2 copies, aucune donnée écartée."), unite.Revisioni.Count);
        else if (decisioni.Count == 0)
            riepilogo.Text = T("Le due copie non hanno differenze da decidere.", "The two copies have nothing to decide.", "Les deux copies n'ont rien à décider.");
        if (!string.IsNullOrEmpty(riepilogo.Text)) corpo.Children.Add(riepilogo);

        if (decisioni.Count > 0)
        {
            corpo.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold,
                Text = decisioni.Count == 1
                    ? T("Resta 1 decisione: scegli quale valore tenere.", "1 decision left: choose which value to keep.", "1 décision restante : choisissez la valeur à conserver.")
                    : string.Format(T("Restano {0} decisioni: per ciascuna scegli quale valore tenere.", "{0} decisions left: for each one choose which value to keep.",
                        "{0} décisions restantes : pour chacune, choisissez la valeur à conserver."), decisioni.Count)
            });
            if (_plan.RevisioniUnite == null && !string.IsNullOrWhiteSpace(_plan.Nota))
                corpo.Children.Add(new TextBlock { Text = _plan.Nota, TextWrapping = TextWrapping.Wrap, Opacity = 0.8 });
            foreach (var d in decisioni) corpo.Children.Add(RigaDecisione(d));
        }
        corpo.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Opacity = 0.7, FontSize = 12,
            Text = T("Nulla viene cancellato: le versioni originali e i valori non scelti restano nel cestino di recupero e nella cronologia del Test.",
                "Nothing is deleted: the original versions and the values not chosen stay in the recovery bin and in the Test history.",
                "Rien n'est supprimé : les versions d'origine et les valeurs non retenues restent dans la corbeille de récupération et l'historique du Test.")
        });

        var intera = new Button { Content = T("Scegli la versione intera…", "Choose a whole version…", "Choisir une version entière…"), Classes = { "Secondary" } };
        AutomationProperties.SetAutomationId(intera, "TestMerge_VersioneIntera_Button");
        intera.Click += (_, _) => { Esito = new MergeUiResult(MergeUiEsito.VersioneIntera, null); Close(Esito); };
        var annulla = new Button { Content = T("Annulla", "Cancel", "Annuler"), Classes = { "Secondary" } };
        AutomationProperties.SetAutomationId(annulla, "TestMerge_Annulla_Button");
        annulla.Click += (_, _) => { Esito = new MergeUiResult(MergeUiEsito.Annulla, null); Close(Esito); };
        _conferma.Content = T("Conferma e salva", "Confirm and save", "Confirmer et enregistrer");
        _conferma.Classes.Add("Primary");
        AutomationProperties.SetAutomationId(_conferma, "TestMerge_Conferma_Button");
        _conferma.Click += (_, _) => { Esito = new MergeUiResult(MergeUiEsito.Unisci, _scelte); Close(Esito); };

        var piede = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 10, 0, 0) };
        piede.Children.Add(intera);
        Grid.SetColumn(_stato, 1); _stato.VerticalAlignment = VerticalAlignment.Center; piede.Children.Add(_stato);
        Grid.SetColumn(annulla, 2); piede.Children.Add(annulla);
        Grid.SetColumn(_conferma, 3); piede.Children.Add(_conferma);
        AutomationProperties.SetAutomationId(_stato, "TestMerge_Stato");

        var radice = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(piede, Dock.Bottom);
        radice.Children.Add(piede);
        radice.Children.Add(new ScrollViewer { Content = corpo, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = radice;

        Closing += (_, _) => Esito ??= new MergeUiResult(MergeUiEsito.Annulla, null);
        Aggiorna();
    }

    /// <summary>Unione di due revisioni concorrenti: elenca cosa si aggiunge e chiede solo le operazioni con risultati diversi
    /// (preselezionata la piu' recente). Nessuna operazione viene scartata dallo storico.</summary>
    public TestMergeDecisionsWindow(UnioneRevisioniRequest richiesta)
    {
        var piano = richiesta.Piano;
        var (prima, ultima) = (piano.Precedente, piano.Corrente);
        string Rev(Esecuzione e) => $"REV {e.Iterazione} · {e.Operatore} · {e.Data:dd/MM/yyyy HH:mm}";
        Title = T("Unione revisioni concorrenti", "Merge concurrent revisions", "Fusion de révisions concurrentes") + " · " + richiesta.TestId;
        Width = 900; Height = 600; MinWidth = 640; MinHeight = 420; MaxWidth = 1024; MaxHeight = 700;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "UnioneRev_Window");
        AdattamentoDialogo.Registra(this);

        var corpo = new StackPanel { Spacing = 10 };
        corpo.Children.Add(new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, FontSize = 15,
            Text = string.Format(T("Verrà creata una nuova revisione con le operazioni di {0} e di {1}. Le due revisioni restano nello storico.",
                "A new revision will be created with the operations of {0} and {1}. Both revisions stay in the history.",
                "Une nouvelle révision sera créée avec les opérations de {0} et {1}. Les deux révisions restent dans l'historique."), Rev(prima), Rev(ultima))
        });
        var aggiunte = piano.Righe.Where(r => r.Precedente != null &&
            (r.Tipo == TipoRigaUnione.SoloPrecedente || (r.Tipo == TipoRigaUnione.Automatica && r.Predefinita == SceltaOperazione.Precedente))).ToList();
        if (aggiunte.Count > 0)
            corpo.Children.Add(new TextBlock
            {
                TextWrapping = TextWrapping.Wrap,
                Text = string.Format(T("Operazioni riportate da {0}:", "Operations brought over from {0}:", "Opérations reprises de {0} :"), Rev(prima)) +
                       string.Concat(aggiunte.Select(r => "\n• " + Nome(prima, r.Precedente!) + " — " + r.Precedente!.Esito.Label()))
            });
        foreach (var (etichetta, a, b) in new[] { ("Matricola", prima.Matricola, ultima.Matricola), ("Baseline SW", prima.BaselineSw, ultima.BaselineSw), ("Baseline HW", prima.BaselineHw, ultima.BaselineHw) })
            if (!string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b) && a != b)
                corpo.Children.Add(new TextBlock
                {
                    TextWrapping = TextWrapping.Wrap,
                    Text = string.Format(T("Attenzione: {0} diverso ({1} / {2}); nella nuova revisione resta {2}.",
                        "Warning: different {0} ({1} / {2}); the new revision keeps {2}.",
                        "Attention : {0} différent ({1} / {2}) ; la nouvelle révision conserve {2}."), etichetta, a, b)
                });

        var decisioni = new List<DecisioneManuale>();
        foreach (var r in piano.Righe.Where(r => r.Tipo == TipoRigaUnione.DaScegliere))
        {
            var d = new DecisioneManuale(r.Chiave.ToString("N"), Nome(ultima, r.Corrente!), Valori(r.Precedente!), Valori(r.Corrente!),
                prima.Operatore, r.Precedente!.DataEsecuzione ?? prima.Data, ultima.Operatore, r.Corrente!.DataEsecuzione ?? ultima.Data);
            decisioni.Add(d);
        }
        _decisioni = decisioni;
        foreach (var d in decisioni)
        {
            var riga = piano.Righe.First(r => r.Chiave.ToString("N") == d.Campo);
            corpo.Children.Add(RigaDecisione(d, "REV " + prima.Iterazione, "REV " + ultima.Iterazione, riga.PuoTenereEntrambe,
                riga.Predefinita == SceltaOperazione.Precedente ? RecordFieldChoice.Mia : RecordFieldChoice.Loro));
        }

        var annulla = new Button { Content = T("Annulla", "Cancel", "Annuler"), Classes = { "Secondary" } };
        AutomationProperties.SetAutomationId(annulla, "UnioneRev_Annulla_Button");
        annulla.Click += (_, _) => Close(null);
        _conferma.Content = T("Conferma e salva", "Confirm and save", "Confirmer et enregistrer");
        _conferma.Classes.Add("Primary");
        AutomationProperties.SetAutomationId(_conferma, "UnioneRev_Conferma_Button");
        _conferma.Click += (_, _) =>
        {
            _scelteUnione = _scelte.Scelte.ToDictionary(x => Guid.ParseExact(x.Key, "N"), x => x.Value switch
            {
                RecordFieldChoice.Mia => SceltaOperazione.Precedente,
                RecordFieldChoice.Loro => SceltaOperazione.Corrente,
                _ => SceltaOperazione.Entrambe
            });
            Close(_scelteUnione);
        };
        var piede = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), ColumnSpacing = 10, Margin = new Thickness(0, 10, 0, 0) };
        _stato.VerticalAlignment = VerticalAlignment.Center; piede.Children.Add(_stato);
        Grid.SetColumn(annulla, 1); piede.Children.Add(annulla);
        Grid.SetColumn(_conferma, 2); piede.Children.Add(_conferma);

        var radice = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(piede, Dock.Bottom);
        radice.Children.Add(piede);
        radice.Children.Add(new ScrollViewer { Content = corpo, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Content = radice;
        Aggiorna();

        static string Nome(Esecuzione e, Condizione c) =>
            EvidenzaOperazione.EtichettaOperazione(c, e.Condizioni.IndexOf(c)) + (c.Componente.Count > 0 ? " · " + c.Componente : "");
        static string Valori(Condizione c) => string.Join("\n", new[] { c.Esito.Label(), c.Nota, c.MotivazioneNonApplicabile, c.DescrizioneDeviazione, c.DescrizioneProblema }
            .Concat(c.ValoriStrumenti.Where(kv => kv.Key.Contains("::") && !string.IsNullOrWhiteSpace(kv.Value))
                .Select(kv => kv.Key[(kv.Key.IndexOf("::", StringComparison.Ordinal) + 2)..] + ": " + kv.Value))
            .Where(x => !string.IsNullOrWhiteSpace(x)));
    }

    public static Task<IReadOnlyDictionary<Guid, SceltaOperazione>?> MostraAsync(Window owner, UnioneRevisioniRequest richiesta) =>
        new TestMergeDecisionsWindow(richiesta).ShowDialog<IReadOnlyDictionary<Guid, SceltaOperazione>?>(owner);

    private Control RigaDecisione(DecisioneManuale d, string? titoloMia = null, string? titoloAltra = null, bool entrambe = false,
        RecordFieldChoice? predefinita = null)
    {
        var id = "TestMerge_Decisione_" + d.Campo;
        var gruppo = "dec_" + d.Campo;
        RadioButton Lato(string titolo, string valore, string autore, DateTime? data, RecordFieldChoice scelta, string suffisso)
        {
            var pannello = new StackPanel { Spacing = 2 };
            pannello.Children.Add(new TextBlock { Text = titolo, FontWeight = FontWeight.SemiBold });
            pannello.Children.Add(new ScrollViewer
            {
                MaxHeight = 140, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                Content = new TextBlock { Text = string.IsNullOrWhiteSpace(valore) ? T("(vuoto)", "(empty)", "(vide)") : valore, TextWrapping = TextWrapping.Wrap }
            });
            var chi = string.IsNullOrWhiteSpace(autore) ? T("autore non registrato", "author not recorded", "auteur non enregistré") : autore;
            pannello.Children.Add(new TextBlock
            {
                Opacity = 0.7, FontSize = 12,
                Text = chi + (data.HasValue ? " · " + data.Value.ToString("dd/MM/yyyy HH:mm") : "")
            });
            var rb = new RadioButton { Content = pannello, GroupName = gruppo, Margin = new Thickness(0, 0, 8, 0) };
            AutomationProperties.SetAutomationId(rb, id + suffisso);
            rb.IsCheckedChanged += (_, _) =>
            {
                if (rb.IsChecked != true) return;
                _scelte.Scelte[d.Campo] = scelta;
                Aggiorna();
            };
            return rb;
        }
        var mia = Lato(titoloMia ?? T("Questa copia", "This copy", "Cette copie"), d.ValoreCopiaMia, d.AutoreCopiaMia, d.DataCopiaMia, RecordFieldChoice.Mia, "_Mia");
        var altra = Lato(titoloAltra ?? T("Altra copia", "Other copy", "Autre copie"), d.ValoreAltraCopia, d.AutoreAltraCopia, d.DataAltraCopia, RecordFieldChoice.Loro, "_Altra");

        var griglia = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 12 };
        griglia.Children.Add(mia);
        Grid.SetColumn(altra, 1); griglia.Children.Add(altra);
        var pannelloRiga = new StackPanel { Spacing = 6 };
        pannelloRiga.Children.Add(new TextBlock { Text = d.Etichetta, FontWeight = FontWeight.SemiBold });
        pannelloRiga.Children.Add(griglia);
        if (entrambe)
        {
            var tutte = new RadioButton
            {
                GroupName = gruppo,
                Content = T("Sono operazioni diverse: tienile entrambe", "They are different operations: keep both", "Ce sont des opérations différentes : garder les deux")
            };
            AutomationProperties.SetAutomationId(tutte, id + "_Entrambe");
            tutte.IsCheckedChanged += (_, _) =>
            {
                if (tutte.IsChecked != true) return;
                _scelte.Scelte[d.Campo] = RecordFieldChoice.Manuale;
                Aggiorna();
            };
            pannelloRiga.Children.Add(tutte);
        }
        var scheda = new Border { Child = pannelloRiga, Padding = new Thickness(12) };
        scheda.Classes.Add("Card");

        // Preselezione: il valore piu' recente (se le date sono note e diverse); altrimenti la scelta resta esplicita.
        if (predefinita.HasValue)
            (predefinita == RecordFieldChoice.Mia ? mia : altra).IsChecked = true;
        else if (d.DataCopiaMia.HasValue && d.DataAltraCopia.HasValue && d.DataCopiaMia != d.DataAltraCopia)
            (d.DataAltraCopia > d.DataCopiaMia ? altra : mia).IsChecked = true;
        else if (d.DataCopiaMia.HasValue != d.DataAltraCopia.HasValue)
            (d.DataAltraCopia.HasValue ? altra : mia).IsChecked = true;
        return scheda;
    }

    private void Aggiorna()
    {
        var mancanti = _decisioni.Count(d => !_scelte.Scelte.ContainsKey(d.Campo));
        _conferma.IsEnabled = mancanti == 0;
        _stato.Text = mancanti == 0
            ? T("Tutto deciso.", "All decided.", "Tout est décidé.")
            : string.Format(T("Decisioni mancanti: {0}.", "Decisions missing: {0}.", "Décisions manquantes : {0}."), mancanti);
    }

    public static async Task<MergeUiResult> MostraAsync(Window owner, MergeUiRequest richiesta)
    {
        var w = new TestMergeDecisionsWindow(richiesta);
        var esito = await w.ShowDialog<MergeUiResult?>(owner);
        return esito ?? w.Esito ?? new MergeUiResult(MergeUiEsito.Annulla, null);
    }
}
