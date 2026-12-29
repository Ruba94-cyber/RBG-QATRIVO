using System.Collections;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using TestLoom.App.Models;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Services;

/// <summary>Una tabella che si ricarica con le stesse righe (salvataggio, aggiornamento, ritorno dall'editor) resta dov'era: stessa riga in alto e,
/// dove la selezione vive solo nella tabella, stesse righe selezionate. Con righe diverse (filtro, ordinamento, altra pagina) riparte dall'alto
/// senza la selezione della prima riga che DataGrid fa da sola e che nella Lista Test faceva comparire le azioni di massa non richieste.</summary>
public static class GrigliaStabile
{
    public static readonly AttachedProperty<bool> AttivaProperty = AvaloniaProperty.RegisterAttached<DataGrid, bool>("Attiva", typeof(GrigliaStabile));
    public static void SetAttiva(DataGrid grid, bool value) => grid.SetValue(AttivaProperty, value);
    public static bool GetAttiva(DataGrid grid) => grid.GetValue(AttivaProperty);

    /// <summary>La selezione non e' legata al ViewModel: la conserva la tabella.</summary>
    public static readonly AttachedProperty<bool> SelezioneProperty = AvaloniaProperty.RegisterAttached<DataGrid, bool>("Selezione", typeof(GrigliaStabile));
    public static void SetSelezione(DataGrid grid, bool value) => grid.SetValue(SelezioneProperty, value);
    public static bool GetSelezione(DataGrid grid) => grid.GetValue(SelezioneProperty);

    private static readonly AttachedProperty<Memoria?> MemoriaProperty = AvaloniaProperty.RegisterAttached<DataGrid, Memoria?>("Memoria", typeof(GrigliaStabile));

    static GrigliaStabile() => AttivaProperty.Changed.AddClassHandler<DataGrid>((grid, e) =>
    {
        if (e.NewValue is true && grid.GetValue(MemoriaProperty) == null) grid.SetValue(MemoriaProperty, new Memoria(grid));
    });

    /// <summary>Selezione tolta apposta (azione di massa conclusa, "Deseleziona tutti"): il prossimo aggiornamento non la rimette.</summary>
    public static void DimenticaSelezione(DataGrid grid) => grid.GetValue(MemoriaProperty)?.DimenticaSelezione();

    private static object Chiave(object riga) => riga switch
    {
        TestCase t => t.Id,
        NcRiga n => n.Nc.Id,
        ChangeRequest c => c.Id,
        MasterEntity m when MasterEntityIdentityService.TryGet(m, out var uid) => uid,
        _ => riga, // i record si confrontano per valore
    };

    private sealed class Memoria
    {
        private readonly DataGrid _grid;
        private INotifyCollectionChanged? _righe;
        private List<object> _ordine = new();
        private List<object> _selezionate = new();
        private object? _inAlto;
        private bool _daRipristinare;

        public Memoria(DataGrid grid)
        {
            _grid = grid;
            grid.PropertyChanged += (_, e) => { if (e.Property == DataGrid.ItemsSourceProperty) Segui(e.NewValue as INotifyCollectionChanged); };
            grid.LayoutUpdated += (_, _) => Ricorda();
            grid.SelectionChanged += (_, _) => { if (!_daRipristinare) Dispatcher.UIThread.Post(Ricorda, DispatcherPriority.Loaded); };
            grid.AttachedToVisualTree += (_, _) => { _daRipristinare = _ordine.Count > 0; Programma(); };
            Segui(grid.ItemsSource as INotifyCollectionChanged);
        }

        public void DimenticaSelezione() => _selezionate.Clear();

        private void Segui(INotifyCollectionChanged? righe)
        {
            if (ReferenceEquals(_righe, righe)) return;
            if (_righe != null) _righe.CollectionChanged -= RigheCambiate;
            _righe = righe;
            if (_righe != null) _righe.CollectionChanged += RigheCambiate;
        }

        private void RigheCambiate(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action != NotifyCollectionChangedAction.Reset || _daRipristinare) return;
            _daRipristinare = true;
            Programma();
        }

