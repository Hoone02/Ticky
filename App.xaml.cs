using System.Configuration;
using System.Data;
using System.Windows;

namespace TodoList;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(arg => string.Equals(arg, "--mcp", StringComparison.OrdinalIgnoreCase)))
        {
            // Headless MCP server over stdio for AI clients; no window, no startup registration, no update check.
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            Task.Run(McpServer.RunAsync).ContinueWith(_ => Dispatcher.Invoke(() => Shutdown()));
            return;
        }

        new MainWindow().Show();
    }
}

