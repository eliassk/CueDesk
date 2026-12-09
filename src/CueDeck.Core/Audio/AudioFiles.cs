using NAudio.Wave;
using NLayer.NAudioSupport;

namespace CueDeck.Core.Audio;

public static class AudioFiles
{
    public static readonly string[] Extensions = [".wav", ".mp3", ".flac", ".aif", ".aiff", ".m4a"];

    /// <summary>Opens a seekable reader. FLAC and M4A need Media Foundation, so Windows only.</summary>
    public static WaveStream Open(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".wav" => new WaveFileReader(path),
            ".aif" or ".aiff" => new AiffFileReader(path),
            ".mp3" => new Mp3FileReaderBase(path, wf => new Mp3FrameDecompressor(wf)),
            _ when OperatingSystem.IsWindows() => new MediaFoundationReader(path),
            _ => throw new NotSupportedException($"{ext} files play on Windows only."),
        };
    }

    public static double? ProbeLength(string path)
    {
        try
        {
            using var r = Open(path);
            return r.TotalTime.TotalSeconds;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
