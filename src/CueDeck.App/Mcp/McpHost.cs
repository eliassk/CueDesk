using System.Text.Json;
using CueDeck.App.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CueDeck.App.Mcp;

/// <summary>
/// Local MCP server (Streamable HTTP) so Claude can build and edit cues in the open show.
/// It binds to loopback unless the user opens it to the network in Connections.
/// The server has no authentication, so network mode MUST stay opt-in.
/// </summary>
public sealed class McpHost(MainViewModel vm) : IAsyncDisposable
{
    public const int Port = 3790;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CueDeck", "mcp.json");

    private sealed record Settings(bool OnNetwork);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;

    public bool OnNetwork { get; private set; } = Load().OnNetwork;

    public string Url => $"http://{(OnNetwork ? Plan.PlanHost.LanAddress() : "127.0.0.1")}:{Port}/mcp";

    public Task StartAsync() => RestartAsync(OnNetwork);

    /// <summary>Restarts the server on the chosen interfaces and remembers the choice.</summary>
    public async Task RestartAsync(bool onNetwork)
    {
        await _gate.WaitAsync();
        try
        {
            if (_app is not null)
            {
                await _app.DisposeAsync();
                _app = null;
            }
            if (onNetwork != OnNetwork)
            {
                OnNetwork = onNetwork;
                Save(new Settings(onNetwork));
            }

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.UseUrls($"http://{(onNetwork ? "0.0.0.0" : "127.0.0.1")}:{Port}");
            builder.Logging.ClearProviders();
            builder.Services.AddSingleton(vm);
            builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "CueDeck", Version = "1.0" })
                .WithHttpTransport()
                .WithTools<CueDeckTools>();

            var app = builder.Build();
            app.MapMcp("/mcp");
            await app.StartAsync();
            _app = app;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static Settings Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath), Json) ?? new(false)
                : new(false);
        }
        catch
        {
            return new(false);
        }
    }

    private static void Save(Settings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, Json));
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
