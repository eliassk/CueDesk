using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;
using CueDeck.App.ViewModels;
using CueDeck.Core.Engine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace CueDeck.App.Plan;

/// <summary>
/// Read-only web page with the running order, for phones on the same network.
/// It MUST NOT offer anything that changes or fires cues; control stays on the loopback MCP server.
/// </summary>
public sealed class PlanHost(MainViewModel vm) : IAsyncDisposable
{
    public const int Port = 3791;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "plan-page.json");

    private sealed record Settings(bool Enabled, string Key);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Settings _settings = Load();
    private WebApplication? _app;
    private (DateTime At, string Text) _last;

    public bool WasEnabled => _settings.Enabled;

    /// <summary>Address for colleagues. The key keeps strangers on the same Wi-Fi from guessing it.</summary>
    public string Url => $"http://{LanAddress()}:{Port}/{_settings.Key}";

    /// <summary>The page for a projector, opened on this computer.</summary>
    public string ScreenUrl => $"http://localhost:{Port}/{_settings.Key}/screen";

    public async Task StartAsync()
    {
        if (_app is not null) return;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://0.0.0.0:{Port}");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        var page = ReadPage("plan.html");
        var screen = ReadPage("screen.html");
        app.MapGet("/{key}", (string key) => key == _settings.Key ? Results.Content(page, "text/html; charset=utf-8") : Results.NotFound());
        app.MapGet("/{key}/screen", (string key) => key == _settings.Key ? Results.Content(screen, "text/html; charset=utf-8") : Results.NotFound());
        app.MapGet("/{key}/state", async (string key, HttpResponse response) =>
        {
            if (key != _settings.Key) return Results.NotFound();
            response.Headers.CacheControl = "no-store";
            return Results.Content(await StateAsync(), "application/json; charset=utf-8");
        });
        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
        _app = app;
        Save(true);
    }

    public async Task StopAsync()
    {
        if (_app is { } app)
        {
            _app = null;
            await app.DisposeAsync();
        }
        Save(false);
    }

    // Many phones ask every second, so they share one answer and the show's UI thread stays free.
    private async Task<string> StateAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (DateTime.UtcNow - _last.At < TimeSpan.FromMilliseconds(700)) return _last.Text;
            var view = await Dispatcher.UIThread.InvokeAsync(() => PlanView.Build(vm.View, vm.LastFired, vm.SelectedCue).With(vm.Schedule, vm.View, vm.OffsetMinutes));
            _last = (DateTime.UtcNow, JsonSerializer.Serialize(view, Json));
            return _last.Text;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string ReadPage(string name)
    {
        using var s = Avalonia.Platform.AssetLoader.Open(new Uri("avares://CueDeck/Assets/" + name));
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    internal static string LanAddress()
    {
        var candidates = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            // The interface with a gateway is the real network, not a virtual one.
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254."));
        return candidates.FirstOrDefault()?.Address.ToString() ?? "127.0.0.1";
    }

    private static Settings Load()
    {
        try
        {
            if (File.Exists(SettingsPath) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath)) is { Key.Length: > 0 } s) return s;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return new Settings(false, RandomNumberGenerator.GetString("abcdefghjkmnpqrstuvwxyz23456789", 8));
    }

    private void Save(bool enabled)
    {
        _settings = _settings with { Enabled = enabled };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(_settings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
