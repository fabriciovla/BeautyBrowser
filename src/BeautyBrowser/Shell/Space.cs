using System.Collections.ObjectModel;
using BeautyKit;

namespace BeautyBrowser.Shell;

/// <summary>Un grupo de pestañas (como los Spaces de Arc). Cada space recuerda su pestaña activa.</summary>
public sealed class Space(string name)
{
    public string Name { get; set; } = name;
    public ObservableCollection<BrowserTab> Tabs { get; } = [];
    public BrowserTab? ActiveTab { get; set; }
}
