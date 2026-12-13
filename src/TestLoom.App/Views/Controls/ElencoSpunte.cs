using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using TestLoom.App.Services;

namespace TestLoom.App.Views.Controls;

/// <summary>Lo schema di <see cref="ElencoConRicerca"/> per i menu a spunte (CheckBox/RadioButton) costruiti dal codice:
/// oltre <see cref="ListaOltreSogliaConverter.Soglia"/> voci compare la casella di ricerca e l'elenco scorre. Le spunte
/// restano quelle del chiamante (stessi eventi e AutomationId): la ricerca le nasconde soltanto.</summary>
public static class ElencoSpunte
{
    public const string AutomationIdRicerca = "ElencoSpunte_Ricerca_TextBox";

    public static Control ConRicerca(Panel pannello) => Costruisci(pannello, () => Voci(pannello), c => Testo((ToggleButton)c));

    /// <summary>Come <see cref="ConRicerca"/>, ma le voci cercate sono i gruppi (Expander) del pannello.</summary>
    public static Control ConRicercaGruppi(Panel pannello) =>
        Costruisci(pannello, () => pannello.Children.OfType<Expander>(), c => ((Expander)c).Header?.ToString() ?? "");

    private static Control Costruisci(Panel pannello, Func<IEnumerable<Control>> voci, Func<Control, string> testoDi)
    {
        if (voci().Count() <= ListaOltreSogliaConverter.Soglia) return pannello;

        var ricerca = new TextBox { PlaceholderText = LocalizationService.Instance.Traduci("CercaPlaceholder") };
        Avalonia.Automation.AutomationProperties.SetAutomationId(ricerca, AutomationIdRicerca);
        ricerca.TextChanged += (_, _) =>
        {
            var testo = (ricerca.Text ?? "").Trim();
            // Riletto a ogni digitazione: alcuni elenchi vengono ricostruiti mentre il menu e' aperto.
            foreach (var voce in voci())
                voce.IsVisible = testo.Length == 0 || testoDi(voce).Contains(testo, StringComparison.CurrentCultureIgnoreCase);
        };
        return new StackPanel
        {
            Spacing = 4, MinWidth = 220,
            Children = { ricerca, new ScrollViewer { Content = pannello, MaxHeight = 320 } },
        };
    }

    private static string Testo(ToggleButton voce) => voce.Content switch
    {
        TextBlock blocco => blocco.Text ?? "",
        var contenuto => contenuto?.ToString() ?? "",
    };

    private static IEnumerable<ToggleButton> Voci(Control radice) => radice switch
    {
        CheckBox or RadioButton => new[] { (ToggleButton)radice },
        Panel p => p.Children.SelectMany(Voci),
        Expander { Content: Control c } => Voci(c),
        ScrollViewer { Content: Control c } => Voci(c),
        _ => Array.Empty<ToggleButton>(),
    };
}
