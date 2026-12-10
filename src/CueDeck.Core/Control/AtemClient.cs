using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CueDeck.Core.Engine;
using CueDeck.Core.Model;

namespace CueDeck.Core.Control;

/// <summary>
/// Minimal ATEM switcher client over the UDP control protocol (port 9910).
/// Covers program/preview input, cut and auto, plus input names and program tally.
/// </summary>
public sealed partial class AtemClient : ObservableObject, IAsyncDisposable
{
    private const int Port = 9910;
    private const byte FlagReliable = 0x01;
    private const byte FlagHello = 0x02;
    private const byte FlagAck = 0x10;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly CancellationTokenSource _life = new();
    private readonly object _sendGate = new();
    private UdpClient? _udp;
    private ushort _session;
    private ushort _localId;
    private DateTime _lastReceived;
    private Task? _loop;
    private volatile bool _connected;

    public AtemClient(string name, string host)
    {
        Name = name;
        Host = host;
    }

    public string Name { get; }
    public string Host { get; }

    [ObservableProperty] private LinkStatus _status;
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private string? _productName;
    [ObservableProperty] private int _programInput = -1;
    [ObservableProperty] private int _previewInput = -1;

    public void Start() => _loop ??= Task.Run(() => RunAsync(_life.Token));

    public void SetProgram(int source, int me = 0) => SendCommand("CPgI", SourceData(source, me));
    public void SetPreview(int source, int me = 0) => SendCommand("CPvI", SourceData(source, me));
    public void Cut(int me = 0) => SendCommand("DCut", [(byte)me, 0, 0, 0]);
    public void Auto(int me = 0) => SendCommand("DAut", [(byte)me, 0, 0, 0]);

    /// <summary>Routes a source to an AUX output. <paramref name="aux"/> counts from 0.</summary>
    public void SetAux(int aux, int source) =>
        SendCommand("CAuS", [1, (byte)aux, (byte)(source >> 8), (byte)source]);

    private static byte[] SourceData(int source, int me)
    {
        var d = new byte[4];
        d[0] = (byte)me;
        BinaryPrimitives.WriteUInt16BigEndian(d.AsSpan(2), (ushort)source);
        return d;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Ui.Post(() => Status = LinkStatus.Connecting);
                using var udp = new UdpClient();
                udp.Connect(Host, Port);
                _udp = udp;
                _localId = 0;
                _session = 0x53AB;
                SendRaw(Header(FlagHello, 20, _session, 0, 0), [0x01, 0, 0, 0, 0, 0, 0, 0]);
                _lastReceived = DateTime.UtcNow;

                while (!ct.IsCancellationRequested)
                {
                    var receive = udp.ReceiveAsync(ct).AsTask();
                    var done = await Task.WhenAny(receive, Task.Delay(500, ct));
                    if (done == receive) Handle(receive.Result.Buffer);
                    if (DateTime.UtcNow - _lastReceived > Timeout)
                        throw new IOException(_connected ? "ATEM stopped answering." : "No answer from the ATEM.");
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Ui.Post(() => LastError = ex.Message);
            }
            _udp = null;
            _connected = false;
            Ui.Post(() => Status = LinkStatus.Failed);
            try { await Task.Delay(2000, ct); } catch (OperationCanceledException) { break; }
        }
        Ui.Post(() => Status = LinkStatus.Disconnected);
    }

    private void Handle(byte[] p)
    {
        if (p.Length < 12) return;
        _lastReceived = DateTime.UtcNow;
        var flags = (byte)(p[0] >> 3);
        var session = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2));
        var remoteId = BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(10));

        if ((flags & FlagHello) != 0)
        {
            if (p.Length > 12 && p[12] == 0x03) throw new IOException("ATEM has no free connection slots.");
            _session = session;
            SendRaw(Header(FlagAck, 12, _session, 0, 0), []);
            return;
        }

        _session = session;
        if ((flags & FlagReliable) != 0)
            SendRaw(Header(FlagAck, 12, _session, remoteId, 0), []);

        if (!_connected && (flags & FlagReliable) != 0)
        {
            _connected = true;
            Ui.Post(() => Status = LinkStatus.Connected);
            Ui.Post(() => LastError = null);
        }

        ParseCommands(p.AsSpan(12));
    }

    private void ParseCommands(ReadOnlySpan<byte> data)
    {
        while (data.Length >= 8)
        {
            var len = BinaryPrimitives.ReadUInt16BigEndian(data);
            if (len < 8 || len > data.Length) return;
            var name = Encoding.ASCII.GetString(data.Slice(4, 4));
            var body = data.Slice(8, len - 8);
            switch (name)
            {
                case "_pin" when body.Length > 0:
                    var product = Encoding.ASCII.GetString(body).TrimEnd('\0');
                    Ui.Post(() => ProductName = product);
                    break;
                case "PrgI" when body.Length >= 4 && body[0] == 0:
                    int pgm = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
                    Ui.Post(() => ProgramInput = pgm);
                    break;
                case "PrvI" when body.Length >= 4 && body[0] == 0:
                    int pvw = BinaryPrimitives.ReadUInt16BigEndian(body[2..]);
                    Ui.Post(() => PreviewInput = pvw);
                    break;
                case "InPr" when body.Length >= 22:
                    var id = BinaryPrimitives.ReadUInt16BigEndian(body);
                    var longName = Encoding.ASCII.GetString(body.Slice(2, 20)).TrimEnd('\0');
                    if (longName.Length > 0) AtemSources.SetName(id, longName);
                    break;
            }
            data = data[len..];
        }
    }

    private void SendCommand(string name, byte[] payload)
    {
        if (_udp is null || !_connected)
            throw new InvalidOperationException($"ATEM \"{Name}\" is not connected.");
        var cmd = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt16BigEndian(cmd, (ushort)cmd.Length);
        Encoding.ASCII.GetBytes(name, cmd.AsSpan(4));
        payload.CopyTo(cmd, 8);
        lock (_sendGate)
        {
            _localId = (ushort)((_localId + 1) & 0x7FFF);
            SendRaw(Header(FlagReliable, (ushort)(12 + cmd.Length), _session, 0, _localId), cmd);
        }
    }

    private static byte[] Header(byte flags, ushort length, ushort session, ushort ackId, ushort localId)
    {
        var h = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(h, (ushort)((flags << 11) | (length & 0x07FF)));
        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(2), session);
        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(4), ackId);
        BinaryPrimitives.WriteUInt16BigEndian(h.AsSpan(10), localId);
        return h;
    }

    private void SendRaw(byte[] header, byte[] payload)
    {
        var packet = new byte[header.Length + payload.Length];
        header.CopyTo(packet, 0);
        payload.CopyTo(packet, header.Length);
        _udp?.Send(packet, packet.Length);
    }

    public async ValueTask DisposeAsync()
    {
        _life.Cancel();
        if (_loop is not null) try { await _loop; } catch (Exception) { }
    }
}
