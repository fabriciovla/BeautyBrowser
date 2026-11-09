using System.Numerics;
using BeautyBrowser.Services;
using BeautyBrowser.Shell;
using BeautyKit;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Storage.Pickers;
using Windows.System;

namespace BeautyBrowser.Controls;

/// <summary>
/// Ajustes (sección de la biblioteca): al iniciar, buscador, página de inicio, apariencia, descargas,
/// privacidad, idioma, sistema y restablecer. Controles propios (opciones con ✓, chips e interruptores).
/// </summary>
public sealed partial class SettingsPanel : UserControl
{
    private const int ConfirmMs = 4000;

    private BrowserShell? _shell;

    public SettingsPanel()
    {
        InitializeComponent();
    }

    private SettingsService Settings => _shell!.Settings;

    public void Attach(BrowserShell shell)
    {
        _shell = shell;
        VersionText.Text = $"BeautyBrowser · Chromium {BrowserEngine.ChromiumVersion}\nTus datos se guardan solo en esta PC.";
        _hardwareAtStart = shell.Settings.HardwareAcceleration; // con lo que arrancó Chromium
        Build();
    }

    /// <summary>
    /// Arma todas las filas con los valores actuales. Se llama una sola vez (y al restablecer):
    /// después, cada fila se actualiza en el lugar, así no parpadea nada al tocar una opción.
    /// </summary>
    private void Build()
    {
        if (_shell is null) return;
        var s = Settings;

        // Al iniciar
        OptionRows(StartupRows,
            [("Continuar donde lo dejaste", "Vuelven tus spaces y pestañas",
                 () => s.Startup == StartupMode.RestoreTabs, () => s.Startup = StartupMode.RestoreTabs),
             ("Abrir la página de inicio", null,
                 () => s.Startup == StartupMode.HomePage, () => s.Startup = StartupMode.HomePage)]);

        // Buscador
        OptionRows(EngineRows, SettingsService.AvailableSearchEngines
            .Select(engine => (engine.Name, (string?)null,
                (Func<bool>)(() => string.Equals(engine.Name, s.SearchEngine, StringComparison.OrdinalIgnoreCase)),
                (Action)(() => s.SearchEngine = engine.Name)))
            .ToList());

        // Página de inicio
        HomePageText.Text = s.HomePage;

        // Apariencia: en vivo en todas las pestañas abiertas
        Chips(ZoomChips, SettingsService.ZoomOptions
            .Select(zoom => ($"{zoom} %", (Func<bool>)(() => zoom == s.DefaultZoom),
                (Action)(() => { s.DefaultZoom = zoom; _shell.ApplyDefaultZoom(); })))
            .ToList());
        Chips(FontChips, SettingsService.FontSizeOptions
            .Select(font => (font.Name, (Func<bool>)(() => font.Size == s.FontSize), (Action)(() => s.FontSize = font.Size)))
            .ToList());

        // Descargas
        FolderText.Text = s.DownloadsFolder;
        ToggleRows(DownloadToggles,
            [("Preguntar dónde guardar cada archivo", null, s.AskWhereToSave, v => s.AskWhereToSave = v)]);

        // Privacidad
        ToggleRows(PrivacyToggles,
            [("Bloquear ventanas emergentes", "Las que una página abre sola, sin que hagas clic",
                 s.BlockPopups, v => s.BlockPopups = v),
             ("Bloquear cookies de terceros", "Evita que otros sitios te sigan entre páginas",
                 s.BlockThirdPartyCookies, v => s.BlockThirdPartyCookies = v),
             ("Pedir a los sitios que no te rastreen", "Envía la señal \"No rastrear\"",
                 s.DoNotTrack, v => s.DoNotTrack = v)]);

        // Idioma
        OptionRows(LanguageRows, SettingsService.AvailablePageLanguages
            .Select(lang => (lang.Name, (string?)null, (Func<bool>)(() => lang.Languages == s.PageLanguages),
                (Action)(() => s.PageLanguages = lang.Languages)))
            .ToList());

        // Sistema: la aceleración se aplica al reiniciar; si cambió, aparece "Reiniciar ahora".
        ToggleRows(SystemToggles,
            [("Aceleración por hardware", "Usa la placa de video para dibujar las páginas",
                 s.HardwareAcceleration, v => { s.HardwareAcceleration = v; UpdateRestartRow(); })]);
        UpdateRestartRow();
    }

