using System;
using System.Collections;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using TestLoom.App.Services;

namespace TestLoom.App.Views.Controls;

/// <summary>Pulsante-picker riusabile per le liste oltre <see cref="ListaOltreSogliaConverter.Soglia"/> voci (regola
/// dell'app: fino a 10 voci ComboBox, oltre un pulsante che apre il dialog di ricerca). Va affiancato alla ComboBox
/// con gli stessi binding ItemsSource/SelectedItem, uno visibile entro la soglia e l'altro oltre. Funziona con
/// qualunque tipo di elemento: etichetta e testo di ricerca sono <see cref="object.ToString"/>.</summary>
public class ListaPickerButton : Button
{
    public static readonly StyledProperty<IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<ListaPickerButton, IEnumerable?>(nameof(ItemsSource));

    public static readonly StyledProperty<object?> SelectedItemProperty =
        AvaloniaProperty.Register<ListaPickerButton, object?>(nameof(SelectedItem), defaultBindingMode: BindingMode.TwoWay);

    public static readonly StyledProperty<string?> TitoloProperty =
        AvaloniaProperty.Register<ListaPickerButton, string?>(nameof(Titolo));

    public static readonly StyledProperty<string?> PlaceholderProperty =
        AvaloniaProperty.Register<ListaPickerButton, string?>(nameof(Placeholder));

    static ListaPickerButton()
    {
        SelectedItemProperty.Changed.AddClassHandler<ListaPickerButton>((b, _) => b.AggiornaTesto());
        PlaceholderProperty.Changed.AddClassHandler<ListaPickerButton>((b, _) => b.AggiornaTesto());
    }

    public ListaPickerButton()
    {
        Classes.Add("Field");
        HorizontalAlignment = HorizontalAlignment.Stretch;
        HorizontalContentAlignment = HorizontalAlignment.Left;
        AggiornaTesto();
    }

    // Stesso aspetto del Button standard (il tema cerca lo stile per tipo esatto).
    protected override Type StyleKeyOverride => typeof(Button);

    public IEnumerable? ItemsSource { get => GetValue(ItemsSourceProperty); set => SetValue(ItemsSourceProperty, value); }
    public object? SelectedItem { get => GetValue(SelectedItemProperty); set => SetValue(SelectedItemProperty, value); }
    /// <summary>Titolo del dialog di ricerca (default: "Seleziona dall'elenco...").</summary>
    public string? Titolo { get => GetValue(TitoloProperty); set => SetValue(TitoloProperty, value); }
    /// <summary>Testo mostrato finche' non c'e' una selezione.</summary>
    public string? Placeholder { get => GetValue(PlaceholderProperty); set => SetValue(PlaceholderProperty, value); }

    private void AggiornaTesto()
    {
        var testo = SelectedItem?.ToString();
        Content = string.IsNullOrEmpty(testo) ? Placeholder : testo;
    }

    protected override async void OnClick()
    {
        base.OnClick();
        if (ItemsSource == null) return;

        var voci = new List<VoceSelezionabile>();
        foreach (var item in ItemsSource)
        {
            if (item == null) continue;
            var testo = item.ToString() ?? "";
            voci.Add(new VoceSelezionabile { Valore = item, TestoPrincipale = testo, TestoRicerca = testo });
        }

        var titolo = string.IsNullOrWhiteSpace(Titolo) ? LocalizationService.Instance.Traduci("SelezionaElenco") : Titolo;
        try
        {
            var scelta = await SelezionaDialogService.Scegli(titolo, voci);
            if (scelta != null) SelectedItem = scelta.Valore;
        }
        catch (Exception)
        {
            // async void: un'eccezione del dialog non deve mai terminare l'app; la selezione resta invariata.
        }
    }
}
