using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using CueDeck.Core.Persistence;

namespace CueDeck.App.Update;

/// <summary>Looks for a newer release on GitHub and, when the operator agrees, replaces this program with it.</summary>
public sealed class Updater
{
    private const string AfterFlag = "--after";

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "update.json");

    private sealed record Settings(string? Skipped);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public Updater()
    {
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CueDeck", Current.ToString()));
    }

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    /// <summary>Builds made by hand have no version, so they never ask for updates on their own.</summary>
    public static bool IsRelease => Current.Major > 0;

    public async Task<UpdateInfo?> FindAsync(bool evenIfSkipped)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var response = await _http.GetAsync(UpdateFeed.LatestUrl, timeout.Token);
        // No release has been published yet.
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        var found = UpdateFeed.Newer(await response.Content.ReadAsStringAsync(timeout.Token), Current, UpdateFeed.AssetName);
        return !evenIfSkipped && found?.Version.ToString() == Load().Skipped ? null : found;
    }

    public static void Skip(UpdateInfo update)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(new Settings(update.Version.ToString())));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath)) return JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) ?? new(null);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new(null);
    }

    /// <summary>Downloads and checks the new version, then puts it in this program's place. The old one stays as ".old".</summary>
    public async Task InstallAsync(UpdateInfo update)
    {
        var program = ProgramPath();
        // Checked before the download, so a bare program on the Mac changes nothing.
        var bundle = OperatingSystem.IsMacOS()
            ? BundlePath(program) ?? throw new InvalidOperationException("Only CueDeck.app can update itself. Download it from the release page.")
            : null;
        var bytes = await _http.GetByteArrayAsync(update.DownloadUrl);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(update.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The download is damaged. Nothing was changed.");
        if (bundle is not null)
        {
            ReplaceBundle(bundle, program, bytes);
            return;
        }

        var fresh = program + ".new";
        var old = program + ".old";
        using (var zip = new ZipArchive(new MemoryStream(bytes)))
        {
            var entry = zip.GetEntry(OperatingSystem.IsWindows() ? "CueDeck.exe" : "CueDeck")
                        ?? throw new InvalidDataException("The download holds no CueDeck program.");
            entry.ExtractToFile(fresh, overwrite: true);
        }
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(fresh, File.GetUnixFileMode(program));

        // A running program cannot be overwritten on Windows, but it can be renamed.
        File.Move(program, old, overwrite: true);
        try
        {
            File.Move(fresh, program);
        }
        catch
        {
            File.Move(old, program);
            throw;
        }
    }

    /// <summary>Starts the installed version. It waits for this one to close, because they share a port.</summary>
    public static void StartNew(string? showPath)
    {
        var start = new ProcessStartInfo(ProgramPath()) { UseShellExecute = false };
        start.ArgumentList.Add(AfterFlag);
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        if (showPath is not null) start.ArgumentList.Add(showPath);
        Process.Start(start);
    }

    /// <summary>Waits for the version being replaced to close. Returns the arguments without the update ones.</summary>
    public static string[] WaitForOld(string[] args)
    {
        if (args is not [AfterFlag, var id, .. var rest]) return args;
        try
        {
            if (int.TryParse(id, out var pid)) Process.GetProcessById(pid).WaitForExit(15000);
        }
        catch (ArgumentException) { /* It has closed already. */ }
        return rest;
    }

    /// <summary>Puts the downloaded CueDeck.app in place of this one.</summary>
    /// <remarks>The whole bundle MUST be replaced: a new program in the old bundle breaks its signature.</remarks>
    private static void ReplaceBundle(string bundle, string program, byte[] bytes)
    {
        var parent = Path.GetDirectoryName(bundle)!;
        var fresh = Path.Combine(parent, ".CueDeck.app.new");
        var old = Path.Combine(parent, ".CueDeck.app.old");
        foreach (var leftover in new[] { fresh, old })
            if (Directory.Exists(leftover)) Directory.Delete(leftover, recursive: true);

        ZipFile.ExtractToDirectory(new MemoryStream(bytes), fresh);
        var app = Path.Combine(fresh, "CueDeck.app");
        var exe = Path.Combine(app, "Contents", "MacOS", "CueDeck");
        if (!File.Exists(exe))
        {
            Directory.Delete(fresh, recursive: true);
            throw new InvalidDataException("The download holds no CueDeck app.");
        }
        File.SetUnixFileMode(exe, File.GetUnixFileMode(program));

        Directory.Move(bundle, old);
        try
        {
            Directory.Move(app, bundle);
        }
        catch
        {
            Directory.Move(old, bundle);
            throw;
        }
        Directory.Delete(fresh, recursive: true);
        // The running program still works after its files are gone.
        try { Directory.Delete(old, recursive: true); } catch (IOException) { }
    }

    /// <summary>The CueDeck.app that holds <paramref name="program"/>, or null when it runs on its own.</summary>
    private static string? BundlePath(string program)
    {
        var macOs = Path.GetDirectoryName(program);
        var contents = Path.GetDirectoryName(macOs);
        var bundle = Path.GetDirectoryName(contents);
        return Path.GetFileName(macOs) == "MacOS" && Path.GetFileName(contents) == "Contents" && bundle?.EndsWith(".app") == true
            ? bundle : null;
    }

    private static string ProgramPath() =>
        Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "CueDeck"
            ? p : throw new InvalidOperationException("Only the published program can update itself.");
}
