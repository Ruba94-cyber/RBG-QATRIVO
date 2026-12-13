using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using TestLoom.App.Models;
using TestLoom.App.Services;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Views.Controls;

/// <summary>Stessa regola di <see cref="ListaPickerButton"/> (oltre <see cref="ListaOltreSogliaConverter.Soglia"/> voci si
/// sceglie dal dialog con ricerca) applicata a una ComboBox esistente: la tendina non si apre, al suo posto si apre il
/// dialog e la scelta viene scritta sulla ComboBox stessa. Binding, SelectionChanged, AutomationId, segnaposto, stato
/// disabilitato e template di cella restano quelli della ComboBox; il conteggio e' letto al momento dell'apertura,
/// quindi vale anche per le collezioni riempite dopo. Oltre soglia la freccia diventa una lente (Styles.axaml).</summary>
public sealed class ElencoConRicerca
{
    public const string ClasseRicerca = "ConRicerca";

    public static readonly AttachedProperty<bool> AttivoProperty =
        AvaloniaProperty.RegisterAttached<ElencoConRicerca, ComboBox, bool>("Attivo");

    /// <summary>Testo di una voce nel dialog, quando non basta <see cref="TestoPredefinito"/> (es. stringhe tradotte).</summary>
    public static readonly AttachedProperty<IValueConverter?> EtichettaProperty =
        AvaloniaProperty.RegisterAttached<ElencoConRicerca, ComboBox, IValueConverter?>("Etichetta");

    private static readonly AttachedProperty<bool> AperturaInCorsoProperty =
        AvaloniaProperty.RegisterAttached<ElencoConRicerca, ComboBox, bool>("AperturaInCorso");

    static ElencoConRicerca()
    {
        AttivoProperty.Changed.AddClassHandler<ComboBox>((combo, e) =>
        {
            combo.PropertyChanged -= OnComboPropertyChanged;
            if (e.NewValue is true) combo.PropertyChanged += OnComboPropertyChanged;
            AggiornaClasse(combo);
        });
    }

    private ElencoConRicerca() { }

    public static bool GetAttivo(ComboBox combo) => combo.GetValue(AttivoProperty);
    public static void SetAttivo(ComboBox combo, bool valore) => combo.SetValue(AttivoProperty, valore);
    public static IValueConverter? GetEtichetta(ComboBox combo) => combo.GetValue(EtichettaProperty);
    public static void SetEtichetta(ComboBox combo, IValueConverter? valore) => combo.SetValue(EtichettaProperty, valore);

    private static bool OltreSoglia(ComboBox combo) => combo.ItemCount > ListaOltreSogliaConverter.Soglia;

    private static void AggiornaClasse(ComboBox combo) =>
        combo.Classes.Set(ClasseRicerca, GetAttivo(combo) && OltreSoglia(combo));

    private static void OnComboPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (sender is not ComboBox combo) return;
        if (e.Property == ItemsControl.ItemCountProperty) AggiornaClasse(combo);
        // Mouse, tastiera e automazione passano tutti da IsDropDownOpen. Senza dialog registrato resta la tendina.
        else if (e.Property == ComboBox.IsDropDownOpenProperty && combo.IsDropDownOpen && OltreSoglia(combo) &&
                 SelezionaDialogService.Handler != null)
        {
            combo.IsDropDownOpen = false;
            Apri(combo);
        }
    }

    private static async void Apri(ComboBox combo)
    {
        if (combo.GetValue(AperturaInCorsoProperty)) return;
        combo.SetValue(AperturaInCorsoProperty, true);
        try
        {
            var voci = new List<VoceSelezionabile>();
            foreach (var elemento in combo.Items)
            {
                if (elemento == null) continue;
                var testo = Testo(combo, elemento);
                var secondario = elemento is TestCase test ? test.DescrizioneBreve : null;
                voci.Add(new VoceSelezionabile
                {
                    Valore = elemento,
                    TestoPrincipale = testo,
                    TestoSecondario = string.IsNullOrWhiteSpace(secondario) ? null : secondario,
                    TestoRicerca = $"{testo} {secondario}".Trim(),
                });
            }

            var contesto = combo.DataContext;
            var titolo = string.IsNullOrWhiteSpace(combo.PlaceholderText)
                ? LocalizationService.Instance.Traduci("SelezionaElenco")
                : combo.PlaceholderText;
            var scelta = await SelezionaDialogService.Scegli(titolo, voci);

            // Riga riciclata o campo disabilitato mentre il dialog era aperto: la scelta non va applicata altrove.
            if (scelta == null || !ReferenceEquals(contesto, combo.DataContext) || !combo.IsEnabled) return;
            // Elenco ricaricato nel frattempo: stessa voce (per uguaglianza, poi per testo) o niente.
            var attuali = combo.Items.Cast<object?>().Where(x => x != null).ToList();
            var nuovo = attuali.FirstOrDefault(x => Equals(x, scelta.Valore))
                        ?? attuali.FirstOrDefault(x => Testo(combo, x!) == scelta.TestoPrincipale);
            if (nuovo != null) combo.SelectedItem = nuovo;
        }
        catch (Exception)
        {
            // async void: un'eccezione del dialog non deve mai terminare l'app; la selezione resta invariata.
        }
        finally { combo.SetValue(AperturaInCorsoProperty, false); }
    }

    private static string Testo(ComboBox combo, object elemento)
    {
        var testo = GetEtichetta(combo) is { } converter
            ? converter.Convert(elemento, typeof(string), null, CultureInfo.CurrentCulture)?.ToString()
            : TestoPredefinito(elemento);
        return string.IsNullOrWhiteSpace(testo) ? "—" : testo;
    }

    /// <summary>Stesso testo mostrato dall'ItemTemplate della ComboBox per i tipi che ne hanno uno.</summary>
    internal static string? TestoPredefinito(object elemento) => elemento switch
    {
        VistaSalvataFiltri vista => vista.Nome,
        TestCase test => test.Id,
        Componente componente => componente.Nome,
        Esecuzione => EsecuzioneRevLabelConverter.Instance.Convert(elemento, typeof(string), null, CultureInfo.CurrentCulture) as string,
        OperazioneTicketVoce voce => voce.Etichetta,
        DtcRegistroVeicoloFiltro filtro => filtro.Etichetta,
        VoceVistaReport vistaReport => vistaReport.Etichetta,
        _ => elemento.ToString(),
    };
}