        private void Programma() { if (_daRipristinare) Dispatcher.UIThread.Post(Ripristina, DispatcherPriority.Loaded); }

        private void Ricorda()
        {
            if (_daRipristinare || !_grid.IsAttachedToVisualTree() || _grid.ItemsSource is not IList { Count: > 0 } righe) return;
            var visibile = _grid.GetVisualDescendants().OfType<DataGridRowsPresenter>().FirstOrDefault()?.Children.OfType<DataGridRow>()
                .Where(r => r.IsVisible && r.DataContext != null && r.Bounds.Height > 0 && r.Bounds.Y > -r.Bounds.Height / 2).MinBy(r => r.Bounds.Y);
            if (visibile == null) return;
            _inAlto = Chiave(visibile.DataContext!);
            if (_ordine.Count != righe.Count || !_ordine[0].Equals(Chiave(righe[0]!)) || !_ordine[^1].Equals(Chiave(righe[^1]!)))
                _ordine = righe.Cast<object>().Select(Chiave).ToList();
            if (GetSelezione(_grid)) _selezionate = _grid.SelectedItems.Cast<object>().Select(Chiave).ToList();
        }

        private void Ripristina()
        {
            if (!_daRipristinare || !_grid.IsAttachedToVisualTree()) return; // si riprende quando la pagina torna visibile
            // Elenco momentaneamente vuoto (Clear prima di una lettura in secondo piano): arrivera' un altro avviso con le righe.
            if (_grid.ItemsSource is not IList { Count: > 0 } righe) { _daRipristinare = false; return; }
            var ora = righe.Cast<object>().Select(r => (Riga: r, Chiave: Chiave(r))).ToList();
            var stesse = StesseRighe(_ordine, ora.Select(r => r.Chiave).ToList(), soloIdentiche: ora[0].Riga is MasterEntity);
            if (stesse && _inAlto != null && ora.FirstOrDefault(r => r.Chiave.Equals(_inAlto)).Riga is { } alto && !ReferenceEquals(alto, ora[0].Riga))
            {
                _grid.ScrollIntoView(ora[^1].Riga, null); // risalendo dal fondo la riga cercata si ferma in alto
                _grid.ScrollIntoView(alto, null);
            }
            else if (!stesse && ora[0].Riga is not MasterEntity) _grid.ScrollIntoView(ora[0].Riga, null); // le anagrafiche si portano da sole sulla riga appena creata
            if (GetSelezione(_grid))
            {
                var volute = stesse ? ora.Where(r => _selezionate.Contains(r.Chiave)).Select(r => r.Riga).ToList() : new List<object>();
                if (!_grid.SelectedItems.Cast<object>().ToHashSet().SetEquals(volute))
                {
                    _grid.SelectedItems.Clear();
                    if (_grid.SelectionMode == DataGridSelectionMode.Extended) foreach (var r in volute) _grid.SelectedItems.Add(r);
                    else if (volute.Count > 0) _grid.SelectedItem = volute[0];
                }
            }
            _daRipristinare = false;
        }

        /// <summary>Stesso elenco: quasi tutte le righe in comune e nello stesso ordine (una modifica ne toglie o aggiunge poche).</summary>
        private static bool StesseRighe(List<object> prima, List<object> ora, bool soloIdentiche)
        {
            if (prima.Count == 0) return false;
            var posizione = new Dictionary<object, int>();
            for (var i = 0; i < prima.Count; i++) posizione[prima[i]] = i;
            var comuni = ora.Where(posizione.ContainsKey).Select(k => posizione[k]).ToList();
            if (soloIdentiche && (comuni.Count != ora.Count || ora.Count != prima.Count)) return false;
            var massimo = Math.Max(prima.Count, ora.Count);
            if (massimo - comuni.Count > Math.Max(2, massimo / 10)) return false;
            // Poche righe possono spostarsi (la riga appena salvata va in cima se si ordina per modifica); un altro ordinamento ne sposta molte.
            var inversioni = 0;
            for (var i = 1; i < comuni.Count; i++) if (comuni[i] < comuni[i - 1]) inversioni++;
            return inversioni <= Math.Max(1, comuni.Count / 20);
        }
    }
}
