using System.Numerics;
using BeautyBrowser.Shell;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace BeautyBrowser.Controls;

public enum LibrarySection { History, Downloads, Settings, Spaces }

/// <summary>
/// La biblioteca: riel de secciones (descargas, espacios, historial y ajustes) y la lista de la
/// sección, pegados al borde izquierdo. La página sigue abierta a la derecha. Todo con controles propios.
/// </summary>
public sealed partial class LibraryPanel : UserControl
{
    private BrowserShell? _shell;

    public LibraryPanel()
    {
        InitializeComponent();
        RailPill.TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(220) };
        RailPill.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(150) };
        Loaded += (_, _) => Select(Section, animate: false); // ya medido: ubicar la tarjeta del riel
    }

    /// <summary>El usuario quiere cerrar la biblioteca (flecha o Esc).</summary>
    public event EventHandler? CloseRequested;

    public LibrarySection Section { get; private set; } = LibrarySection.History;

    /// <summary>Destino de la animación de descarga cuando la biblioteca está abierta.</summary>
    public FrameworkElement DownloadsTarget => DownloadsTab;

    public void Attach(BrowserShell shell)
    {
        _shell = shell;
        HistoryView.Attach(shell.History);
        // Lo que elijas se abre en la página de la derecha; la biblioteca queda abierta.
        HistoryView.UrlSelected += (_, url) => _shell?.Open(url, inNewTab: false);
        DownloadsHost.Children.Add(new DownloadsPanel(shell.Downloads));
        SpacesView.Attach(shell);
        SettingsView.Attach(shell);
    }

    /// <summary>Muestra la sección pedida (se llama al abrir la biblioteca).</summary>
    public void Show(LibrarySection section)
    {
        if (section == LibrarySection.Spaces) SpacesView.Refresh(); // cantidad de pestañas al día
        Select(section, animate: IsLoaded && Section != section);
        if (section == LibrarySection.History)
            DispatcherQueue.TryEnqueue(() => HistoryView.FocusSearch()); // se puede escribir directo para buscar
        else
            Focus(FocusState.Programmatic);
    }

    /// <summary>"Rebote" del botón de descargas cuando llega una.</summary>
    public void PlayDownloadsBounce()
    {
        DownloadsIcon.Foreground = Brush("BeautyAccentBrush");
        Motion.Animate("library-downloads-bounce", TimeSpan.FromMilliseconds(420),
            t => DownloadsScale.ScaleX = DownloadsScale.ScaleY = 1 + 0.25 * Math.Sin(Math.PI * t),
            ease: t => t,
            completed: () => DownloadsIcon.ClearValue(FontIcon.ForegroundProperty));
    }

    private void Select(LibrarySection section, bool animate)
    {
        Section = section;

        // La tarjeta blanca se desliza hasta la sección del riel; Ajustes (abajo) se marca con su propio fondo.
        var railTab = section switch
        {
            LibrarySection.Downloads => DownloadsTab,
            LibrarySection.Spaces => SpacesTab,
            LibrarySection.History => HistoryTab,
            _ => null,
        };
        if (railTab is not null && railTab.ActualHeight > 0)
        {
            var y = railTab.TransformToVisual(RailButtons).TransformPoint(new Point(0, 0)).Y;
            var transition = RailPill.TranslationTransition;
            if (!animate) RailPill.TranslationTransition = null;
            RailPill.Translation = new Vector3(0, (float)y, 0);
            if (!animate) RailPill.TranslationTransition = transition;
        }
        RailPill.Opacity = railTab is null ? 0 : 1;

        foreach (var tab in new[] { DownloadsTab, SpacesTab, HistoryTab })
            tab.Foreground = Brush(tab == railTab ? "BeautyTextBrush" : "BeautyTextSecondaryBrush");
        var settings = section == LibrarySection.Settings;
        SettingsTab.Background = settings ? Brush("BeautyCardBrush") : null;
        SettingsTab.Foreground = Brush(settings ? "BeautyTextBrush" : "BeautyTextSecondaryBrush");

        // Solo se ve la lista de la sección elegida.
        var view = section switch
        {
            LibrarySection.Downloads => (FrameworkElement)DownloadsHost,
            LibrarySection.Spaces => SpacesView,
            LibrarySection.Settings => SettingsView,
            _ => HistoryView,
        };
        foreach (var child in SectionHost.Children.OfType<FrameworkElement>())
            child.Visibility = child == view ? Visibility.Visible : Visibility.Collapsed;

        if (animate)
        {
            // Entrada suave del contenido: aparece y sube unos píxeles.
            Motion.Animate("library-section", TimeSpan.FromMilliseconds(180), t =>
            {
                view.Opacity = t;
                view.Translation = new Vector3(0, (float)Motion.Lerp(8, 0, t), 0);
            });
        }
    }

    private void Rail_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string tag } && Enum.TryParse<LibrarySection>(tag, out var section))
            Show(section);
    }

    private void Back_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void Library_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
