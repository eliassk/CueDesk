using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Engine;

namespace CueDeck.Core.Control;

public sealed record SongInfo(string Id, string Title, string Collection, string? Number)
{
    public string Display => Number is null ? Title : $"{Collection} {Number} · {Title}";

    public override string ToString() => Display;
}

/// <summary>
/// Drives SongPresentation through the same WebSocket actions its phone remote sends (port 4000, /ws).
/// </summary>
public sealed partial class SongPresentationClient : ObservableObject, IAsyncDisposable
{
    private readonly CancellationTokenSource _life = new();
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private ClientWebSocket? _socket;
    private Task? _loop;

    public SongPresentationClient(string name, string host, int port)
    {
        Name = name;
        Host = host;
        Port = port;
    }

    public string Name { get; }
    public string Host { get; }
    public int Port { get; }

    [ObservableProperty] private LinkStatus _status;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private IReadOnlyList<SongInfo> _songs = [];
    [ObservableProperty] private IReadOnlyList<string> _setlistNames = [];
    [ObservableProperty] private string? _liveSongId;

    private IReadOnlyDictionary<string, string> _setlistIds = new Dictionary<string, string>();
    private int _songsVersion = -1;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_life.Token));

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Ui.Post(() => Status = LinkStatus.Connecting);
                using var socket = new ClientWebSocket();
                await socket.ConnectAsync(new Uri($"ws://{Host}:{Port}/ws"), ct);
                _socket = socket;
                Ui.Post(() => { Status = LinkStatus.Connected; LastError = null; });
                await ReceiveLoopAsync(socket, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var msg = ex.Message;
                Ui.Post(() => LastError = msg);
            }
            finally
            {
                _socket = null;
            }
            Ui.Post(() => Status = LinkStatus.Failed);
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
        }
        Ui.Post(() => Status = LinkStatus.Disconnected);
    }

    private async Task ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var ms = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            ms.SetLength(0);
            WebSocketReceiveResult r;
            do
            {
                r = await socket.ReceiveAsync(buffer, ct);
                if (r.MessageType == WebSocketMessageType.Close) return;
                ms.Write(buffer, 0, r.Count);
            } while (!r.EndOfMessage);

            var msg = JsonNode.Parse(ms.ToArray());
            if (msg?["type"]?.GetValue<string>() == "state" && msg["state"] is { } state) OnState(state);
        }
    }

    private void OnState(JsonNode state)
    {
        var lists = state["savedSetlists"]?.AsArray()
            .Where(x => x is not null)
            .Select(x => (Id: x!["id"]!.GetValue<string>(), Name: x["name"]!.GetValue<string>()))
            .ToList() ?? [];
        _setlistIds = lists.GroupBy(x => x.Name).ToDictionary(g => g.Key, g => g.First().Id);
        var names = lists.Select(x => x.Name).ToList();
        var live = state["live"]?["songId"]?.GetValue<string?>();
        Ui.Post(() => { SetlistNames = names; LiveSongId = live; });

        // The song list is large; fetch it only when the server says it changed.
        var version = state["songsVersion"]?.GetValue<int>() ?? 0;
        if (version != _songsVersion)
        {
            _songsVersion = version;
            _ = RefreshSongsAsync();
        }
    }

    public async Task RefreshSongsAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            var raw = await http.GetFromJsonAsync<JsonArray>($"http://{Host}:{Port}/api/songs") ?? [];
            var songs = raw.Where(s => s is not null).Select(s => new SongInfo(
                    s!["id"]!.GetValue<string>(),
                    TitleOf(s["title"]),
                    s["collection"]?.GetValue<string>() ?? "",
                    s["number"] is { } n && n.GetValueKind() != JsonValueKind.Null ? n.ToString() : null))
                .OrderBy(s => s.Collection).ThenBy(s => int.TryParse(s.Number, out var i) ? i : int.MaxValue).ThenBy(s => s.Title)
                .ToList();
            Ui.Post(() => Songs = songs);
        }
        catch (Exception ex)
        {
            var msg = ex.Message;
            Ui.Post(() => LastError = msg);
        }
    }

    // Titles are per language, e.g. { "pl": "...", "no": "..." }.
    private static string TitleOf(JsonNode? title) => title switch
    {
        JsonObject o => o.Select(kv => kv.Value?.ToString()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "",
        JsonValue v => v.ToString(),
        _ => "",
    };

    public string? SetlistId(string name) => _setlistIds.GetValueOrDefault(name);

    public async Task SendAsync(string type, JsonObject? data = null, CancellationToken ct = default)
    {
        var socket = _socket ?? throw new InvalidOperationException($"SongPresentation \"{Name}\" is not connected.");
        var msg = data ?? new JsonObject();
        msg["type"] = type;
        var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
        await _sendLock.WaitAsync(ct);
        try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
        finally { _sendLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        if (_socket is { State: WebSocketState.Open } s)
            try { await s.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None); } catch (Exception) { }
        if (_loop is not null) try { await _loop; } catch (Exception) { }
    }
}
