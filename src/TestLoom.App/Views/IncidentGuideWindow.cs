using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using TestLoom.App.Services;

namespace TestLoom.App.Views;

/// <summary>
/// Guida per chi ha causato un salvataggio interrotto: passi chiari, cosa ha gia' fatto TestLoom in automatico, recupero bozza (riusa
/// <see cref="FailedSaveDraftsWindow"/>). "Segna come letta" e' solo locale: nulla viene cancellato dal condiviso.
/// </summary>
public sealed class IncidentGuideWindow : Window
{
    private readonly StorageHealthService _salute;
    private readonly string _root;

    public IncidentGuideWindow() : this(StorageHealthService.Current!, "") { }

    public IncidentGuideWindow(StorageHealthService salute, string root)
    {
        _salute = salute;
        _root = root;
        var loc = LocalizationService.Instance;
        var s = salute.Latest;
        Title = loc.Traduci("IncidenteTitolo");
        Width = 640; Height = 520; MinWidth = 420; MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        AdattamentoDialogo.Registra(this);

        var testo = new SelectableTextBlock { Text = StorageHealthText.IncidentGuide(s), TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        Avalonia.Automation.AutomationProperties.SetAutomationId(testo, "Incidente_Passi_Text");
        // Se serve un Master (stato misto non ripristinato) il banner e' in evidenza, oltre al passo ContactMaster nel testo.
        var serveMaster = s.IncidentNotices.Any(n => n.RequiresMaster);
        var avvisoMaster = new TextBlock
        {
            Text = loc.Traduci("IncidenteRichiedeMaster"), TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            FontWeight = Avalonia.Media.FontWeight.SemiBold, IsVisible = serveMaster, Margin = new Thickness(0, 0, 0, 8)
        };
        Avalonia.Automation.AutomationProperties.SetAutomationId(avvisoMaster, "Incidente_ServeMaster_Text");
        var recupera = new Button { Content = loc.Traduci("IncidenteRecuperaBozzaBtn"), IsEnabled = s.PendingLocalDrafts > 0 };
        Avalonia.Automation.AutomationProperties.SetAutomationId(recupera, "Incidente_RecuperaBozza_Button");
        recupera.Click += async (_, _) =>
        {
            try { await new FailedSaveDraftsWindow(_root).ShowDialog(this); }
            catch (Exception ex) { CrashLogService.Registra("Recupera bozza da guida incidente", ex); }
        };
        var letta = new Button { Content = loc.Traduci("IncidenteSegnaLettaBtn") };
        Avalonia.Automation.AutomationProperties.SetAutomationId(letta, "Incidente_SegnaLetta_Button");
        letta.Click += (_, _) =>
        {
            foreach (var n in _salute.Latest.IncidentNotices) _salute.MarkIncidentRead(n.Id);
            Close();
        };
        var chiudi = new Button { Content = loc.Traduci("Chiudi") };
        chiudi.Click += (_, _) => Close();

        var bottoni = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        bottoni.Children.Add(recupera); bottoni.Children.Add(letta); bottoni.Children.Add(chiudi);
        var dock = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(bottoni, Dock.Bottom);
        bottoni.Margin = new Thickness(0, 12, 0, 0);
        dock.Children.Add(bottoni);
        DockPanel.SetDock(avvisoMaster, Dock.Top);
        dock.Children.Add(avvisoMaster);
        dock.Children.Add(new ScrollViewer { Content = testo });
        Content = dock;
    }
}
