using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using CueDeck.App.ViewModels;
using CueDeck.App.Views;
using CueDeck.Core.Engine;

namespace CueDeck.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        Ui.Post = a =>
        {
            if (Dispatcher.UIThread.CheckAccess()) a();
            else Dispatcher.UIThread.Post(a);
        };

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            var window = new MainWindow { DataContext = vm };
            vm.Attach(window);
            desktop.MainWindow = window;
            var mcp = new Mcp.McpHost();
            desktop.ShutdownRequested += (_, _) =>
            {
                vm.Shutdown();
                _ = mcp.DisposeAsync().AsTask();
            };
            _ = StartMcpAsync(mcp, vm);
            vm.ResumePlanPage();
            vm.CloseApp = () => desktop.TryShutdown();
            _ = vm.LookForUpdateAsync();
            if (desktop.Args is [var path, ..]) _ = vm.OpenPathAsync(path);
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static async Task StartMcpAsync(Mcp.McpHost mcp, MainViewModel vm)
    {
        try
        {
            await mcp.StartAsync(vm);
            vm.McpStatus = $"MCP {Mcp.McpHost.Url}";
        }
        catch (Exception ex)
        {
            vm.McpStatus = $"MCP off: {ex.Message}";
        }
    }
}
