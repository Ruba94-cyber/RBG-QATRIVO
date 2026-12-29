using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using TestLoom.App.Services;

namespace TestLoom.App.Views;

/// <summary>Export guidato: prima il veicolo, poi il salvataggio. Spiega sempre cosa conterra' il file.</summary>
public sealed class ExportVeicoloDialogo
{
    private static string S(string it, string en, string fr) => LocalizationService.Instance.Scegli(it, en, fr);

    private sealed record Voce(string Titolo, string Dettaglio, VeicoloEsportabile? Veicolo);

    public Window Finestra { get; }
    /// <summary>La scelta confermata, oppure null se annullata.</summary>
    public Task<SceltaExportVeicolo?> Risultato => _risultato.Task;

    private readonly TaskCompletionSource<SceltaExportVeicolo?> _risultato = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TipoExportVeicolo _tipo;
    private IReadOnlyList<VeicoloEsportabile> _veicoli;
    private readonly IReadOnlyCollection<string>? _ambientiPagina;
    private readonly TextBox _cerca = new();
    private readonly ListBox _elenco = new() { SelectionMode = SelectionMode.Single };
    private readonly StackPanel _sezioneAmbienti = new() { Spacing = 6, Margin = new Thickness(0, 12, 0, 0) };
    private readonly WrapPanel _ambienti = new() { ItemSpacing = 16, LineSpacing = 4 };
    private readonly CheckBox _filtriPagina = new();
    private readonly TextBlock _riepilogo = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _esporta = new() { MinWidth = 110, IsDefault = true };

    private readonly HashSet<string> _esclusi = new(StringComparer.OrdinalIgnoreCase);
    private bool _associazioneInCorso, _toccati;

    private static bool ConAmbienti => false;

    public static async Task<SceltaExportVeicolo?> Apri(Window owner, TipoExportVeicolo tipo, IReadOnlyList<VeicoloEsportabile> veicoli,
        string? veicoloPagina, IReadOnlyCollection<string>? ambientiPagina, string filtriPagina)
    {
        // Il pulsante sotto il mouse lascerebbe il suo tooltip sopra la finestra modale.
        if (owner.FocusManager?.GetFocusedElement() is Control pulsante) ToolTip.SetIsOpen(pulsante, false);
        var dialogo = new ExportVeicoloDialogo(tipo, veicoli, veicoloPagina, ambientiPagina, filtriPagina);
        await dialogo.Finestra.ShowDialog(owner);
        return await dialogo.Risultato;
    }

