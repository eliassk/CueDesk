using System.IO.Compression;
using CueDeck.Core.Model;

namespace CueDeck.Core.Persistence;

/// <summary>
/// A single-file show bundle (zip): the show plus every audio file it uses, for moving
/// a show planned on one computer to the show PC.
/// </summary>
public static class ShowPackage
{
    public const string Extension = ".cuedeck";
    private const string ShowEntry = "show" + ShowFile.Extension;

    /// <summary>Writes the package. Returns the media files that were missing and left out.</summary>
    public static IReadOnlyList<string> Export(Show show, string packagePath)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(ShowFile.Serialize(show))!;
        var missing = new List<string>();
        var used = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (File.Exists(packagePath)) File.Delete(packagePath);
        using var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create);

        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string AddFolder(string src)
        {
            src = Path.TrimEndingDirectorySeparator(src);
            if (folders.TryGetValue(src, out var entry)) return entry;
            var files = Audio.AudioFiles.InFolder(src);
            if (files.Count == 0) missing.Add(src);
            entry = UniqueEntry(folders.Values.Concat(used.Values), Path.GetFileName(src));
            folders[src] = entry;
            foreach (var f in files) zip.CreateEntryFromFile(f, $"{entry}/{Path.GetFileName(f)}", CompressionLevel.NoCompression);
            return entry;
        }

        // Rewrites audio paths in the JSON copy only; the open show keeps its own paths.
        void Rewrite(System.Text.Json.Nodes.JsonArray? cues)
        {
            foreach (var node in cues ?? [])
            {
                if (node is null) continue;
                if (node["type"]?.GetValue<string>() == "audio" && node["filePath"]?.GetValue<string>() is { Length: > 0 } rel)
                {
                    var src = show.ResolveMedia(rel);
                    if (!File.Exists(src))
                    {
                        missing.Add(src);
                        continue;
                    }
                    if (!used.TryGetValue(src, out var entry))
                    {
                        entry = UniqueEntry(used.Values.Concat(folders.Values), Path.GetFileName(src));
                        used[src] = entry;
                        zip.CreateEntryFromFile(src, entry, CompressionLevel.NoCompression);
                    }
                    node["filePath"] = entry;
                }
                if (node["type"]?.GetValue<string>() == "playlist" && node["folder"]?.GetValue<string>() is { Length: > 0 } folder)
                    node["folder"] = AddFolder(show.ResolveMedia(folder));
                Rewrite(node["children"] as System.Text.Json.Nodes.JsonArray);
            }
        }

        Rewrite(json["cues"] as System.Text.Json.Nodes.JsonArray);
        foreach (var preset in json["presets"] as System.Text.Json.Nodes.JsonArray ?? [])
            Rewrite(preset?["cues"] as System.Text.Json.Nodes.JsonArray);
        using (var w = new StreamWriter(zip.CreateEntry(ShowEntry).Open()))
            w.Write(json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return missing;
    }

    /// <summary>Unpacks into <paramref name="folder"/> and returns the path of the show file there.</summary>
    public static string Import(string packagePath, string folder)
    {
        Directory.CreateDirectory(folder);
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        using var zip = ZipFile.OpenRead(packagePath);
        if (zip.GetEntry(ShowEntry) is null) throw new InvalidDataException("This is not a CueDeck show package.");
        foreach (var e in zip.Entries)
        {
            var target = Path.GetFullPath(Path.Combine(folder, e.FullName));
            // Entries MUST stay inside the chosen folder.
            if (!target.StartsWith(root, StringComparison.Ordinal)) throw new InvalidDataException($"Unsafe path in package: {e.FullName}");
            if (e.FullName.EndsWith('/')) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            e.ExtractToFile(target, overwrite: true);
        }
        var name = Path.GetFileNameWithoutExtension(packagePath);
        var showPath = Path.Combine(folder, name + ShowFile.Extension);
        File.Move(Path.Combine(folder, ShowEntry), showPath, overwrite: true);
        return showPath;
    }

    private static string UniqueEntry(IEnumerable<string> taken, string fileName)
    {
        var set = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var entry = "media/" + fileName;
        for (var i = 2; set.Contains(entry); i++)
            entry = $"media/{Path.GetFileNameWithoutExtension(fileName)}-{i}{Path.GetExtension(fileName)}";
        return entry;
    }
}
