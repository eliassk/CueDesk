using System.Collections.Concurrent;
using System.Collections.ObjectModel;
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

    /// <summary>Films and sounds in the scene on air. It changes on the UI thread only.</summary>
    public ObservableCollection<ObsMedia> Media { get; } = [];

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
                using var polling = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _ = PollMediaAsync(polling.Token);
                try { await receive; }
                finally { polling.Cancel(); }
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
                Ui.Post(Media.Clear);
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

    /// <summary>Runs a media action on an input: PLAY, PAUSE or RESTART.</summary>
    public Task MediaAsync(string input, string action, CancellationToken ct = default) =>
        RequestAsync("TriggerMediaInputAction",
            new() { ["inputName"] = input, ["mediaAction"] = "OBS_WEBSOCKET_MEDIA_INPUT_ACTION_" + action }, ct);

    /// <summary>Moves a film to a position. A film that has ended starts again first.</summary>
    public async Task SeekMediaAsync(string input, double seconds, CancellationToken ct = default)
    {
        var status = await RequestAsync("GetMediaInputStatus", new() { ["inputName"] = input }, ct);
        if (status?["mediaState"]?.GetValue<string>() is not ("OBS_MEDIA_STATE_PLAYING" or "OBS_MEDIA_STATE_PAUSED"))
        {
            await MediaAsync(input, "RESTART", ct);
            // OBS ignores the cursor until the file is open.
            await Task.Delay(300, ct);
        }
        await RequestAsync("SetMediaInputCursor",
            new() { ["inputName"] = input, ["mediaCursor"] = (long)(Math.Max(0, seconds) * 1000) }, ct);
    }

    private async Task PollMediaAsync(CancellationToken ct)
    {
        for (var round = 1; !ct.IsCancellationRequested; round++)
        {
            // Scenes can be added or renamed in OBS at any time.
            if (round % 6 == 0) await RefreshScenesAsync();
            try
            {
                var scene = (await RequestAsync("GetCurrentProgramScene", null, ct))?["currentProgramSceneName"]?.GetValue<string>();
                var found = new List<(string Input, double Position, double Length, bool Playing)>();
                if (scene is not null)
                {
                    var inputs = new List<string>();
                    await FindMediaAsync("GetSceneItemList", scene, inputs, 0, ct);
                    foreach (var input in inputs.Distinct())
                    {
                        var s = await RequestAsync("GetMediaInputStatus", new() { ["inputName"] = input }, ct);
                        // Both times are null while nothing is loaded.
                        found.Add((input, (s?["mediaCursor"]?.GetValue<double>() ?? 0) / 1000, (s?["mediaDuration"]?.GetValue<double>() ?? 0) / 1000,
                            s?["mediaState"]?.GetValue<string>() == "OBS_MEDIA_STATE_PLAYING"));
                    }
                }
                Ui.Post(() =>
                {
                    if (!ct.IsCancellationRequested) ShowMedia(found);
                });
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception) { /* The next round tries again; a lost link ends in the receive loop. */ }
            try { await Task.Delay(500, ct); } catch (OperationCanceledException) { return; }
        }
    }

    private async Task FindMediaAsync(string request, string scene, List<string> inputs, int depth, CancellationToken ct)
    {
        var items = (await RequestAsync(request, new() { ["sceneName"] = scene }, ct))?["sceneItems"]?.AsArray();
        foreach (var item in items ?? [])
        {
            if (item?["sceneItemEnabled"]?.GetValue<bool>() != true || item["sourceName"]?.GetValue<string>() is not { } name) continue;
            if (item["inputKind"]?.GetValue<string>() is "ffmpeg_source" or "vlc_source") inputs.Add(name);
            else if (depth < 3 && item["sourceType"]?.GetValue<string>() == "OBS_SOURCE_TYPE_SCENE")
                await FindMediaAsync(item["isGroup"]?.GetValue<bool>() == true ? "GetGroupSceneItemList" : "GetSceneItemList", name, inputs, depth + 1, ct);
        }
    }

    private void ShowMedia(List<(string Input, double Position, double Length, bool Playing)> found)
    {
        for (var i = Media.Count - 1; i >= 0; i--)
            if (found.All(f => f.Input != Media[i].Input)) Media.RemoveAt(i);
        foreach (var f in found)
        {
            var m = Media.FirstOrDefault(x => x.Input == f.Input);
            if (m is null) Media.Add(m = new ObsMedia(this, f.Input));
            m.Length = f.Length;
            m.Position = f.Position;
            m.IsPlaying = f.Playing;
        }
    }

    public async Task RefreshScenesAsync()
    {
        try
        {
            var r = await RequestAsync("GetSceneList");
            var scenes = r?["scenes"]?.AsArray().Select(s => s!["sceneName"]!.GetValue<string>()).Reverse().ToList() ?? [];
            Ui.Post(() =>
            {
                if (!Scenes.SequenceEqual(scenes)) Scenes = scenes;
            });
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