    public ExportVeicoloDialogo(TipoExportVeicolo tipo, IReadOnlyList<VeicoloEsportabile> veicoli, string? veicoloPagina,
        IReadOnlyCollection<string>? ambientiPagina, string filtriPagina)
    {
        (_tipo, _veicoli, _ambientiPagina) = (tipo, veicoli, ambientiPagina);
        var (titolo, contenuto) = tipo switch
        {
            TipoExportVeicolo.Banco => (S("Esporta validazione banco", "Export bench validation", "Exporter la validation au banc"),
                S("Copertura requisiti, Test On Bench, guasto Injection, baseline e criteri di completamento. Usa solo i Test a banco.",
                  "Requirement coverage, Test On Bench, guasto Injection, baseline and completion criteria. Uses bench tests only.",
                  "Couverture des exigences, Test On Bench, guasto Injection, baseline et critères d'achèvement. Utilise uniquement les tests au banc.")),
            TipoExportVeicolo.Veicolo => (S("Esporta validazione prodotto", "Export product validation", "Exporter la validation sur produit"),
                S("Copertura requisiti, Test a Prodotto, confronto con il banco, baseline e criteri di completamento. Usa i Test a prodotto e, per il confronto, quelli a banco.",
                  "Requirement coverage, product tests, bench comparison, baseline and completion criteria. Uses product tests and, for the comparison, bench tests.",
                  "Couverture des exigences, tests sur produit, comparaison avec le banc, baseline et critères d'achèvement. Utilise les tests sur produit et, pour la comparaison, ceux au banc.")),
            _ => (S("Esporta pacchetto prodotto", "Export product pack", "Exporter le pack produit"),
                S("Un file .zip con Diagnosi DFC/guasto, validazione banco e validazione prodotto.",
                  "A .zip file with DFC/fault Diagnosis, bench validation and product validation.",
                  "Un fichier .zip avec diagnostic DFC/guasto, validation au banc et validation sur produit."))
        };
        Finestra = new Window
        {
            Title = titolo, Width = 560, Height = 600, MinWidth = 380, MinHeight = 360, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        AutomationProperties.SetAutomationId(Finestra, "ExportVeicolo_Dialogo");

        _cerca.PlaceholderText = S("Cerca un prodotto…", "Search for a product…", "Rechercher un produit…");
        _cerca.IsVisible = veicoli.Count > 6;
        AutomationProperties.SetAutomationId(_cerca, "ExportVeicolo_Cerca");
        AutomationProperties.SetName(_cerca, _cerca.PlaceholderText);
        AutomationProperties.SetAutomationId(_elenco, "ExportVeicolo_Elenco");
        AutomationProperties.SetName(_elenco, S("Prodotto", "Product", "Produit"));
        _elenco.ItemTemplate = new FuncDataTemplate<Voce>((voce, _) => new StackPanel
        {
            Children =
            {
                new TextBlock { Text = voce?.Titolo, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = voce?.Dettaglio, FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap }
            }
        });
        _elenco.ContainerPrepared += (_, e) =>
        {
            if (e.Index >= 0 && e.Index < _elenco.Items.Count && _elenco.Items[e.Index] is Voce v)
                AutomationProperties.SetName(e.Container, $"{v.Titolo}, {v.Dettaglio}");
        };

        _sezioneAmbienti.Children.Add(_ambienti);
        AutomationProperties.SetAutomationId(_sezioneAmbienti, "ExportVeicolo_Ambienti");

        _filtriPagina.IsVisible = filtriPagina.Length > 0;
        _filtriPagina.Margin = new Thickness(0, 12, 0, 0);
        _filtriPagina.Content = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = S("Applica anche i filtri della pagina: ", "Also apply the page filters: ", "Appliquer aussi les filtres de la page : ") + filtriPagina
        };
        AutomationProperties.SetAutomationId(_filtriPagina, "ExportVeicolo_FiltriPagina");
        _filtriPagina.IsCheckedChanged += (_, _) => Aggiorna();

        AutomationProperties.SetAutomationId(_riepilogo, "ExportVeicolo_Riepilogo");
        AutomationProperties.SetLiveSetting(_riepilogo, AutomationLiveSetting.Polite);
        _riepilogo.Margin = new Thickness(0, 12, 0, 0);

        _esporta.Content = S("Esporta…", "Export…", "Exporter…");
        _esporta.Classes.Add("Primary");
        AutomationProperties.SetAutomationId(_esporta, "ExportVeicolo_Esporta");
        _esporta.Click += (_, _) => Conferma();
        var annulla = new Button { Content = LocalizationService.Instance.Traduci("Annulla"), MinWidth = 110, IsCancel = true };
        annulla.Classes.Add("Secondary");
        AutomationProperties.SetAutomationId(annulla, "ExportVeicolo_Annulla");
        annulla.Click += (_, _) => Finestra.Close();

        var alto = new StackPanel
        {
            Spacing = 8, Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                new TextBlock { Text = contenuto, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 },
                new TextBlock { Text = ConAmbienti ? S("1. Prodotto", "1. Product", "1. Produit") : S("Prodotto", "Product", "Produit"), FontWeight = FontWeight.SemiBold },
                _cerca
            }
        };
        var pulsanti = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0), Children = { _esporta, annulla }
        };
        // Ambienti e filtri possono andare a capo su piu' righe: con testo ingrandito scorrono, i pulsanti restano visibili.
        var basso = new StackPanel { Children = { _sezioneAmbienti, _filtriPagina, _riepilogo } };
        var griglia = new Grid { Margin = new Thickness(20), RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto") };
        var scorri = new ScrollViewer { Content = basso, MaxHeight = 260 };
        Grid.SetRow(_elenco, 1);
        Grid.SetRow(scorri, 2);
        Grid.SetRow(pulsanti, 3);
        griglia.Children.Add(alto);
        griglia.Children.Add(_elenco);
        griglia.Children.Add(scorri);
        griglia.Children.Add(pulsanti);
        Finestra.Content = griglia;

        _cerca.TextChanged += (_, _) => Filtra();
        _elenco.SelectionChanged += (_, _) => MostraAmbienti();
        _elenco.DoubleTapped += (_, _) => Conferma();
        Filtra();
        // Parte dal veicolo gia' filtrato nella pagina, oppure dall'unico con Test.
        var conTest = veicoli.Where(v => v.Test > 0).ToList();
        var iniziale = veicoli.FirstOrDefault(v => veicoloPagina != null && (string.Equals(v.Nome, veicoloPagina, StringComparison.OrdinalIgnoreCase)
            || v.NomiReali.Contains(veicoloPagina, StringComparer.OrdinalIgnoreCase))) ?? (conTest.Count == 1 ? conTest[0] : null);
        if (iniziale != null) _elenco.SelectedItem = _elenco.Items.OfType<Voce>().FirstOrDefault(v => v.Veicolo == iniziale);
        MostraAmbienti();
        Finestra.Opened += (_, _) => { if (_cerca.IsVisible) _cerca.Focus(); else _elenco.Focus(); };
        Finestra.Closed += (_, _) => _risultato.TrySetResult(null);
    }

    private static string TestoTest(int n) => n switch
    {
        0 => S("nessun Test", "no tests", "aucun test"),
        1 => S("1 Test", "1 test", "1 test"),
        _ => S($"{n} Test", $"{n} tests", $"{n} tests")
    };

    private static string EtichettaAmbiente(string ambiente) => ambiente == ExportVeicoloCatalogoService.AmbienteNonIndicato
        ? S("ambiente non indicato", "environment not specified", "environnement non indiqué") : ambiente;

    private void Filtra()
    {
        var testo = _cerca.Text?.Trim() ?? "";
        var scelto = (_elenco.SelectedItem as Voce)?.Titolo;
        var voci = _veicoli.Where(v => testo.Length == 0 || v.Nome.Contains(testo, StringComparison.CurrentCultureIgnoreCase))
            .Select(v => new Voce(v.Nome, TestoTest(v.Test) + (ConAmbienti && v.Ambienti.Count > 0
                ? " · " + string.Join(", ", v.Ambienti.Select(a => EtichettaAmbiente(a.Ambiente))) : ""), v)).ToList();
        if (testo.Length == 0 && _veicoli.Count(v => v.Test > 0) > 1)
            voci.Add(new Voce(S("Tutti i prodotti", "All products", "Tous les produits"), S("un solo file, diviso per prodotto", "one file, split by product", "un seul fichier, divisé par produit"), null));
        _elenco.ItemsSource = voci;
        _elenco.SelectedItem = voci.FirstOrDefault(v => v.Titolo == scelto) ?? (testo.Length > 0 && voci.Count == 1 ? voci[0] : null);
    }

    private IReadOnlyList<(string Ambiente, int Test)> AmbientiDi(Voce voce) => voce.Veicolo?.Ambienti
        ?? _veicoli.SelectMany(v => v.Ambienti).GroupBy(a => a.Ambiente, StringComparer.OrdinalIgnoreCase).Select(g => (g.Key, g.Sum(a => a.Test))).ToList();

    private void MostraAmbienti()
    {
        _ambienti.Children.Clear();
        var voce = _elenco.SelectedItem as Voce;
        if (ConAmbienti && voce != null)
        {
            var ambienti = AmbientiDi(voce);
            var daPagina = _ambientiPagina is { Count: > 0 } && ambienti.Any(a => _ambientiPagina.Contains(a.Ambiente, StringComparer.OrdinalIgnoreCase));
            foreach (var (ambiente, test) in ambienti)
            {
                var casella = new CheckBox
                {
                    // Per «Tutti i veicoli» uno stesso Test puo' valere su piu' veicoli: il conteggio non sarebbe leggibile.
                    Content = voce.Veicolo == null ? EtichettaAmbiente(ambiente) : $"{EtichettaAmbiente(ambiente)} ({test})", Tag = ambiente,
                    IsChecked = !_esclusi.Contains(ambiente) && (!daPagina || _toccati || _ambientiPagina!.Contains(ambiente, StringComparer.OrdinalIgnoreCase))
                };
                AutomationProperties.SetAutomationId(casella, $"ExportVeicolo_Ambiente_{ambiente}");
                casella.IsCheckedChanged += (_, _) =>
                {
                    // Le caselle si ricostruiscono quando cambia il veicolo o una licenza: la scelta dell'utente resta.
                    if (!_toccati)
                    {
                        _toccati = true;
                        foreach (var altra in _ambienti.Children.OfType<CheckBox>().Where(a => a.IsChecked != true)) _esclusi.Add((string)altra.Tag!);
                    }
                    if (casella.IsChecked == true) _esclusi.Remove(ambiente); else _esclusi.Add(ambiente);
                    Aggiorna();
                };
                _ambienti.Children.Add(casella);
            }
        }
        _sezioneAmbienti.IsVisible = _ambienti.Children.Count > 0;
        Aggiorna();
    }

    private List<string> AmbientiScelti() => _ambienti.Children.OfType<CheckBox>().Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToList();

    private void Aggiorna()
    {
        var voce = _elenco.SelectedItem as Voce;
        var scelti = AmbientiScelti();
        var senzaAmbiente = _ambienti.Children.Count > 0 && scelti.Count == 0;
        _esporta.IsEnabled = voce != null && !senzaAmbiente && !_associazioneInCorso;
        _riepilogo.Text = voce == null
            ? _elenco.ItemCount == 0 ? S("Nessun prodotto trovato.", "No product found.", "Aucun produit trouvé.")
                : S("Scegli il prodotto da esportare.", "Choose the product to export.", "Choisissez le produit à exporter.")
            : senzaAmbiente ? S("Seleziona almeno un ambiente.", "Select at least one environment.", "Sélectionnez au moins un environnement.")
            : voce.Veicolo is { Test: 0 } ? S("Questo prodotto non ha ancora Test di questo tipo: il file mostrerà solo ciò che manca.",
                "This product has no tests of this type yet: the file will only show what is missing.",
                "Ce produit n'a pas encore de tests de ce type : le fichier n'affichera que ce qui manque.")
            : scelti.Count < _ambienti.Children.Count ? S("Il file userà solo gli ambienti selezionati: non compaiono le funzionalità provate solo negli altri ambienti né quelle non rilasciate senza Test.",
                "The file will only use the selected environments: functions tested only in other environments, and unreleased ones without tests, are left out.",
                "Le fichier n'utilisera que les environnements sélectionnés : les fonctions testées uniquement ailleurs et celles non publiées sans test n'apparaissent pas.")
            : scelti.Count > 1 ? S("Per ogni funzionalità vale l'esito più recente; il dettaglio riporta anche lo stato di ogni ambiente.",
                "Each function shows its latest result; the detail also lists the status in every environment.",
                "Chaque fonction affiche son résultat le plus récent ; le détail indique aussi le statut de chaque environnement.")
            : "";
        _riepilogo.IsVisible = _riepilogo.Text.Length > 0;
    }

    private void Conferma()
    {
        if (!_esporta.IsEnabled || _elenco.SelectedItem is not Voce voce) return;
        var scelti = AmbientiScelti();
        _risultato.TrySetResult(new SceltaExportVeicolo(voce.Veicolo?.Nome, voce.Veicolo?.NomiReali,
            scelti.Count == _ambienti.Children.Count ? null : scelti, _filtriPagina.IsVisible && _filtriPagina.IsChecked == true));
        Finestra.Close();
    }
}
