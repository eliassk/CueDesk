using System.Text.Json;
using System.Text.Json.Serialization;
using CueDeck.Core.Model;

namespace CueDeck.Core.Persistence;

public static class ShowFile
{
    public const string Extension = ".cueshow";

    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Serialize(Show show) => JsonSerializer.Serialize(show, Options);

    public static Show Deserialize(string json, string? baseDirectory)
    {
        var show = JsonSerializer.Deserialize<Show>(json, Options) ?? new Show();
        show.BaseDirectory = baseDirectory;
        show.ResolveTargets();
        foreach (var c in show.ObsConnections)
            c.Password = SecretStore.Get($"obs:{c.Name}") ?? "";
        return show;
    }

    public static Show Load(string path)
    {
        var full = Path.GetFullPath(path);
        return Deserialize(File.ReadAllText(full), Path.GetDirectoryName(full));
    }

    /// <summary>Saves the show. Media paths are rewritten relative to the new show folder.</summary>
    public static void Save(Show show, string path) => Write(path, Prepare(show, path));

    /// <summary>Readies the show for its file and returns the file's text.</summary>
    public static string Prepare(Show show, string path)
    {
        var full = Path.GetFullPath(path);
        var newBase = Path.GetDirectoryName(full)!;
        foreach (var a in show.AllCuesAndPresets().OfType<AudioCue>())
        {
            if (string.IsNullOrEmpty(a.FilePath)) continue;
            var abs = show.ResolveMedia(a.FilePath);
            a.FilePath = Path.GetRelativePath(newBase, abs);
        }
        foreach (var p in show.AllCuesAndPresets().OfType<PlaylistCue>().Where(p => p.Folder.Length > 0))
            p.Folder = Path.GetRelativePath(newBase, show.ResolveMedia(p.Folder));
        show.BaseDirectory = newBase;
        foreach (var c in show.ObsConnections)
            SecretStore.Set($"obs:{c.Name}", c.Password);
        return Serialize(show);
    }

    private static readonly object WriteGate = new();

    /// <summary>Where <see cref="Write"/> keeps earlier versions of shows.</summary>
    public static string BackupFolder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "backups");

    /// <summary>Replaces the file in one step, so a crash cannot leave half a show. Keeps a copy of the old version every ten minutes.</summary>
    public static void Write(string path, string text)
    {
        lock (WriteGate)
        {
            var full = Path.GetFullPath(path);
            BackUp(full);
            var temp = full + ".tmp";
            File.WriteAllText(temp, text);
            File.Move(temp, full, overwrite: true);
        }
    }

    private static void BackUp(string full)
    {
        try
        {
            if (!File.Exists(full)) return;
            // Shows with the same name in different folders MUST NOT share backups.
            var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(full)))[..8];
            var name = $"{Path.GetFileNameWithoutExtension(full)} {id}";
            var folder = Directory.CreateDirectory(Path.Combine(BackupFolder, name));
            var copies = folder.GetFiles("*" + Extension).OrderByDescending(f => f.Name).ToList();
            var stamp = DateTime.Now;
            if (copies.Count > 0 && string.CompareOrdinal(copies[0].Name, Name(stamp.AddMinutes(-10))) > 0) return;
            File.Copy(full, Path.Combine(folder.FullName, Name(stamp)), overwrite: true);
            foreach (var old in copies.Skip(29)) old.Delete();
        }
        // Saving the show matters more than its backup.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        static string Name(DateTime t) => t.ToString("yyyy-MM-dd HH-mm-ss") + Extension;
    }
}

/// <summary>Per-user secrets (OBS passwords) stored outside show files.</summary>
public static class SecretStore
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "secrets.json");

    private static readonly object Gate = new();

    public static string? Get(string key)
    {
        lock (Gate) return Read().GetValueOrDefault(key);
    }

    public static void Set(string key, string value)
    {
        lock (Gate)
        {
            var all = Read();
            if (string.IsNullOrEmpty(value)) all.Remove(key); else all[key] = value;
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(all));
        }
    }

    private static Dictionary<string, string> Read()
    {
        try
        {
            return File.Exists(FilePath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
