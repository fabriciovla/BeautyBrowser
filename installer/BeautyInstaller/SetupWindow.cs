#nullable disable
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace BeautyInstaller;

/// <summary>
/// El instalador, con la forma del de BeautyScreenshot (y la bienvenida de Beauty Shell): el título sube letra por
/// letra sobre el líquido, Instalar se vuelve la barra de avance en el mismo lugar y, ya instalado, la misma ventana
/// sigue con tres pasos cortos (la barra lateral, Ctrl+T, la biblioteca) antes de abrir el navegador.
/// Sin páginas de asistente ni "Siguiente" de Windows. Una actualización se saltea los pasos: instala y reabre.
/// </summary>
sealed class SetupWindow : Window
{
    const double LetterMs = 32;
    const int WelcomeSteps = 3;
    const double BarWidth = 260;

    /// <summary>Animaciones de Windows activadas. Apagado también para dibujar la vista previa (todo en su lugar final).</summary>
    public static bool Motion = SystemParameters.ClientAreaAnimation;
    static readonly Brush White = Brushes.White;

    readonly Grid scene = new Grid();
    readonly Grid root = new Grid();
    readonly Liquid liquid;
    readonly Button close;
    readonly StackPanel dots;
    readonly bool update = Installer.IsUpdate;
    Grid actionHost;
    Border note;
    CheckBox desktopShortcut;
    bool busy, installed, finishing;
    TimeSpan lastFrame;

