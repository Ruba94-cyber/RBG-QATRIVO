using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace TestLoom.App.Services;

/// <summary>La rotella del mouse scorre sempre la pagina e non cambia mai un valore: per Avalonia, sopra un elenco a discesa chiuso, una data o un
/// numero, sceglie la voce, il giorno o la cifra vicina, e in TestLoom quel cambio puo' salvarsi da solo (stato di una Pacchetto) o passare inosservato
/// (scadenza di un Test). Con la tendina aperta la rotella ne scorre le voci, come sempre.</summary>
public static class RotellaSicura
{
    private static readonly ConditionalWeakTable<PointerWheelEventArgs, object> Fermati = new();
    private static bool _registrato;

    public static void Configura()
    {
        if (_registrato) return;
        _registrato = true;
        Registra<ComboBox>(c => c.IsDropDownOpen);
        Registra<CalendarDatePicker>(c => c.IsDropDownOpen);
        Registra<NumericUpDown>(_ => false);
    }

    private static void Registra<T>(Func<T, bool> aperto) where T : Control
    {
        // In discesa l'evento si segna gestito, cosi' il controllo non lo usa; in risalita, passato il controllo, torna libero per la pagina.
        InputElement.PointerWheelChangedEvent.AddClassHandler<T>((c, e) =>
        {
            if (e.Handled || aperto(c)) return;
            e.Handled = true;
            Fermati.AddOrUpdate(e, c);
        }, RoutingStrategies.Tunnel);
        InputElement.PointerWheelChangedEvent.AddClassHandler<T>((c, e) =>
        {
            if (!Fermati.TryGetValue(e, out var chi) || !ReferenceEquals(chi, c)) return;
            Fermati.Remove(e);
            e.Handled = false;
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }
}
