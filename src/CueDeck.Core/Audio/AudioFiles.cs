using System.Text.RegularExpressions;
using NAudio.Wave;
using NLayer.NAudioSupport;

namespace CueDeck.Core.Audio;

public static class AudioFiles
{
    public static readonly string[] Extensions = [".wav", ".mp3", ".flac", ".aif", ".aiff", ".m4a"];

    /// <summary>Audio files directly in a folder, by name, with 2 before 10. A missing folder gives none.</summary>
    public static IReadOnlyList<string> InFolder(string folder)
    {
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder)
            // macOS leaves "._name.mp3" files on shared drives; they hold no sound.
            .Where(f => !Path.GetFileName(f).StartsWith('.') && Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .OrderBy(f => Regex.Replace(Path.GetFileName(f), @"\d+", m => m.Value.PadLeft(10, '0')), StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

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
