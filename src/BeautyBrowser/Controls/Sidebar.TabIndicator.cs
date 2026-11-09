using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Point = Windows.Foundation.Point;

namespace BeautyBrowser.Controls;

/// <summary>
/// La tarjeta blanca de la pestaña activa (<c>TabIndicator</c> en Sidebar.xaml). No la pinta el ListViewItem:
/// está detrás de la lista y se desliza hasta la pestaña que elegís. Se mueve desde la composición,
/// pegada al scroll de la lista, así que al scrollear no se atrasa.
/// </summary>
public sealed partial class Sidebar
{
    private static readonly TimeSpan IndicatorSlide = TimeSpan.FromMilliseconds(280);

    private Compositor? _compositor;
    private Visual? _indicatorVisual;
    private CompositionPropertySet? _indicatorProps;  // "Y": arriba de la tarjeta, en coordenadas del contenido (sin scroll)
    private CompositionEasingFunction? _indicatorEase;
    private ScrollViewer? _tabScroll;

    private float _indicatorTarget = float.NaN;
    private bool _indicatorShown;
    private bool _indicatorSnapNext = true;          // la próxima vez se ubica sin animar (al abrir o cambiar de space)

    private void TabList_Loaded(object sender, RoutedEventArgs e)
    {
        if (_indicatorVisual is not null) return;

        _tabScroll = FindDescendant<ScrollViewer>(TabList);

        // Lo que se sale del área de la lista (pestaña scrolleada fuera de vista) no se dibuja.
        var hostVisual = ElementCompositionPreview.GetElementVisual(TabIndicatorHost);
        var c = _compositor = hostVisual.Compositor;
        hostVisual.Clip = c.CreateInsetClip(0, 0, 0, 0);

        ElementCompositionPreview.SetIsTranslationEnabled(TabIndicator, true);
        _indicatorVisual = ElementCompositionPreview.GetElementVisual(TabIndicator);
        _indicatorVisual.Opacity = 0;

        // Posición = Y propia (animable) + desplazamiento del scroll de la lista.
        _indicatorProps = c.CreatePropertySet();
        _indicatorProps.InsertScalar("Y", 0);
        var translation = c.CreateExpressionAnimation(_tabScroll is not null
            ? "Vector3(0, props.Y + scroll.Translation.Y, 0)"
            : "Vector3(0, props.Y, 0)");
        translation.SetReferenceParameter("props", _indicatorProps);
        if (_tabScroll is not null)
            translation.SetReferenceParameter("scroll", ElementCompositionPreview.GetScrollViewerManipulationPropertySet(_tabScroll));
        _indicatorVisual.StartAnimation("Translation", translation);

        _indicatorEase = c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.9f), new Vector2(0.25f, 1f));

        // Cualquier cambio de layout (pestaña nueva, una que se cierra, resize) reubica la tarjeta.
        TabList.LayoutUpdated += (_, _) => PlaceTabIndicator(animate: true);
        PlaceTabIndicator(animate: false);
    }

    /// <summary>Lleva la tarjeta a la pestaña seleccionada (o la esconde si no hay ninguna en la lista).</summary>
    private void PlaceTabIndicator(bool animate)
    {
        if (_indicatorVisual is null || _indicatorProps is null || _compositor is null) return;

        if (TabList.SelectedItem is not { } item)
        {
            HideTabIndicator();
            return;
        }
        if (TabList.ContainerFromItem(item) is not ListViewItem container || container.ActualHeight <= 0)
            return; // todavía no está en pantalla: lo reintenta el próximo LayoutUpdated

        if (TabIndicator.Height != container.ActualHeight) TabIndicator.Height = container.ActualHeight;

        // Arriba de la pestaña en coordenadas del contenido (se le suma el scroll actual para sacarlo).
        var top = container.TransformToVisual(TabIndicatorHost).TransformPoint(new Point(0, 0)).Y;
        var y = (float)(top + (_tabScroll?.VerticalOffset ?? 0));

        var appearing = !_indicatorShown;
        if (!appearing && Math.Abs(y - _indicatorTarget) < 0.5f) return;
        _indicatorTarget = y;

        if (animate && !appearing && !_indicatorSnapNext)
        {
            var slide = _compositor.CreateScalarKeyFrameAnimation();
            slide.InsertKeyFrame(1, y, _indicatorEase);
            slide.Duration = IndicatorSlide;
            _indicatorProps.StartAnimation("Y", slide);
        }
        else
        {
            _indicatorProps.StopAnimation("Y");
            _indicatorProps.InsertScalar("Y", y);
        }
        _indicatorSnapNext = false;

        if (appearing)
        {
            _indicatorShown = true;
            FadeTabIndicator(1);
        }
    }

    private void HideTabIndicator()
    {
        if (!_indicatorShown) return;
        _indicatorShown = false;
        _indicatorTarget = float.NaN;
        FadeTabIndicator(0);
    }

    private void FadeTabIndicator(float to)
    {
        if (_compositor is null || _indicatorVisual is null) return;
        var fade = _compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(1, to);
        fade.Duration = TimeSpan.FromMilliseconds(140);
        _indicatorVisual.StartAnimation("Opacity", fade);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } found) return found;
        }
        return null;
    }
}
