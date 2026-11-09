using BeautyBrowser.Shell;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace BeautyBrowser.Controls;

/// <summary>
/// Espacios (sección de la biblioteca): una fila por space con su cantidad de pestañas.
/// Clic = ir a ese space (se ve en la página de la derecha). Al pasar el mouse: lápiz (renombrar en la misma fila) y tacho
/// (primer toque avisa, segundo borra). Nada de diálogos de Windows.
/// </summary>
public sealed partial class SpacesPanel : UserControl
{
    private const int ConfirmMs = 4000;

    private BrowserShell? _shell;
    private Space? _editing;
    private Space? _confirmingDelete;
    private long _confirmUntil;

    public SpacesPanel()
    {
        InitializeComponent();
    }

    public void Attach(BrowserShell shell)
    {
        _shell = shell;
        shell.Spaces.CollectionChanged += (_, _) => Refresh();
        shell.CurrentSpaceChanged += (_, _) => Refresh();
        shell.SpaceRenamed += (_, _) => Refresh();
        Refresh();
    }

    public void Refresh()
    {
        if (_shell is null) return;
        Rows.Children.Clear();
        foreach (var space in _shell.Spaces) Rows.Children.Add(BuildRow(space));
    }

    private FrameworkElement BuildRow(Space space)
    {
        var shell = _shell!;
        var current = space == shell.CurrentSpace;
        var editing = space == _editing;
        var confirming = space == _confirmingDelete && Environment.TickCount64 < _confirmUntil;

        // Marca del space actual: un punto lleno; los demás, un punto suave.
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            VerticalAlignment = VerticalAlignment.Center,
            Background = Brush(current ? "BeautyTextBrush" : "BeautyDividerBrush"),
        };

        FrameworkElement title;
        if (editing)
        {
            var box = new TextBox
            {
                Text = space.Name,
                FontSize = 13,
                Padding = new Thickness(0, 4, 0, 4),
                VerticalAlignment = VerticalAlignment.Center,
                IsSpellCheckEnabled = false,
            };
            box.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("ms-appx:///Theme/BeautySurface.xaml") });
            box.Loaded += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            box.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter) { e.Handled = true; FinishEditing(space, box.Text); }
                else if (e.Key == VirtualKey.Escape) { e.Handled = true; FinishEditing(space, null); }
            };
            box.LostFocus += (_, _) => FinishEditing(space, box.Text);
            title = box;
        }
        else
        {
            var count = space.Tabs.Count;
            title = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Spacing = 1,
                Children =
                {
                    new TextBlock
                    {
                        Text = space.Name,
                        FontSize = 13,
                        FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = Brush("BeautyTextBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                    },
                    new TextBlock
                    {
                        Text = confirming ? "Tocá el tacho otra vez para borrarlo"
                            : count == 1 ? "1 pestaña" : $"{count} pestañas",
                        FontSize = 11,
                        Foreground = Brush(confirming ? "BeautyDangerBrush" : "BeautyTextSecondaryBrush"),
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        MaxLines = 1,
                    },
                },
            };
        }
        Grid.SetColumn(title, 1);

        // Acciones: aparecen al pasar el mouse (o quedan visibles mientras se confirma el borrado).
        var rename = SmallButton("", "Renombrar", () => StartEditing(space));
        var delete = SmallButton("", "Borrar space", () => ConfirmDelete(space));
        delete.Visibility = shell.Spaces.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (confirming) delete.Foreground = Brush("BeautyDangerBrush");
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            Opacity = confirming ? 1 : 0,
            Children = { rename, delete },
        };
        Grid.SetColumn(actions, 2);

        var row = new Button
        {
            Style = (Style)Application.Current.Resources["BeautyListRowButton"],
            MinHeight = 50,
            Padding = new Thickness(12, 6, 6, 6),
            Background = current ? Brush("BeautyCardBrush") : null,
            Content = new Grid
            {
                ColumnSpacing = 12,
                ColumnDefinitions =
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition(),
                    new ColumnDefinition { Width = GridLength.Auto },
                },
                Children = { dot, title, actions },
            },
        };
        if (!editing)
        {
            row.Click += (_, _) => shell.SwitchSpace(space); // la página de la derecha muestra ese space
        }
        row.PointerEntered += (_, _) => actions.Opacity = 1;
        row.PointerExited += (_, _) => { if (space != _confirmingDelete) actions.Opacity = 0; };
        return row;
    }

    private Button SmallButton(string glyph, string tooltip, Action action)
    {
        var button = new Button
        {
            Style = (Style)Application.Current.Resources["BeautyIconButton"],
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Foreground = Brush("BeautyTextSecondaryBrush"),
            UseSystemFocusVisuals = false,
            Content = new FontIcon { Glyph = glyph, FontSize = 12 },
        };
        ToolTipService.SetToolTip(button, tooltip);
        button.Click += (_, e) => action();
        return button;
    }

    // ===== Renombrar en la misma fila =====

    private void StartEditing(Space space)
    {
        _editing = space;
        Refresh();
    }

    private void FinishEditing(Space space, string? name)
    {
        if (_editing != space) return;
        _editing = null;
        if (name is not null) _shell?.RenameSpace(space, name);
        Refresh();
    }

    // ===== Borrar: primer toque avisa, segundo borra =====

    private async void ConfirmDelete(Space space)
    {
        var now = Environment.TickCount64;
        if (_confirmingDelete == space && now < _confirmUntil)
        {
            _confirmingDelete = null;
            _shell?.RemoveSpace(space);
            Refresh();
            return;
        }

        _confirmingDelete = space;
        _confirmUntil = now + ConfirmMs;
        Refresh();
        await Task.Delay(ConfirmMs);
        if (_confirmingDelete == space && Environment.TickCount64 >= _confirmUntil)
        {
            _confirmingDelete = null;
            Refresh();
        }
    }

    private void NewSpace_Click(object sender, RoutedEventArgs e)
    {
        if (_shell is null) return;
        _shell.AddSpace();
        StartEditing(_shell.CurrentSpace); // recién creado: ponerle nombre directo
    }

    private static Brush Brush(string key) => (Brush)Application.Current.Resources[key];
}
