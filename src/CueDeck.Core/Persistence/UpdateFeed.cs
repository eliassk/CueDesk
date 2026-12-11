using System.Text.Json.Nodes;

namespace CueDeck.Core.Persistence;

/// <summary>A published version with the download for this computer.</summary>
public sealed record UpdateInfo(Version Version, string Notes, string PageUrl, string DownloadUrl, string Sha256);

/// <summary>Reads GitHub's answer about the latest release.</summary>
public static class UpdateFeed
{
    public const string LatestUrl = "https://api.github.com/repos/eliassk/CueDesk/releases/latest";

    /// <summary>Name of the release file for this computer, or null when there is none.</summary>
    /// <remarks>The Mac gets CueDeck.app. "CueDeck-macos-arm64.zip" holds the bare program for versions up to 1.2.1.</remarks>
    public static string? AssetName =>
        OperatingSystem.IsWindows() ? "CueDeck-win-x64.zip" : OperatingSystem.IsMacOS() ? "CueDeck-mac.zip" : null;

    /// <summary>The release when it is newer than <paramref name="current"/> and has a checked file for this computer, else null.</summary>
    public static UpdateInfo? Newer(string json, Version current, string? assetName)
    {
        var r = JsonNode.Parse(json);
        if (!Version.TryParse(r?["tag_name"]?.ToString().TrimStart('v'), out var version) || version <= Normal(current)) return null;
        var asset = r["assets"]?.AsArray().FirstOrDefault(a => a?["name"]?.ToString() == assetName);
        var url = asset?["browser_download_url"]?.ToString();
        var digest = asset?["digest"]?.ToString();
        // Without a checksum the download cannot be checked, so it is not offered.
        if (url is null || digest is null || !digest.StartsWith("sha256:") || !url.StartsWith("https://github.com/")) return null;
        return new UpdateInfo(version, r["body"]?.ToString() ?? "", r["html_url"]?.ToString() ?? "", url, digest["sha256:".Length..]);
    }

    // Assembly versions have four parts and tags have three; 1.2.0.0 MUST equal 1.2.0.
    private static Version Normal(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
}
