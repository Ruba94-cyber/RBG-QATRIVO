using System;
using System.Collections.Generic;
using Avalonia.Controls;
using Avalonia.Input;
using TestLoom.App.ViewModels;

namespace TestLoom.App.Views;

/// <summary>Popup dedicato ai campi obbligatori mancanti al salvataggio (feedback utente 2026-08-20, punto 15:
/// "dovrebbe portarmi direttamente su quelli", non lasciare solo un banner di testo generico da interpretare).
/// Ogni riga è cliccabile: chiama vaiAlCampo(chiave), che il chiamante (TestCaseEditorView) usa per portare in
/// vista la sezione contenente il campo ed evidenziarlo (Spotlight), poi chiude il popup.</summary>
public partial class CampiMancantiDialog : Window
{
    private static CampiMancantiDialog? _aperto;

    public CampiMancantiDialog()
    {
        InitializeComponent();
        AdattamentoDialogo.Registra(this);
        KeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Closed += (_, _) => { if (ReferenceEquals(_aperto, this)) _aperto = null; };
    }

    /// <summary>Chiude il riquadro se e' aperto. Il riquadro non e' modale: Esc premuto nella finestra sotto deve chiudere lui, non la
    /// pagina in modifica. Vero se c'era qualcosa da chiudere.</summary>
    public static bool ChiudiAperto()
    {
        if (_aperto is not { } vecchio) return false;
        _aperto = null;
        try { vecchio.Close(); } catch { }
        return true;
    }

    /// <param name="pagina">Vista che ha aperto il riquadro: quando esce dallo schermo il riquadro si chiude, le sue voci non portano piu' a nulla.</param>
    public static void Mostra(Window owner, Control pagina, IReadOnlyList<CampoMancante> campiMancanti, Action<string> vaiAlCampo)
    {
        ChiudiAperto();

        var w = new CampiMancantiDialog { Title = TestLoom.App.Services.LocalizationService.Instance.Traduci("CampiMancantiTitolo") };
        _aperto = w;
        w.ChiudiButton.Click += (_, _) => w.Close();

        foreach (var campo in campiMancanti)
        {
            var riga = campo;
            var btn = new Button { Classes = { "Secondary" }, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Left, Content = riga.Messaggio };
            btn.Click += (_, _) => { vaiAlCampo(riga.Chiave); w.Close(); };
            w.ElencoPanel.Children.Add(btn);
        }

        void PaginaUscita(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => w.Close();
        pagina.DetachedFromVisualTree += PaginaUscita;
        w.Closed += (_, _) => pagina.DetachedFromVisualTree -= PaginaUscita;
        w.Show(owner);
        w.Activate();
    }
}
