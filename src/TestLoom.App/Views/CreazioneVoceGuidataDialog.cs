using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TestLoom.App.Services;

namespace TestLoom.App.Views;

/// <summary>
/// Dialog della creazione guidata dall'editor test (feedback 2026-11-27 §4): voci simili con "Usa questa" (nessuna
/// creazione), avviso esplicito "Stai creando una voce nuova", associazioni precompilate dal test con le obbligatorie
/// marcate; "Crea" disabilitato finché mancano le obbligatorie. Annulla / X / Esc = nessuna scrittura (il chiamante
/// riceve Annullato o null). Costruito da codice come gli altri dialog Ticketing/Esporta; AutomationId CreazioneGuidata_*.
/// </summary>
public sealed class CreazioneVoceGuidataDialog : Window
{
    private readonly RichiestaCreazioneGuidata _richiesta;
    private readonly Button _crea;
    private readonly TextBlock _mancanti;
    // Duplicato certo tra i simili: "Crea comunque" richiede una conferma esplicita (spec 2026-11-27 §4, review M3).
    private readonly CheckBox? _confermaDuplicato;

    private CreazioneVoceGuidataDialog(RichiestaCreazioneGuidata richiesta)
    {
        _richiesta = richiesta;
        var loc = LocalizationService.Instance;
        Title = string.Format(loc.Traduci("CreazioneGuidataTitoloFmt"), loc.Traduci("CreazioneGuidataTipo" + richiesta.Tipo));
        Width = 560;
        SizeToContent = SizeToContent.Height;
        CanResize = true;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AutomationProperties.SetAutomationId(this, "CreazioneGuidata_Dialog");
        AdattamentoDialogo.Registra(this);

        var corpo = new StackPanel { Spacing = 12 };

        if (richiesta.Simili.Count > 0)
        {
            corpo.Children.Add(new TextBlock { Text = loc.Traduci("CreazioneGuidataSimiliTitolo"), FontWeight = FontWeight.SemiBold, FontSize = 15 });
            corpo.Children.Add(new TextBlock { Text = loc.Traduci("CreazioneGuidataSimiliIstruzioni"), TextWrapping = TextWrapping.Wrap });
            var elenco = new StackPanel { Spacing = 6 };
            AutomationProperties.SetAutomationId(elenco, "CreazioneGuidata_Simili_List");
            for (var i = 0; i < richiesta.Simili.Count; i++)
            {
                var simile = richiesta.Simili[i];
                var riga = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10 };
                var testo = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                testo.Children.Add(new TextBlock { Text = simile.Nome, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
                if (simile.DuplicatoCerto)
                    testo.Children.Add(new TextBlock { Text = loc.Traduci("CreazioneGuidataDuplicatoCerto"), FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = Brushes.DarkOrange });
                riga.Children.Add(testo);
                var usa = new Button { Content = loc.Traduci("CreazioneGuidataUsaQuesta"), Classes = { simile.DuplicatoCerto ? "Primary" : "Secondary" } };
                AutomationProperties.SetAutomationId(usa, "CreazioneGuidata_UsaQuesta_" + i);
                var nome = simile.Nome;
                usa.Click += (_, _) => Close(EsitoCreazioneGuidata.Usa(nome));
                Grid.SetColumn(usa, 1);
                riga.Children.Add(usa);
                elenco.Children.Add(riga);
            }
            corpo.Children.Add(elenco);
        }

        if (richiesta.Simili.Any(s => s.DuplicatoCerto))
        {
            _confermaDuplicato = new CheckBox { Content = loc.Traduci("CreazioneGuidataConfermaDuplicato") };
            AutomationProperties.SetAutomationId(_confermaDuplicato, "CreazioneGuidata_ConfermaDuplicato_CheckBox");
            _confermaDuplicato.IsCheckedChanged += (_, _) => AggiornaConferma();
            corpo.Children.Add(_confermaDuplicato);
        }

        var avviso = new TextBlock
        {
            Text = string.Format(loc.Traduci("CreazioneGuidataAvvisoNuovaFmt"), richiesta.NomeProposto),
            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold,
        };
        AutomationProperties.SetAutomationId(avviso, "CreazioneGuidata_AvvisoNuova_Text");
        corpo.Children.Add(new Border { Classes = { "Card" }, Padding = new Thickness(12), Child = avviso });

        corpo.Children.Add(new TextBlock { Text = loc.Traduci("CreazioneGuidataAssociazioniTitolo"), FontWeight = FontWeight.SemiBold, FontSize = 15 });
        if (richiesta.Gruppi.Count == 0)
            corpo.Children.Add(new TextBlock { Text = loc.Traduci("CreazioneGuidataNessunaAssociazione"), TextWrapping = TextWrapping.Wrap });
        foreach (var gruppo in richiesta.Gruppi)
        {
            var titolo = gruppo.Obbligatorio ? $"{gruppo.Titolo} ({loc.Traduci("CreazioneGuidataObbligatorio")})" : gruppo.Titolo;
            corpo.Children.Add(new TextBlock { Text = titolo, FontWeight = FontWeight.SemiBold });
            if (gruppo.Regola != RegolaAssociazioni.EsattamenteUna && gruppo.Opzioni.Count > 1)
            {
                var azioni = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                var tutti = new Button { Content = loc.Traduci("SelezionaTuttoBtn"), Classes = { "Secondary" } };
                AutomationProperties.SetAutomationId(tutti, $"CreazioneGuidata_{gruppo.Chiave}_SelezionaTutto");
                tutti.Click += (_, _) => { foreach (var o in gruppo.Opzioni) o.Selezionata = true; };
                var nessuno = new Button { Content = loc.Traduci("DeselezionaTuttoBtn"), Classes = { "Secondary" } };
                AutomationProperties.SetAutomationId(nessuno, $"CreazioneGuidata_{gruppo.Chiave}_DeselezionaTutto");
                nessuno.Click += (_, _) => { foreach (var o in gruppo.Opzioni) o.Selezionata = false; };
                azioni.Children.Add(tutti);
                azioni.Children.Add(nessuno);
                corpo.Children.Add(azioni);
            }
            var caselle = new WrapPanel { ItemSpacing = 14, LineSpacing = 4 };
            for (var i = 0; i < gruppo.Opzioni.Count; i++)
            {
                var opzione = gruppo.Opzioni[i];
                var etichetta = opzione.DaContesto ? $"{opzione.Etichetta} ({loc.Traduci("CreazioneGuidataDaTest")})" : opzione.Etichetta;
                var cb = new CheckBox { Content = etichetta, IsChecked = opzione.Selezionata };
                AutomationProperties.SetAutomationId(cb, $"CreazioneGuidata_{gruppo.Chiave}_{i}");
                cb.IsCheckedChanged += (_, _) => opzione.Selezionata = cb.IsChecked == true;
                opzione.PropertyChanged += (_, _) => { if (cb.IsChecked != opzione.Selezionata) cb.IsChecked = opzione.Selezionata; };
                caselle.Children.Add(cb);
            }
            corpo.Children.Add(Controls.ElencoSpunte.ConRicerca(caselle));
            gruppo.Cambiato += (_, _) => AggiornaConferma();
        }

        _mancanti = new TextBlock { Text = loc.Traduci("CreazioneGuidataObbligatorieMancanti"), Foreground = Brushes.Firebrick, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(_mancanti, "CreazioneGuidata_ObbligatorieMancanti_Text");
        corpo.Children.Add(_mancanti);

        var annulla = new Button { Content = loc.Traduci("AnnullaSemplice"), Classes = { "Secondary" } };
        AutomationProperties.SetAutomationId(annulla, "CreazioneGuidata_Annulla_Button");
        annulla.Click += (_, _) => Close(EsitoCreazioneGuidata.Annullato);
        _crea = new Button
        {
            Content = loc.Traduci(richiesta.Simili.Count > 0 ? "CreazioneGuidataCreaComunque" : "CreazioneGuidataCrea"),
            Classes = { richiesta.Simili.Count > 0 ? "Secondary" : "Primary" },
        };
        AutomationProperties.SetAutomationId(_crea, "CreazioneGuidata_Crea_Button");
        _crea.Click += (_, _) => { if (_richiesta.Confermabile && DuplicatoConfermato) Close(EsitoCreazioneGuidata.CreaNuova); };
        var pulsanti = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, ItemSpacing = 10, LineSpacing = 8 };
        pulsanti.Children.Add(annulla);
        pulsanti.Children.Add(_crea);

        var radice = new DockPanel { Margin = new Thickness(24) };
        DockPanel.SetDock(pulsanti, Dock.Bottom);
        pulsanti.Margin = new Thickness(0, 16, 0, 0);
        radice.Children.Add(pulsanti);
        radice.Children.Add(new ScrollViewer
        {
            MaxHeight = 520, VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled, Content = corpo,
        });
        Content = radice;
        AggiornaConferma();
    }

    private void AggiornaConferma()
    {
        var ok = _richiesta.Confermabile;
        _crea.IsEnabled = ok && DuplicatoConfermato;
        _mancanti.IsVisible = !ok;
    }

    private bool DuplicatoConfermato => _confermaDuplicato is null || _confermaDuplicato.IsChecked == true;

    public static Task<EsitoCreazioneGuidata?> MostraAsync(Window owner, RichiestaCreazioneGuidata richiesta) =>
        new CreazioneVoceGuidataDialog(richiesta).ShowDialog<EsitoCreazioneGuidata?>(owner);
}
