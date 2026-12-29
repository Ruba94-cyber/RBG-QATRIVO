using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Views;

/// <summary>Pannello di correzione manuale dello stato del Report (6.6.1, fase 2): elenco delle combinazioni sottostanti a una cella,
/// ciascuna con esito, propagazione del "!" dalla fonte e rimozione del valore manuale. Motivazione obbligatoria. Solo Master: per gli
/// altri ruoli il pannello e' in sola lettura. Costruito nel codice perche' il pannello dipende dalle righe della cella scelta.</summary>
public sealed class CorreggiStatoWindow : Window
{
    private readonly ReportViewModel _vm;
    private readonly List<(RigaCorrezioneStato Riga, ComboBox Esito, CheckBox? Propaga, CalendarDatePicker DueDate)> _controlli = new();
    private readonly TextBox _nota;
    private readonly TextBlock _messaggio;
    private readonly Button _salva;

    public CorreggiStatoWindow(ReportViewModel vm, string titolo, IReadOnlyList<RigaCorrezioneStato> righe)
    {
        _vm = vm;
        var master = vm.PuoCorreggereStato;
        Title = titolo;
        Width = 660;
        Height = 600;
        MinWidth = 480;
        MinHeight = 400;
        AutomationProperties.SetAutomationId(this, "CorreggiStato_Window");

        var corpo = new StackPanel { Spacing = 10, Margin = new Thickness(18) };
        corpo.Children.Add(new TextBlock { Text = titolo, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
        corpo.Children.Add(new TextBlock { Text = Testo("MatriceCorreggiSottotitolo"), Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        if (!master)
            corpo.Children.Add(new TextBlock { Text = Testo("MatriceCorreggiSoloLettura"), Foreground = Brushes.DarkOrange, TextWrapping = TextWrapping.Wrap });

        if (righe.Any(r => r.AmmetteRilascio))
            corpo.Children.Add(new TextBlock { Text = Testo("MatriceCorreggiRilascioGuida"), Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
        if (righe.Count > 1) corpo.Children.Add(CreaApplicaATutte(master, righe.Any(r => r.AmmetteRilascio)));

        var elenco = new StackPanel { Spacing = 10 };
        for (var i = 0; i < righe.Count; i++)
        {
            var riga = righe[i];
            var blocco = new StackPanel { Spacing = 4 };
            var veicolo = string.IsNullOrEmpty(riga.Veicolo) ? "—" : riga.Veicolo;
            blocco.Children.Add(new TextBlock
            {
                Text = $"{riga.Funzionalita} › {riga.Componente} › {veicolo}  ·  {ReportMatriceService.EtichettaStatoDisponibile(riga.Stato)}",
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            });
            if (riga.ManualeVincente && riga.Decisione is { Rilascio: not null } decisione)
                blocco.Children.Add(new TextBlock
                {
                    Text = string.Format(Testo("MatriceCorreggiAttuale"), ReportMatriceService.CreaTestManuale(decisione).Descrizione),
                    Opacity = 0.75, TextWrapping = TextWrapping.Wrap,
                });
            var comandi = new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 4 };
            var esito = new ComboBox
            {
                Width = 240,
                IsEnabled = master,
                ItemsSource = Scelte(riga.AmmetteRilascio),
                SelectedIndex = 0,
            };
            AutomationProperties.SetAutomationId(esito, $"CorreggiStato_Esito_{i}");
            comandi.Children.Add(esito);
            var dueDate = CreaDueDate(master, $"CorreggiStato_DueDate_{i}");
            dueDate.SelectedDate = riga.Decisione?.DueDate;
            comandi.Children.Add(dueDate);
            CheckBox? propaga = null;
            if (riga.Propagabile && riga.Fonte != null)
            {
                propaga = new CheckBox
                {
                    Content = $"{Testo("MatriceCorreggiPropaga")} — {string.Format(Testo("MatriceCorreggiFonte"), riga.Fonte.VeicoloSorgente, riga.Fonte.EsitoSorgente.Label())}",
                    IsEnabled = master,
                };
                AutomationProperties.SetAutomationId(propaga, $"CorreggiStato_Propaga_{i}");
                comandi.Children.Add(propaga);
            }
            if (riga.ManualeVincente || riga.ManualeSuperato)
            {
                var rimuovi = new Button { Content = Testo("MatriceCorreggiRimuovi"), IsEnabled = master };
                AutomationProperties.SetAutomationId(rimuovi, $"CorreggiStato_Rimuovi_{i}");
                var riga0 = riga;
                rimuovi.Click += (_, _) => RimuoviRiga(riga0);
                comandi.Children.Add(rimuovi);
            }
            blocco.Children.Add(comandi);
            elenco.Children.Add(blocco);
            _controlli.Add((riga, esito, propaga, dueDate));
            esito.SelectionChanged += (_, _) => { dueDate.IsVisible = RilascioScelto(esito) != null; AggiornaSalva(); };
            if (propaga != null) propaga.IsCheckedChanged += (_, _) => AggiornaSalva();
        }
        corpo.Children.Add(new ScrollViewer { Content = elenco, MaxHeight = 360 });

        corpo.Children.Add(new TextBlock { Text = Testo("MatriceCorreggiNota"), FontWeight = FontWeight.SemiBold });
        _nota = new TextBox { AcceptsReturn = true, Height = 70, PlaceholderText = Testo("MatriceCorreggiNota"), IsEnabled = master };
        AutomationProperties.SetAutomationId(_nota, "CorreggiStato_Nota_TextBox");
        _nota.TextChanged += (_, _) => AggiornaSalva();
        corpo.Children.Add(_nota);
        _messaggio = new TextBlock { Foreground = Brushes.IndianRed, TextWrapping = TextWrapping.Wrap };
        corpo.Children.Add(_messaggio);

        _salva = new Button { Content = Testo("MatriceCorreggiSalva"), IsEnabled = false };
        AutomationProperties.SetAutomationId(_salva, "CorreggiStato_Salva_Button");
        _salva.Click += (_, _) => Salva();
        var annulla = new Button { Content = Testo("MatriceCorreggiAnnulla") };
        AutomationProperties.SetAutomationId(annulla, "CorreggiStato_Annulla_Button");
        annulla.Click += (_, _) => Close(false);
        corpo.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { annulla, _salva } });

        Content = new ScrollViewer { Content = corpo };
        AggiornaSalva();
    }

    /// <summary>Le prime voci sono gli esiti (indici 1-3); "Non rilasciato" e "Da eseguire" (4-5) solo dove manca un esito eseguito.</summary>
    private static string[] Scelte(bool conRilascio)
    {
        var esiti = new[] { Testo("MatriceCorreggiInvariato"), Esito.Conforme.Label(), Esito.NonConforme.Label(), Esito.ConformeConDeviazioni.Label() };
        return conRilascio ? [.. esiti, StatoRilascio.NonRilasciato.Label(), StatoRilascio.DaEseguire.Label()] : esiti;
    }

    private static StatoRilascio? RilascioScelto(ComboBox scelta) => scelta.SelectedIndex switch
    {
        4 => StatoRilascio.NonRilasciato,
        5 => StatoRilascio.DaEseguire,
        _ => null,
    };

    private static CalendarDatePicker CreaDueDate(bool master, string automationId)
    {
        var data = new CalendarDatePicker
        {
            Width = 210, IsEnabled = master, IsVisible = false, PlaceholderText = Testo("MatriceCorreggiDueDate"),
            SelectedDateFormat = CalendarDatePickerFormat.Custom, CustomDateFormatString = "dd/MM/yyyy",
        };
        AutomationProperties.SetAutomationId(data, automationId);
        AutomationProperties.SetName(data, Testo("MatriceCorreggiDueDate"));
        return data;
    }

    /// <summary>Stessa scelta (e due date) su tutte le righe in cui e' disponibile: utile per una funzionalita' su piu' veicoli.</summary>
    private Control CreaApplicaATutte(bool master, bool conRilascio)
    {
        var scelta = new ComboBox { Width = 240, IsEnabled = master, ItemsSource = Scelte(conRilascio), SelectedIndex = 0 };
        AutomationProperties.SetAutomationId(scelta, "CorreggiStato_Tutte_Esito");
        var data = CreaDueDate(master, "CorreggiStato_Tutte_DueDate");
        // La data comune riguarda solo le righe che hanno ancora la scelta comune: non annulla le modifiche fatte su una riga.
        void Applica(bool soloData)
        {
            foreach (var c in _controlli)
            {
                if (scelta.SelectedIndex >= c.Esito.ItemCount || (soloData && c.Esito.SelectedIndex != scelta.SelectedIndex)) continue;
                c.Esito.SelectedIndex = scelta.SelectedIndex;
                if (RilascioScelto(scelta) != null) c.DueDate.SelectedDate = data.SelectedDate;
            }
        }
        scelta.SelectionChanged += (_, _) => { data.IsVisible = RilascioScelto(scelta) != null; Applica(soloData: false); };
        data.SelectedDateChanged += (_, _) => Applica(soloData: true);
        return new StackPanel
        {
            Spacing = 4,
            Children =
            {
                new TextBlock { Text = Testo("MatriceCorreggiTutte"), FontWeight = FontWeight.SemiBold },
                new WrapPanel { Orientation = Orientation.Horizontal, ItemSpacing = 8, LineSpacing = 4, Children = { scelta, data } },
            },
        };
    }

    private static string Testo(string chiave) => LocalizationService.Instance.Traduci(chiave);

    /// <summary>Salvataggio abilitato solo con motivazione e almeno una scelta (Master).</summary>
    private void AggiornaSalva()
    {
        var scelta = _controlli.Any(c => c.Esito.SelectedIndex > 0 || c.Propaga?.IsChecked == true);
        _salva.IsEnabled = _vm.PuoCorreggereStato && scelta && !string.IsNullOrWhiteSpace(_nota.Text);
    }

    private void Salva()
    {
        var scelte = new List<CorrezioneRigaStato>();
        foreach (var (riga, esito, propaga, dueDate) in _controlli)
        {
            var propagare = propaga?.IsChecked == true && riga.Fonte != null;
            Esito? manuale = propagare ? null : esito.SelectedIndex switch
            {
                1 => Esito.Conforme,
                2 => Esito.NonConforme,
                3 => Esito.ConformeConDeviazioni,
                _ => null,
            };
            var rilascio = propagare ? null : RilascioScelto(esito);
            if (manuale == null && !propagare && rilascio == null) continue;
            scelte.Add(new CorrezioneRigaStato(riga.Funzionalita, riga.Componente, riga.Veicolo, manuale, propagare, propagare ? riga.Fonte : null,
                rilascio, rilascio != null ? dueDate.SelectedDate : null));
        }
        if (scelte.Count == 0)
        {
            _messaggio.Text = Testo("MatriceCorreggiNessunaScelta");
            return;
        }
        if (!_vm.SalvaCorrezioneStato(scelte, _nota.Text ?? "", out var errore))
        {
            _messaggio.Text = errore ?? "";
            return;
        }
        Close(true);
    }

    private void RimuoviRiga(RigaCorrezioneStato riga)
    {
        if (!_vm.RimuoviInserimentoManuale(new[] { riga }, out var errore))
        {
            _messaggio.Text = errore ?? "";
            return;
        }
        Close(true);
    }
}
