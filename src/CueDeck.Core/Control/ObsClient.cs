using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Engine;

namespace CueDeck.Core.Control;

public enum LinkStatus { Disconnected, Connecting, Connected, Failed }

/// <summary>obs-websocket v5 client (OBS 28 and later). Reconnects on its own until disposed.</summary>
public sealed partial class ObsClient : ObservableObject, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonNode?>> _pending = new();
    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _loop;

    public ObsClient(string name, string host, int port, string password)
    {
        Name = name;
        Host = host;
        Port = port;
        Password = password;
    }

    public string Name { get; }
    public string Host { get; }
    public int Port { get; }
    private string Password { get; }

    [ObservableProperty] private LinkStatus _status;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private IReadOnlyList<string> _scenes = [];

    public void Start() => _loop ??= Task.Run(() => RunAsync(_life.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Ui.Post(() => Status = LinkStatus.Connecting);
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri($"ws://{Host}:{Port}"), ct);
                await HandshakeAsync(socket, ct);
                _socket = socket;
                Ui.Post(() => Status = LinkStatus.Connected);
                Ui.Post(() => LastError = null);
                var receive = ReceiveLoopAsync(socket, ct);
                _ = RefreshScenesAsync();
                await receive;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Ui.Post(() => LastError = ex.Message);
            }
            finally
            {
                _socket = null;
                foreach (var p in _pending.Values) p.TrySetException(new IOException("OBS connection lost."));
                _pending.Clear();
            }
            Ui.Post(() => Status = LinkStatus.Failed);
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
        }
        Ui.Post(() => Status = LinkStatus.Disconnected);
    }

    private async Task HandshakeAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var hello = await ReceiveAsync(socket, ct) ?? throw new IOException("OBS closed during hello.");
        var identify = new JsonObject { ["rpcVersion"] = 1, ["eventSubscriptions"] = 0 };
        if (hello["d"]?["authentication"] is { } auth)
        {
            var secret = Sha256Base64(Password + auth["salt"]!.GetValue<string>());
            identify["authentication"] = Sha256Base64(secret + auth["challenge"]!.GetValue<string>());
        }
        await SendAsync(socket, new JsonObject { ["op"] = 1, ["d"] = identify }, ct);
        var reply = await ReceiveAsync(socket, ct);
        if (reply?["op"]?.GetValue<int>() != 2)
            throw new IOException("OBS rejected the connection. Check the password.");
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        while (socket.State == WebSocketState.Open)
        {
            var msg = await ReceiveAsync(socket, ct);
            if (msg is null) return;
            if (msg["op"]?.GetValue<int>() != 7) continue;
            var d = msg["d"]!;
            if (!_pending.TryRemove(d["requestId"]!.GetValue<string>(), out var tcs)) continue;
            var status = d["requestStatus"]!;
            if (status["result"]!.GetValue<bool>()) tcs.TrySetResult(d["responseData"]);
            else tcs.TrySetException(new InvalidOperationException(
                $"OBS {d["requestType"]}: {status["comment"]?.GetValue<string>() ?? status["code"]!.ToString()}"));
        }
    }

    public async Task<JsonNode?> RequestAsync(string type, JsonObject? data = null, CancellationToken ct = default)
    {
        var socket = _socket;
        if (socket is null)
            throw new InvalidOperationException($"OBS \"{Name}\" is not connected.");
        var id = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;
        var d = new JsonObject { ["requestType"] = type, ["requestId"] = id };
        if (data is not null) d["requestData"] = data;
        await SendAsync(socket, new JsonObject { ["op"] = 6, ["d"] = d }, ct);
        return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    public async Task RefreshScenesAsync()
    {
        try
        {
            var r = await RequestAsync("GetSceneList");
            var scenes = r?["scenes"]?.AsArray().Select(s => s!["sceneName"]!.GetValue<string>()).Reverse().ToList() ?? [];
            Ui.Post(() => Scenes = scenes);
        }
        catch (Exception ex)
        {
            Ui.Post(() => LastError = ex.Message);
        }
    }

    private async Task SendAsync(ClientWebSocket socket, JsonNode msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    private static async Task<JsonNode?> ReceiveAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await socket.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, r.Count);
            if (r.EndOfMessage) break;
        }
        return JsonNode.Parse(ms.ToArray());
    }

    private static string Sha256Base64(string s) => Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        if (_socket is { State: WebSocketState.Open } s)
            try { await s.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch (Exception) { }
        if (_loop is not null) try { await _loop; } catch (Exception) { }
    }
}