    private bool _hardwareAtStart;

    private void UpdateRestartRow() =>
        RestartRow.Visibility = _shell is not null && Settings.HardwareAcceleration != _hardwareAtStart
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void Restart_Click(object sender, RoutedEventArgs e) => App.Restart();

    // ===== Filas propias (se actualizan en el lugar) =====

    /// <summary>Opciones excluyentes: una fila por opción, la elegida con ✓ y en negrita.</summary>
    private static void OptionRows(StackPanel host,
        IReadOnlyList<(string Title, string? Hint, Func<bool> IsSelected, Action Choose)> options)
    {
        host.Children.Clear();
        var refreshers = new List<Action>();
        void RefreshGroup()
        {
            foreach (var refresh in refreshers) refresh();
        }

        foreach (var (title, hint, isSelected, choose) in options)
        {
            var check = new FontIcon
            {
                Glyph = "",
                FontSize = 12,
                Foreground = Brush("BeautyAccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(check, 1);
            var texts = Texts(title, hint, bold: false);
            var titleBlock = (TextBlock)texts.Children[0];

            refreshers.Add(() =>
            {
                var selected = isSelected();
                check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                titleBlock.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            });

            var row = new Button
            {
                Style = (Style)Application.Current.Resources["BeautyListRowButton"],
                MinHeight = hint is null ? 36 : 48,
                Padding = new Thickness(12, 6, 12, 6),
                Content = new Grid
                {
                    ColumnSpacing = 10,
                    ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
                    Children = { texts, check },
                },
            };
            row.Click += (_, _) =>
            {
                choose();
                RefreshGroup();
            };
            host.Children.Add(row);
        }
        RefreshGroup();
    }

    /// <summary>Chips de una fila: el elegido es una tarjeta blanca.</summary>
    private static void Chips(Grid host, IReadOnlyList<(string Text, Func<bool> IsSelected, Action Choose)> chips)
    {
        host.Children.Clear();
        host.ColumnDefinitions.Clear();
        var buttons = new List<(Button Chip, Func<bool> IsSelected)>();
        void RefreshGroup()
        {
            foreach (var (chip, isSelected) in buttons)
            {
                var selected = isSelected();
                chip.Background = Brush(selected ? "BeautyCardBrush" : "BeautySubtleFillBrush");
                chip.Foreground = Brush(selected ? "BeautyTextBrush" : "BeautyTextSecondaryBrush");
            }
        }

        for (var i = 0; i < chips.Count; i++)
        {
            var (text, isSelected, choose) = chips[i];
            host.ColumnDefinitions.Add(new ColumnDefinition());
            var chip = new Button
            {
                Style = (Style)Application.Current.Resources["BeautyChipButton"],
                Content = text,
                FontSize = 12,
                Padding = new Thickness(4, 0, 4, 0),
            };
            Grid.SetColumn(chip, i);
            chip.Click += (_, _) =>
            {
                choose();
                RefreshGroup();
            };
            buttons.Add((chip, isSelected));
            host.Children.Add(chip);
        }
        RefreshGroup();
    }

    /// <summary>Filas con interruptor propio: una pastilla con una bolita que se desliza.</summary>
    private void ToggleRows(StackPanel host, IReadOnlyList<(string Title, string? Hint, bool On, Action<bool> Set)> toggles)
    {
        host.Children.Clear();
        for (var i = 0; i < toggles.Count; i++)
        {
            var (title, hint, on, set) = toggles[i];
            if (i > 0) host.Children.Add(new Rectangle { Height = 1, Margin = new Thickness(12, 0, 10, 0), Fill = Brush("BeautyDividerBrush") });

            var knob = new Ellipse
            {
                Width = 14,
                Height = 14,
                Fill = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(3, 0, 0, 0),
                TranslationTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(150) },
            };
            var track = new Border
            {
                Width = 36,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                VerticalAlignment = VerticalAlignment.Center,
                BackgroundTransition = new BrushTransition { Duration = TimeSpan.FromMilliseconds(150) },
                Child = knob,
            };
            Grid.SetColumn(track, 1);

            var state = on;
            void Paint()
            {
                track.Background = state ? Brush("BeautyAccentBrush") : new SolidColorBrush(ColorHelper.FromArgb(0x33, 0, 0, 0));
                knob.Translation = new Vector3(state ? 16 : 0, 0, 0);
            }
            Paint();

            var row = new Button
            {
                Style = (Style)Application.Current.Resources["BeautyListRowButton"],
                MinHeight = hint is null ? 40 : 50,
                Padding = new Thickness(12, 7, 12, 7),
                Content = new Grid
                {
                    ColumnSpacing = 12,
                    ColumnDefinitions = { new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
                    Children = { Texts(title, hint, bold: false), track },
                },
            };
            row.Click += (_, _) =>
            {
                state = !state;
                set(state);
                Paint();
            };
            host.Children.Add(row);
        }
    }

    private static StackPanel Texts(string title, string? hint, bool bold)
    {
        var panel = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        panel.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap,
        });
        if (hint is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = hint,
                FontSize = 11,
                Foreground = Brush("BeautyTextSecondaryBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        }
        return panel;
    }

    // ===== Página de inicio =====

    private void HomePageText_LostFocus(object sender, RoutedEventArgs e) => SaveHomePage();

    private void HomePageText_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        SaveHomePage();
        Focus(FocusState.Programmatic); // sale del campo, como "listo"
    }

    private void SaveHomePage()
    {
        if (_shell is null) return;
        var text = HomePageText.Text.Trim();
        if (string.IsNullOrWhiteSpace(text)) text = SettingsService.DefaultHomePage;
        else if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        HomePageText.Text = text;
        if (text != Settings.HomePage) Settings.HomePage = text;
    }

    // ===== Descargas: elegir carpeta =====

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_shell is null || XamlRoot is null) return;
        var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.Downloads };
        picker.FileTypeFilter.Add("*");
        var hwnd = Win32Interop.GetWindowFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

        var folder = await picker.PickSingleFolderAsync();
        if (folder is null) return;
        Settings.DownloadsFolder = folder.Path;
        FolderText.Text = folder.Path;
    }

    // ===== Privacidad y restablecer: primer toque avisa, segundo toque hace =====

    private long _historyConfirmUntil;
    private long _cookiesConfirmUntil;
    private long _resetConfirmUntil;

    private void ClearHistory_Click(object sender, RoutedEventArgs e) =>
        ConfirmThen(ref _historyConfirmUntil, ClearHistoryHint, "Las páginas que visitaste en esta PC", () =>
            _shell?.Settings.ClearBrowsingData(clearHistory: true, clearCookies: false, clearCache: false, _shell.History));

    private void ClearCookies_Click(object sender, RoutedEventArgs e) =>
        ConfirmThen(ref _cookiesConfirmUntil, ClearCookiesHint, "Vas a tener que volver a iniciar sesión en los sitios", () =>
            _shell?.Settings.ClearBrowsingData(clearHistory: false, clearCookies: true, clearCache: true, _shell.History));

    private void Reset_Click(object sender, RoutedEventArgs e) =>
        ConfirmThen(ref _resetConfirmUntil, ResetHint, "Vuelve todo a como venía. No borra historial ni favoritos.", () =>
        {
            Settings.ResetToDefaults();
            Build();
        }, done: "Listo, volvió todo a como venía.");

    private void ConfirmThen(ref long confirmUntil, TextBlock hint, string normalText, Action action, string done = "Listo, se borró.")
    {
        var now = Environment.TickCount64;
        if (now < confirmUntil)
        {
            confirmUntil = 0;
            action();
            ShowHint(hint, done, "BeautyAccentBrush", normalText);
            return;
        }

        confirmUntil = now + ConfirmMs;
        ShowHint(hint, "Tocá otra vez para confirmar", "BeautyDangerBrush", normalText);
    }

    private async void ShowHint(TextBlock hint, string text, string brushKey, string normalText)
    {
        hint.Text = text;
        hint.Foreground = Brush(brushKey);
        var shown = text;
        await Task.Delay(ConfirmMs);
        if (hint.Text != shown) return; // ya cambió por otro toque
        hint.Text = normalText;
        hint.Foreground = Brush("BeautyTextSecondaryBrush");
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
