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

    public async Task RunAsync(LightCue cue, CancellationToken ct)
    {
        var pb = cue.Playback;
        if (Protocol == LightProtocol.Osc)
        {
            var packet = cue.Action switch
            {
                LightAction.Go => Osc($"/pb/{pb}/go"),
                LightAction.Activate => Osc($"/pb/{pb}", 1f),
                LightAction.Release => Osc($"/pb/{pb}/release"),
                LightAction.Pause => Osc($"/pb/{pb}/pause"),
                LightAction.SetLevel => Osc($"/pb/{pb}", (float)Math.Clamp(cue.Level / 100.0, 0, 1)),
                LightAction.Back => throw new NotSupportedException("Back works only with Ethernet Remote Control."),
                _ => throw new ArgumentOutOfRangeException(nameof(cue)),
            };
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
                LightAction.SetLevel => string.Create(CultureInfo.InvariantCulture, $"{pb},{Math.Clamp(cue.Level, 0, 100):0}L"),
                LightAction.Pause => throw new NotSupportedException("Pause works only with OSC."),
                _ => throw new ArgumentOutOfRangeException(nameof(cue)),
            };
            await _udp.SendAsync(Encoding.ASCII.GetBytes(cmd), Host, RemotePort, ct);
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
