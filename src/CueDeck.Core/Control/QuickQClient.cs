using System.Buffers.Binary;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Model;

namespace CueDeck.Core.Control;

/// <summary>
/// Triggers ChamSys QuickQ playbacks. OSC goes to UDP 8000, Ethernet Remote Control to UDP 6553.
/// Both ports are fixed on the console. The console MUST have the protocol enabled in
/// Settings, Network, Protocols. Neither protocol confirms delivery.
/// </summary>
public sealed partial class QuickQClient : ObservableObject, IDisposable
{
    private const int OscPort = 8000;
    private const int RemotePort = 6553;

    /// <summary>Test hook. MUST stay null in the app.</summary>
    internal int? RemotePortOverride { get; init; }
    private int RemoteTarget => RemotePortOverride ?? RemotePort;

    private readonly UdpClient _udp = new();

    public QuickQClient(string name, string host, LightProtocol protocol)
    {
        Name = name;
        Host = host;
        Protocol = protocol;
        Status = LinkStatus.Connected;
    }

    public string Name { get; }
    public string Host { get; }
    public LightProtocol Protocol { get; }

    // UDP has no handshake, so this only shows the link is set up.
    [ObservableProperty] private LinkStatus _status;
    [ObservableProperty] private string? _lastError;

    // Last level CueDeck sent per playback, in percent. A fade with no start level starts here.
    private readonly Dictionary<int, double> _levels = new();

    /// <summary>Frames per second for software fades.</summary>
    internal const int FadeRate = 30;

    public async Task RunAsync(LightCue cue, CancellationToken ct)
    {
        var pb = cue.Playback;
        switch (cue.Action)
        {
            case LightAction.SetLevel:
                await SendLevelAsync(pb, cue.Level, ct);
                return;
            case LightAction.FadeLevel:
                await FadeAsync(pb, cue.FadeFrom ?? _levels.GetValueOrDefault(pb), cue.Level, cue.FadeTime, ct);
                return;
        }

        if (Protocol == LightProtocol.Osc)
        {
            var packet = cue.Action switch
            {
                LightAction.Go => Osc($"/pb/{pb}/go"),
                LightAction.Activate => Osc($"/pb/{pb}", 1f),
                LightAction.Release => Osc($"/pb/{pb}/release"),
                LightAction.Pause => Osc($"/pb/{pb}/pause"),
                LightAction.FlashOn => Osc($"/pb/{pb}/flash", 1f),
                LightAction.FlashOff => Osc($"/pb/{pb}/flash", 0f),
                LightAction.JumpToCue => Osc($"/pb/{pb}/{CueNumberText(cue.CueNumber)}"),
                LightAction.Back => throw new NotSupportedException("Back works only with Ethernet Remote Control."),
                _ => throw new ArgumentOutOfRangeException(nameof(cue)),
            };
            if (cue.Action == LightAction.Activate) _levels[pb] = 100;
            if (cue.Action == LightAction.Release) _levels[pb] = 0;
            await _udp.SendAsync(packet, Host, OscPort, ct);
        }
        else
        {
            var cmd = cue.Action switch
            {
                LightAction.Go => $"{pb}G",
                LightAction.Activate => $"{pb}A",
                LightAction.Release => $"{pb}R",
                LightAction.Back => $"{pb}S",
                LightAction.JumpToCue => $"{pb},{CueNumberText(cue.CueNumber)}J",
                LightAction.Pause or LightAction.FlashOn or LightAction.FlashOff =>
                    throw new NotSupportedException($"{cue.Action} works only with OSC."),
                _ => throw new ArgumentOutOfRangeException(nameof(cue)),
            };
            await _udp.SendAsync(Encoding.ASCII.GetBytes(cmd), Host, RemoteTarget, ct);
        }
    }

    private static string CueNumberText(string n) =>
        double.TryParse(n.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0
            ? v.ToString("0.###", CultureInfo.InvariantCulture)
            : throw new InvalidOperationException($"\"{n}\" is not a cue number.");

    private async Task SendLevelAsync(int pb, double percent, CancellationToken ct)
    {
        percent = Math.Clamp(percent, 0, 100);
        _levels[pb] = percent;
        if (Protocol == LightProtocol.Osc)
            await _udp.SendAsync(Osc($"/pb/{pb}", (float)(percent / 100)), Host, OscPort, ct);
        else
            await _udp.SendAsync(Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{pb},{percent:0}L")), Host, RemoteTarget, ct);
    }

    /// <summary>
    /// Moves the playback fader from one level to another in steps. The console has no fade-time
    /// command, so CueDeck sends the levels itself. A stop leaves the fader where it got to.
    /// </summary>
    private async Task FadeAsync(int pb, double from, double to, double seconds, CancellationToken ct)
    {
        var steps = Math.Max(1, (int)Math.Round(seconds * FadeRate));
        var start = DateTime.UtcNow;
        for (var i = 1; i <= steps; i++)
        {
            await SendLevelAsync(pb, from + (to - from) * i / steps, ct);
            if (i == steps) break;
            var due = start + TimeSpan.FromSeconds(seconds * i / steps);
            var wait = due - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
        }
    }

    /// <summary>Builds an OSC 1.0 message with an optional float argument.</summary>
    internal static byte[] Osc(string address, float? value = null)
    {
        using var ms = new MemoryStream();
        WritePadded(ms, address);
        WritePadded(ms, value is null ? "," : ",f");
        if (value is { } v)
        {
            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteSingleBigEndian(b, v);
            ms.Write(b);
        }
        return ms.ToArray();
    }

    private static void WritePadded(Stream s, string text)
    {
        var bytes = Encoding.ASCII.GetBytes(text);
        s.Write(bytes);
        // OSC strings end with a NUL and pad to a multiple of 4 bytes.
        var pad = 4 - bytes.Length % 4;
        for (var i = 0; i < pad; i++) s.WriteByte(0);
    }

    public void Dispose() => _udp.Dispose();
}
