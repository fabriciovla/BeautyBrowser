using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using CefSharp;
using CefSharp.Callback;
using Microsoft.UI.Dispatching;

namespace BeautyKit.DevTools;

/// <summary>
/// DevTools de una pestaña, mostradas DENTRO de la app: la interfaz de DevTools es otra
/// <see cref="BrowserTab"/> (offscreen, como cualquier página) conectada por WebSocket a
/// <see cref="DevToolsBridge"/>, que reenvía el protocolo (CDP) a la página inspeccionada.
/// </summary>
public sealed class DevToolsSession : IDisposable
{
    // Ids propios para no chocar con los de la interfaz de DevTools.
    private const int FrontendIdBase = 1_000_000;
    private const int InspectIdBase = 2_000_000;

    private readonly DevToolsBridge _bridge;
    private readonly DispatcherQueue _ui;
    private readonly Dictionary<int, int> _frontendIds = [];  // id enviado al motor → id original de la interfaz
    private readonly Channel<string> _outgoing = Channel.CreateUnbounded<string>(new() { SingleReader = true });
    private IRegistration? _observer;
    private int _nextFrontendId = FrontendIdBase;
    private int _nextInspectId = InspectIdBase;
    private (int X, int Y)? _pendingInspect;
    private bool _connected;
    private bool _disposed;

    internal DevToolsSession(BrowserEngine engine, BrowserTab inspected, DevToolsBridge bridge, DispatcherQueue ui, int x, int y)
    {
        _bridge = bridge;
        _ui = ui;
        Inspected = inspected;
        Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        _pendingInspect = (x, y);

        bridge.Register(this);
        Frontend = engine.CreateTab($"devtools://devtools/bundled/devtools_app.html?ws=127.0.0.1:{bridge.Port}/{Token}");
    }

    /// <summary>La pestaña inspeccionada.</summary>
    public BrowserTab Inspected { get; }

    /// <summary>La interfaz de DevTools (se muestra con un BrowserView como cualquier página).</summary>
    public BrowserTab Frontend { get; }

    internal string Token { get; }

    /// <summary>Muestra en el panel Elements el elemento que está en (x, y) de la página.</summary>
    public void InspectAt(int x, int y)
    {
        if (_connected) SendInspect(x, y);
        else _pendingInspect = (x, y);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _bridge.Unregister(this);
        _observer?.Dispose();
        _outgoing.Writer.TryComplete();
        Frontend.Dispose();
    }

    // ===== Conexión (corre en un hilo del pool; todo lo de CEF vuelve al hilo de UI) =====

    internal async Task RunAsync(WebSocket socket, CancellationToken stop)
    {
        _ui.TryEnqueue(OnConnected);
        var sender = SendLoopAsync(socket, stop);

        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        while (socket.State == WebSocketState.Open && !stop.IsCancellationRequested)
        {
            var result = await socket.ReceiveAsync(buffer, stop);
            if (result.MessageType == WebSocketMessageType.Close) break;
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;

            var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
            message.SetLength(0);
            _ui.TryEnqueue(() => FromFrontend(text));
        }

        _ui.TryEnqueue(() => _connected = false);
        await sender.WaitAsync(TimeSpan.FromSeconds(1)).ContinueWith(_ => { });
    }

    private async Task SendLoopAsync(WebSocket socket, CancellationToken stop)
    {
        await foreach (var text in _outgoing.Reader.ReadAllAsync(stop))
        {
            if (socket.State != WebSocketState.Open) break;
            await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, endOfMessage: true, stop);
        }
    }

    private void OnConnected()
    {
        if (_disposed) return;
        _connected = true;
        _observer ??= Inspected.DevToolsHost()?.AddDevToolsMessageObserver(new Observer(this));

        // Damos tiempo a que la interfaz cargue el documento antes de señalar el elemento.
        if (_pendingInspect is { } point)
        {
            _pendingInspect = null;
            _ = Task.Delay(1500).ContinueWith(_ => _ui.TryEnqueue(() => SendInspect(point.X, point.Y)));
        }
    }

    // ===== Interfaz de DevTools → página =====

    private void FromFrontend(string json)
    {
        if (_disposed || JsonNode.Parse(json) is not JsonObject message) return;

        if (message["id"]?.GetValue<int>() is { } id)
        {
            var mapped = _nextFrontendId++;
            _frontendIds[mapped] = id;
            message["id"] = mapped;
        }
        Inspected.DevToolsHost()?.SendDevToolsMessage(message.ToJsonString());
    }

    // ===== Página → interfaz de DevTools =====

    private void FromBackend(string json)
    {
        if (_disposed || JsonNode.Parse(json) is not JsonObject message) return;

        if (message["id"]?.GetValue<int>() is not { } id)
        {
            _outgoing.Writer.TryWrite(json); // evento: va tal cual
            return;
        }

        if (_frontendIds.Remove(id, out var original))
        {
            message["id"] = original;
            _outgoing.Writer.TryWrite(message.ToJsonString());
        }
        else if (id >= InspectIdBase && message["result"]?["backendNodeId"]?.GetValue<int>() is { } nodeId)
        {
            // Mismo evento que manda Chromium cuando elegís un elemento con el inspector.
            _outgoing.Writer.TryWrite(new JsonObject
            {
                ["method"] = "Overlay.inspectNodeRequested",
                ["params"] = new JsonObject { ["backendNodeId"] = nodeId },
            }.ToJsonString());
        }
        // Otras respuestas son de otros clientes del protocolo: no son para esta interfaz.
    }

    private void SendInspect(int x, int y)
    {
        var request = new JsonObject
        {
            ["id"] = _nextInspectId++,
            ["method"] = "DOM.getNodeForLocation",
            ["params"] = new JsonObject { ["x"] = x, ["y"] = y, ["includeUserAgentShadowDOM"] = false },
        };
        Inspected.DevToolsHost()?.SendDevToolsMessage(request.ToJsonString());
    }

    private sealed class Observer(DevToolsSession session) : IDevToolsMessageObserver
    {
        public bool OnDevToolsMessage(IBrowser browser, Stream message)
        {
            using var reader = new StreamReader(message, Encoding.UTF8);
            var text = reader.ReadToEnd();
            if (session._ui.HasThreadAccess) session.FromBackend(text);
            else session._ui.TryEnqueue(() => session.FromBackend(text));
            return true;
        }

        public void OnDevToolsMethodResult(IBrowser browser, int messageId, bool success, Stream result) { }
        public void OnDevToolsEvent(IBrowser browser, string method, Stream parameters) { }
        public void OnDevToolsAgentAttached(IBrowser browser) { }
        public void OnDevToolsAgentDetached(IBrowser browser) { }
        public void Dispose() { }
    }
}
