using System.Text.Json;
using CueDeck.Core.Model;

namespace CueDeck.Core.Persistence;

/// <summary>
/// Keeps the last used connections for this computer in %AppData%/CueDeck/connections.json.
/// A new show, or a show file without connections, gets them. Show files still carry their own,
/// so a show moved to the cue PC keeps working.
/// </summary>
public static class ConnectionStore
{
    internal static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "connections.json");

    private sealed class Saved
    {
        public List<ObsConnectionConfig> Obs { get; set; } = [];
        public List<AtemConnectionConfig> Atem { get; set; } = [];
        public List<SongConnectionConfig> Songs { get; set; } = [];
        public List<LightConnectionConfig> Lights { get; set; } = [];
    }

    public static bool HasAny(Show show) =>
        show.ObsConnections.Count + show.AtemConnections.Count + show.SongConnections.Count + show.LightConnections.Count > 0;

    public static void Save(Show show)
    {
        try
        {
            var saved = new Saved
            {
                Obs = [.. show.ObsConnections], Atem = [.. show.AtemConnections],
                Songs = [.. show.SongConnections], Lights = [.. show.LightConnections],
            };
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(saved, ShowFile.Options));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Copies the stored connections into a show that has none.</summary>
    public static void FillIfEmpty(Show show)
    {
        if (HasAny(show) || !File.Exists(FilePath)) return;
        try
        {
            var saved = JsonSerializer.Deserialize<Saved>(File.ReadAllText(FilePath), ShowFile.Options);
            if (saved is null) return;
            foreach (var c in saved.Obs) show.ObsConnections.Add(c);
            foreach (var c in saved.Atem) show.AtemConnections.Add(c);
            foreach (var c in saved.Songs) show.SongConnections.Add(c);
            foreach (var c in saved.Lights) show.LightConnections.Add(c);
        }
        catch (JsonException) { }
        catch (IOException) { }
    }
}
