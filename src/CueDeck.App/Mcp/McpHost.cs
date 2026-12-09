using CueDeck.App.ViewModels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CueDeck.App.Mcp;

/// <summary>
/// Local MCP server (Streamable HTTP) so Claude can build and edit cues in the open show.
/// It binds to loopback only; other machines MUST NOT reach it.
/// </summary>
public sealed class McpHost : IAsyncDisposable
{
    public const int Port = 3790;
    public static string Url => $"http://127.0.0.1:{Port}/mcp";

    private WebApplication? _app;

    public async Task StartAsync(MainViewModel vm)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{Port}");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(vm);
        builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "CueDeck", Version = "1.0" })
            .WithHttpTransport()
            .WithTools<CueDeckTools>();

        _app = builder.Build();
        _app.MapMcp("/mcp");
        await _app.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null) await _app.DisposeAsync();
    }
}