    public SetupWindow()
    {
        Title = update ? "Actualizar BeautyBrowser" : "Instalar BeautyBrowser";
        Width = 820;
        Height = 540;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Brushes.Black;
        FontFamily = Ui.TextFont;
        UseLayoutRounding = true;
        Icon = Logo;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0,
            GlassFrameThickness = new Thickness(0),
            ResizeBorderThickness = new Thickness(0),
            UseAeroCaptionButtons = false,
        });
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        // Azules fríos y lavanda, como el logo; más apagados en modo oscuro.
        Color c1 = Hsl(220, 0.5, 0.58), c2 = Hsl(260, 0.4, 0.75), c3 = Hsl(205, 0.5, 0.48);
        liquid = new Liquid(Width, Height, new[] { c1, c2, c3, Mix(c2, Colors.White, 0.45) }, AppsDark);

        var background = new Image { Source = liquid.Bitmap, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapScalingMode(background, BitmapScalingMode.HighQuality);
        root.Children.Add(background);
        root.Children.Add(new Rectangle { Fill = Liquid.Grain(), Opacity = 0.075, IsHitTestVisible = false });

        scene.Margin = new Thickness(24, 48, 24, 64);
        root.Children.Add(scene);

        dots = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 26),
            IsHitTestVisible = false,
            Opacity = 0,
        };
        for (int i = 0; i < WelcomeSteps; i++)
            dots.Children.Add(new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(3, 0, 3, 0), Background = Alpha(0.4) });
        root.Children.Add(dots);

        close = new Button
        {
            Style = (Style)FindResource("Close"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14),
            ToolTip = update ? "Cancelar la actualización" : "Cancelar la instalación",
            IsCancel = true,
        };
        close.Click += (s, e) => OnClose();
        root.Children.Add(close);
        Content = root;

        MouseLeftButtonDown += (s, e) =>
        {
            try { DragMove(); } catch (InvalidOperationException) { }
        };
        SourceInitialized += (s, e) => RoundCorners();
        CompositionTarget.Rendering += OnFrame;
        Closed += (s, e) => CompositionTarget.Rendering -= OnFrame;
        Loaded += (s, e) => Cover();
    }

    // ---------------------------------------------------------------- la portada

    void Cover()
    {
        var logo = new Image { Source = Logo, Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 22) };
        RenderOptions.SetBitmapScalingMode(logo, BitmapScalingMode.HighQuality);
        logo.Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 4, Direction = 270, Opacity = 0.14 };
        var logoHost = Host(logo);

        var title = Rising("BeautyBrowser", 56, 120, out int letters);
        double after = 120 + letters * LetterMs + 400;

        var sub = Text(update ? "Hay una versión nueva, lista para instalar." : "Chromium de siempre, con tu diseño.", 15, 0.9);
        sub.Margin = new Thickness(0, 14, 0, 0);

        actionHost = new Grid { Height = 42, Margin = new Thickness(0, 34, 0, 0) };
        var install = Primary(update ? "Actualizar" : "Instalar", arrow: true);
        install.IsDefault = true;
        install.Click += async (s, e) => await Install();
        actionHost.Children.Add(Host(install));

        note = new Border { Margin = new Thickness(0, 18, 0, 0), MinHeight = 20, HorizontalAlignment = HorizontalAlignment.Center };
        SetNote(update
            ? "Tus pestañas, tu historial y tus ajustes quedan como están"
            : "Para tu usuario  ·  Sin permisos de administrador  ·  " + Installer.InstalledSize, animate: false);

        var step = Column(logoHost, title, sub, actionHost, note);
        Show(step);
        Enter(logoHost, 0);
        Enter(sub, after);
        Enter(actionHost, after + 150);
        Enter(note, after + 300);
    }

    /// <summary>Instalar se vuelve la barra de avance, en la misma línea; la nota dice cada paso.</summary>
    async Task Install()
    {
        if (busy) return;
        if (!Installer.HasPayload)
        {
            SetNote("Este instalador no trae la app adentro. Armalo con installer\\build-installer.ps1.");
            return;
        }
        busy = true;
        close.Visibility = Visibility.Hidden;
        liquid.Flow(1);

        Leave(actionHost.Children[0]);
        await Wait(150);
        var fill = new ScaleTransform(0, 1);
        var bar = new Border
        {
            Width = BarWidth,
            Height = 6,
            CornerRadius = new CornerRadius(3),
            Background = Alpha(0.22),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Border { Background = White, CornerRadius = new CornerRadius(3), RenderTransform = fill },
        };
        actionHost.Children.Clear();
        actionHost.Children.Add(bar);
        Enter(bar, 0);
        void FillTo(double value, double ms) => fill.BeginAnimation(ScaleTransform.ScaleXProperty, Ui.To(value, Dur(ms), 0, Ui.Glide));

        try
        {
            SetNote(update ? "Cerrando BeautyBrowser…" : "Preparando…");
            FillTo(0.04, 450);
            await Task.WhenAll(Installer.CloseRunningAsync(), Wait(450));

            // La copia es casi todo el trabajo: la barra la sigue de verdad, del 4 % al 92 %.
            SetNote("Copiando archivos…");
            var copying = (TextBlock)((StackPanel)note.Child).Children[^1];
            var progress = new Progress<double>(p =>
            {
                fill.BeginAnimation(ScaleTransform.ScaleXProperty, Ui.To(0.04 + p * 0.88, Dur(160)));
                copying.Text = $"Copiando archivos…  {Math.Round(p * 100)} %";
            });
            await Task.Run(() => Installer.ExtractAsync(Installer.InstallDir, progress));

            SetNote("Creando el acceso en Inicio…");
            FillTo(0.96, 450);
            Installer.CreateStartMenuShortcut();
            await Wait(450);

            SetNote("Registrando la app en Windows…");
            FillTo(1, 450);
            Installer.Register();
            await Wait(450);
        }
        catch (Exception ex)
        {
            SetNote("No se pudo instalar: " + ex.Message);
            busy = false;
            close.Visibility = Visibility.Visible;
            return;
        }

        installed = true;
        busy = false;
        SetNote("Listo", check: true);
        await Wait(700);
        if (update) Finish(Installer.HasDesktopShortcut);
        else Welcome(0);
    }

    // ---------------------------------------------------------------- la bienvenida

    void Welcome(int index)
    {
        liquid.Flow(1);
        UIElement art;
        Button next;
        string title, text;
        switch (index)
        {
            case 0:
                title = "Pasá el mouse por la izquierda";
                text = "La barra lateral aparece cuando el mouse cruza el borde izquierdo, y se va sola cuando volvés a la página.";
                art = SidebarArt();
                next = Primary("Siguiente", arrow: true);
                next.Click += (s, e) => Advance(1);
                break;
            case 1:
                title = "Ctrl + T para todo";
                text = "Buscá o escribí una dirección desde cualquier pestaña. Las sugerencias aparecen mientras escribís.";
                art = Keys("Ctrl", "T");
                next = Primary("Siguiente", arrow: true);
                next.Click += (s, e) => Advance(2);
                break;
            default:
                title = "Todo lo tuyo, en la biblioteca";
                text = "Historial, descargas, spaces y ajustes, desde la barra lateral. Tus datos quedan en tu PC.";
                art = DesktopShortcutRow();
                next = Primary("Empezar", arrow: true);
                next.Click += (s, e) => Finish(desktopShortcut.IsChecked == true);
                break;
        }
        next.IsDefault = true;

        var heading = Text(title, 34, 1, FontWeights.SemiBold, shadow: true);
        heading.MaxWidth = 700;
        var head = Column(heading, Text(text, 14.5, 0.9));
        ((FrameworkElement)head.Children[1]).Margin = new Thickness(0, 10, 0, 0);
        var nextHost = Host(next);
        var step = Column(head, art, nextHost);
        ((FrameworkElement)art).Margin = new Thickness(0, 28, 0, 0);
        nextHost.Margin = new Thickness(0, 28, 0, 0);

        Show(step);
        for (int i = 0; i < step.Children.Count; i++) Enter(step.Children[i], i * 100);
        ShowDots(index);
        close.ToolTip = "Cerrar";
    }

    void Advance(int index)
    {
        if (scene.Children.Count == 0) return;
        Leave(scene.Children[0], () => Welcome(index));
    }

    void ShowDots(int index)
    {
        if (!Motion) dots.Opacity = 1;
        else if (dots.Opacity == 0) dots.BeginAnimation(OpacityProperty, Ui.To(1, Dur(300)));
        for (int i = 0; i < dots.Children.Count; i++)
        {
            var dot = (Border)dots.Children[i];
            if (Motion) dot.BeginAnimation(WidthProperty, Ui.To(i == index ? 20 : 6, Dur(300), 0, Ui.Glide));
            else dot.Width = i == index ? 20 : 6;
            dot.Background = i == index ? White : Alpha(0.4);
        }
    }

    /// <summary>
    /// Una ventana de vidrio en miniatura: el cursor va hacia el borde izquierdo, la barra lateral entra con sus
    /// pestañas y, cuando el cursor vuelve a la página, se va.
    /// </summary>
    UIElement SidebarArt()
    {
        var art = new Grid { Width = 320, Height = 172, HorizontalAlignment = HorizontalAlignment.Center, ClipToBounds = true };
        art.Clip = new RectangleGeometry(new Rect(0, 0, 320, 172), 14, 14);
        art.Children.Add(new Border { CornerRadius = new CornerRadius(14), Background = Alpha(0.1), BorderBrush = Alpha(0.22), BorderThickness = new Thickness(1) });

        // La página: unos renglones.
        var page = new StackPanel { Margin = new Thickness(40, 30, 40, 0) };
        foreach (var (width, height, opacity) in new[] { (120.0, 12.0, 0.4), (220.0, 7.0, 0.22), (190.0, 7.0, 0.22), (205.0, 7.0, 0.22), (150.0, 7.0, 0.22) })
            page.Children.Add(new Border { Width = width, Height = height, CornerRadius = new CornerRadius(height / 2), Background = Alpha(opacity), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 12) });
        art.Children.Add(page);

        // La barra lateral, pegada al borde, con sus pestañas.
        var tabs = new StackPanel { Margin = new Thickness(8, 12, 8, 0) };
        tabs.Children.Add(new Border { Height = 12, CornerRadius = new CornerRadius(6), Background = Alpha(0.5), Margin = new Thickness(0, 0, 0, 14) });
        for (int i = 0; i < 4; i++)
            tabs.Children.Add(new Border { Height = 16, CornerRadius = new CornerRadius(6), Background = Alpha(i == 0 ? 0.85 : 0.28), Margin = new Thickness(0, 0, 0, 6) });
        var slide = new TranslateTransform(Motion ? -110 : 0, 0);
        var sidebar = new Border
        {
            Width = 96,
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(14, 10, 10, 14),
            Background = new SolidColorBrush(Color.FromArgb(0x52, 0xFF, 0xFF, 0xFF)),
            BorderBrush = Alpha(0.4),
            BorderThickness = new Thickness(0, 0, 1, 0),
            RenderTransform = slide,
            Child = tabs,
        };
        art.Children.Add(sidebar);

        // El cursor.
        var move = new TranslateTransform(Motion ? 230 : 150, 78);
        var cursor = new Path
        {
            Data = Geometry.Parse("M 0,0 L 0,16 L 4.5,12 L 7.5,18.5 L 10,17.5 L 7,11 L 12.5,11 Z"),
            Fill = White,
            Stroke = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14)),
            StrokeThickness = 1,
            StrokeLineJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = move,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 8, ShadowDepth = 1, Direction = 270, Opacity = 0.25 },
        };
        art.Children.Add(cursor);

        if (Motion)
        {
            // 0–0,9 s quieto · va al borde · entra la barra · vuelve a la página · se va la barra.
            var cursorX = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = Ui.Ms(500) };
            cursorX.KeyFrames.Add(new LinearDoubleKeyFrame(230, KeyTime.FromTimeSpan(Ui.Ms(0))));
            cursorX.KeyFrames.Add(new LinearDoubleKeyFrame(230, KeyTime.FromTimeSpan(Ui.Ms(700))));
            cursorX.KeyFrames.Add(new EasingDoubleKeyFrame(3, KeyTime.FromTimeSpan(Ui.Ms(1300)), Ui.EaseInOut));
            cursorX.KeyFrames.Add(new LinearDoubleKeyFrame(3, KeyTime.FromTimeSpan(Ui.Ms(2500))));
            cursorX.KeyFrames.Add(new EasingDoubleKeyFrame(230, KeyTime.FromTimeSpan(Ui.Ms(3200)), Ui.EaseInOut));
            cursorX.KeyFrames.Add(new LinearDoubleKeyFrame(230, KeyTime.FromTimeSpan(Ui.Ms(4000))));
            move.BeginAnimation(TranslateTransform.XProperty, cursorX);

            var sidebarX = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = Ui.Ms(500) };
            sidebarX.KeyFrames.Add(new LinearDoubleKeyFrame(-110, KeyTime.FromTimeSpan(Ui.Ms(0))));
            sidebarX.KeyFrames.Add(new LinearDoubleKeyFrame(-110, KeyTime.FromTimeSpan(Ui.Ms(1250))));
            sidebarX.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(1650)), Ui.Glide));
            sidebarX.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(2900))));
            sidebarX.KeyFrames.Add(new EasingDoubleKeyFrame(-110, KeyTime.FromTimeSpan(Ui.Ms(3250)), Ui.EaseIn));
            sidebarX.KeyFrames.Add(new LinearDoubleKeyFrame(-110, KeyTime.FromTimeSpan(Ui.Ms(4000))));
            slide.BeginAnimation(TranslateTransform.XProperty, sidebarX);
        }
        return art;
    }

    /// <summary>Las teclas de vidrio, apretadas juntas de vez en cuando.</summary>
    UIElement Keys(params string[] labels)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        var press = new TranslateTransform();
        for (int i = 0; i < labels.Length; i++)
        {
            if (i > 0)
            {
                var plus = Text("+", 22, 0.8, FontWeights.SemiBold);
                plus.VerticalAlignment = VerticalAlignment.Center;
                plus.Margin = new Thickness(14, 0, 14, 0);
                row.Children.Add(plus);
            }
            var label = Text(labels[i], 19, 1, FontWeights.SemiBold);
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(new Border
            {
                MinWidth = 96,
                Height = 64,
                Padding = new Thickness(24, 0, 24, 0),
                CornerRadius = new CornerRadius(14),
                Background = Alpha(0.18),
                BorderBrush = Alpha(0.4),
                BorderThickness = new Thickness(1, 1, 1, 4),
                RenderTransform = press,
                Child = label,
            });
        }
        if (Motion)
        {
            var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever, BeginTime = Ui.Ms(900) };
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(0))));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(1400))));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(3, KeyTime.FromTimeSpan(Ui.Ms(1480)), Ui.EaseOut));
            anim.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(1720)), Ui.EaseOut));
            anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Ui.Ms(2400))));
            press.BeginAnimation(TranslateTransform.YProperty, anim);
        }
        return Host(row);
    }

    /// <summary>Acceso directo en el escritorio, prendido por defecto (en una actualización, como estaba).</summary>
    UIElement DesktopShortcutRow()
    {
        desktopShortcut = new CheckBox { Style = (Style)FindResource("Toggle"), IsChecked = true };
        var label = Column(Text("Acceso directo en el escritorio", 14, 1, FontWeights.SemiBold),
            Text("Para abrirlo con doble clic. En Inicio ya está.", 12.5, 0.75));
        label.HorizontalAlignment = HorizontalAlignment.Left;
        foreach (TextBlock t in label.Children)
        {
            t.TextAlignment = TextAlignment.Left;
            t.HorizontalAlignment = HorizontalAlignment.Left;
        }
        ((TextBlock)label.Children[1]).Margin = new Thickness(0, 2, 0, 0);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(label);
        Grid.SetColumn(desktopShortcut, 1);
        grid.Children.Add(desktopShortcut);

        var row = new Border
        {
            Width = 340,
            Padding = new Thickness(18, 14, 16, 14),
            CornerRadius = new CornerRadius(14),
            Background = Alpha(0.16),
            BorderBrush = Alpha(0.26),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = Cursors.Hand,
            Child = grid,
        };
        row.MouseLeftButtonUp += (s, e) =>
        {
            if (!desktopShortcut.IsMouseOver) desktopShortcut.IsChecked = desktopShortcut.IsChecked != true;
            e.Handled = true;
        };
        row.MouseLeftButtonDown += (s, e) => e.Handled = true;   // no es arrastrar la ventana
        return row;
    }

    // ---------------------------------------------------------------- al irse

    void OnClose()
    {
        if (busy) return;
        if (installed) Finish(desktopShortcut?.IsChecked ?? true);
        else Close();
    }

    /// <summary>Guarda la elección, abre BeautyBrowser y se desvanece.</summary>
    void Finish(bool desktop)
    {
        if (finishing) return;
        finishing = true;
        try
        {
            Installer.SetDesktopShortcut(desktop);
            Installer.Launch();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "BeautyBrowser quedó instalado, pero no se pudo abrir: " + ex.Message, "BeautyBrowser");
        }
        var fade = Ui.To(0, Dur(220));
        fade.Completed += (s, e) => Close();
        root.BeginAnimation(OpacityProperty, fade);
    }

    // ---------------------------------------------------------------- piezas

    void Show(Panel step)
    {
        scene.Children.Clear();
        scene.Children.Add(step);
    }

    /// <summary>Un contenedor simple, para que Enter y Leave muevan eso y no lo de adentro (los botones animan su propia escala).</summary>
    static Grid Host(UIElement child)
    {
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Center };
        host.Children.Add(child);
        return host;
    }

    static StackPanel Column(params UIElement[] children)
    {
        var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        foreach (var child in children) panel.Children.Add(child);
        return panel;
    }

    static TextBlock Text(string text, double size, double opacity, FontWeight? weight = null, bool shadow = false)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            FontWeight = weight ?? FontWeights.Normal,
            Foreground = Alpha(opacity),
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 460,
            HorizontalAlignment = HorizontalAlignment.Center,
            LineHeight = size * 1.45,
        };
        if (shadow) block.Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 20, ShadowDepth = 2, Direction = 270, Opacity = 0.1 };
        return block;
    }

    Button Primary(string label, bool arrow)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        if (arrow)
            content.Children.Add(new Path
            {
                Data = Geometry.Parse("M 2,8 L 14,8 M 9,3 L 14,8 L 9,13"),
                Stroke = new SolidColorBrush(Color.FromRgb(0x14, 0x14, 0x14)),
                StrokeThickness = 1.6,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Width = 16,
                Height = 16,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        return new Button { Style = (Style)FindResource("Primary"), Content = content };
    }

    /// <summary>La línea chica debajo de la acción: el tamaño antes, cada paso mientras instala, "Listo" al final.</summary>
    void SetNote(string text, bool check = false, bool animate = true)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        if (check)
            line.Children.Add(new TextBlock { Text = "", FontFamily = Ui.IconFont, FontSize = 13, Foreground = Alpha(0.85), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 6, 0) });
        var label = Text(text, 12.5, 0.75);
        label.MaxWidth = 520;
        line.Children.Add(label);
        note.Child = line;
        if (animate) Enter(note, 0);
    }

    /// <summary>El título: cada letra sube desde un desenfoque, una detrás de otra (como en Beauty Shell y Arc).</summary>
    static FrameworkElement Rising(string text, double size, double startDelay, out int count)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        count = 0;
        foreach (char ch in text)
        {
            if (ch == ' ')
            {
                row.Children.Add(new Border { Width = size * 0.26 });
                continue;
            }
            var letter = new TextBlock
            {
                Text = ch.ToString(),
                FontSize = size,
                FontWeight = FontWeights.SemiBold,
                Foreground = White,
                Margin = new Thickness(0, 0, -size * 0.02, 0),
            };
            if (Motion)
            {
                var shift = new TranslateTransform(0, size * 0.45);
                var blur = new BlurEffect { Radius = 18 };
                letter.Opacity = 0;
                letter.RenderTransform = shift;
                letter.Effect = blur;
                double delay = startDelay + count * LetterMs;
                var fade = Ui.Tween(0, 1, 900, delay, Ui.Glide);
                fade.Completed += (s, e) => letter.Effect = null;
                letter.BeginAnimation(OpacityProperty, fade);
                shift.BeginAnimation(TranslateTransform.YProperty, Ui.To(0, 900, delay, Ui.Glide));
                blur.BeginAnimation(BlurEffect.RadiusProperty, Ui.To(0, 900, delay, Ui.Glide));
            }
            row.Children.Add(letter);
            count++;
        }
        return new Border
        {
            Child = row,
            Effect = new DropShadowEffect { Color = Colors.Black, BlurRadius = 24, ShadowDepth = 2, Direction = 270, Opacity = 0.12 },
        };
    }

    /// <summary>Entra desde 12 px más abajo, saliendo de un desenfoque suave.</summary>
    static void Enter(UIElement element, double delay)
    {
        if (!Motion)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;
            return;
        }
        var shift = new TranslateTransform(0, 12);
        element.RenderTransform = shift;
        element.Opacity = 0;
        var fade = Ui.Tween(0, 1, 300, delay);
        if (!(element is Panel) && element.Effect == null)
        {
            // Un desenfoque sobre un paso entero también desenfocaría los efectos de adentro: solo a elementos simples.
            var blur = new BlurEffect { Radius = 8 };
            element.Effect = blur;
            blur.BeginAnimation(BlurEffect.RadiusProperty, Ui.To(0, 300, delay));
            fade.Completed += (s, e) => { if (element.Effect == blur) element.Effect = null; };
        }
        element.BeginAnimation(OpacityProperty, fade);
        shift.BeginAnimation(TranslateTransform.YProperty, Ui.To(0, 300, delay));
    }

    /// <summary>Sube 12 px y se desvanece.</summary>
    static void Leave(UIElement element, Action then = null)
    {
        if (!Motion)
        {
            element.Opacity = 0;
            then?.Invoke();
            return;
        }
        var shift = element.RenderTransform as TranslateTransform ?? new TranslateTransform();
        element.RenderTransform = shift;
        var fade = Ui.To(0, 150);
        if (then != null) fade.Completed += (s, e) => then();
        element.BeginAnimation(OpacityProperty, fade);
        shift.BeginAnimation(TranslateTransform.YProperty, Ui.To(-12, 150));
    }

    static double Dur(double ms) => Motion ? ms : 1;
    static Task Wait(double ms) => Task.Delay(TimeSpan.FromMilliseconds(Motion ? ms : 0));

    static SolidColorBrush Alpha(double opacity)
    {
        var b = new SolidColorBrush(Color.FromArgb((byte)Math.Round(opacity * 255), 255, 255, 255));
        b.Freeze();
        return b;
    }

    void OnFrame(object sender, EventArgs e)
    {
        var now = ((RenderingEventArgs)e).RenderingTime;
        if (now == lastFrame) return;
        double dt = lastFrame == TimeSpan.Zero ? 0 : (now - lastFrame).TotalSeconds;
        lastFrame = now;
        if (Motion || dt == 0) liquid.Tick(Motion ? dt : 0);
    }

    static readonly BitmapImage Logo = LoadLogo();

    static BitmapImage LoadLogo()
    {
        var image = new BitmapImage(new Uri("pack://application:,,,/Assets/BeautyBrowser.png"));
        image.Freeze();
        return image;
    }

    static bool AppsDark
    {
        get
        {
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
    }

    static Color Hsl(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s, x = c * (1 - Math.Abs(h / 60 % 2 - 1)), m = l - c / 2;
        double r, g, b;
        if (h < 60) { r = c; g = x; b = 0; }
        else if (h < 120) { r = x; g = c; b = 0; }
        else if (h < 180) { r = 0; g = c; b = x; }
        else if (h < 240) { r = 0; g = x; b = c; }
        else if (h < 300) { r = x; g = 0; b = c; }
        else { r = c; g = 0; b = x; }
        return Color.FromRgb((byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }

    static Color Mix(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t), (byte)Math.Round(a.G + (b.G - a.G) * t), (byte)Math.Round(a.B + (b.B - a.B) * t));

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    /// <summary>Windows 11 redondea las esquinas de una ventana sin borde solo si se lo pide.</summary>
    void RoundCorners()
    {
        int round = 2;   // DWMWCP_ROUND
        try { DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int)); }
        catch (DllNotFoundException) { }
    }

    // ---------------------------------------------------------------- vista previa (sin mostrar la ventana)

    /// <summary>
    /// Dibuja una pantalla del instalador a un PNG sin abrir ninguna ventana (para revisar el diseño sin molestar).
    /// stage: "cover", "installing", "welcome0", "welcome1", "welcome2".
    /// </summary>
    public static void RenderPreview(string stage, string pngPath)
    {
        Motion = false;
        var window = new SetupWindow();
        var content = window.root;
        window.Content = null;
        content.Width = window.Width;
        content.Height = window.Height;

        window.Cover();
        switch (stage)
        {
            case "installing":
                window.actionHost.Children.Clear();
                window.actionHost.Children.Add(new Border
                {
                    Width = BarWidth, Height = 6, CornerRadius = new CornerRadius(3), Background = Alpha(0.22), VerticalAlignment = VerticalAlignment.Center,
                    Child = new Border { Background = White, CornerRadius = new CornerRadius(3), RenderTransform = new ScaleTransform(0.42, 1) },
                });
                window.close.Visibility = Visibility.Hidden;
                window.SetNote("Copiando archivos…  42 %", animate: false);
                break;
            case "welcome0": window.Welcome(0); break;
            case "welcome1": window.Welcome(1); break;
            case "welcome2": window.Welcome(2); break;
        }

        content.Measure(new Size(window.Width, window.Height));
        content.Arrange(new Rect(0, 0, window.Width, window.Height));
        content.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)window.Width, (int)window.Height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(pngPath);
        encoder.Save(file);
        window.Close();
    }
}
