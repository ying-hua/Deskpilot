global using System.IO;

using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DeskPilot.Windowing;
using ModelContextProtocol;

namespace DeskPilot.Agent;

internal static class EntryPoint
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args is ["--help"] or ["help"])
        {
            Console.WriteLine("deskpilot-agent.exe: local MCP stdio only. Use a trusted interactive client with form elicitation.");
            Console.WriteLine(JsonSerializer.Serialize(DeskPilotTool.Definition, McpJsonUtilities.DefaultOptions));
            return 0;
        }
        const uint pipe = 3;
        if (args.Length != 0 || GetFileType(GetStdHandle(-10)) != pipe || GetFileType(GetStdHandle(-11)) != pipe)
        {
            Console.Error.WriteLine("Expected MCP stdin and stdout pipes, without arguments. See --help.");
            return 2;
        }

        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e) { e.Cancel = true; stop.Cancel(); }
        Console.CancelKeyPress += Cancel;
        try
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local) || local.StartsWith(@"\\", StringComparison.Ordinal))
                throw Refusal.Protected(Protection.LocalState);
            using var pointer = new NativeInput();
            var server = new AgentServer(Path.Combine(local, "DeskPilot", "Agent.v1"), TimeProvider.System, () =>
            {
                Desktop.EnableDpiAwareness();
                return new WindowsDesktop(pointer);
            });
            await server.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), stop.Token);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"DeskPilot stopped: {Program.Describe(ex).Reason}.");
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);
    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(nint handle);
}
