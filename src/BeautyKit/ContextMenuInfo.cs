using CefSharp;

namespace BeautyKit;

/// <summary>
/// Todo lo que hace falta para armar el menú del clic derecho.
/// Es una copia: los parámetros de CEF solo valen durante el callback.
/// </summary>
internal sealed record ContextMenuInfo(
    int X,
    int Y,
    string LinkUrl,
    string SourceUrl,
    ContextMenuMediaType MediaType,
    bool HasImageContents,
    string SelectionText,
    bool IsEditable,
    ContextMenuEditState EditState,
    string MisspelledWord,
    IReadOnlyList<string> Suggestions)
{
    public bool HasLink => !string.IsNullOrEmpty(LinkUrl);
    public bool HasSelection => !string.IsNullOrWhiteSpace(SelectionText);
    public bool IsImage => MediaType == ContextMenuMediaType.Image && !string.IsNullOrEmpty(SourceUrl);
    public bool IsVideo => MediaType == ContextMenuMediaType.Video && !string.IsNullOrEmpty(SourceUrl);
    public bool IsAudio => MediaType == ContextMenuMediaType.Audio && !string.IsNullOrEmpty(SourceUrl);
    public bool Can(ContextMenuEditState state) => EditState.HasFlag(state);
}
