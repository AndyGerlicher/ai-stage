using System.ComponentModel;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using WorkItems;

namespace AiWorkItems;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        try
        {
            var startup = StartupArguments.Parse(args);
            if (startup.ToolName is not null)
                return await ToolCommand.RunAsync(startup);
            var store = new WorkItemStore(startup.DatabasePath);
            store.GetProject(startup.Scope.ProjectId);

            var builder = Host.CreateApplicationBuilder();
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
            builder.Services.AddSingleton(store);
            builder.Services.AddSingleton(startup.Scope);
            builder.Services.AddMcpServer(options =>
            {
                options.ServerInstructions =
                    "The board for one project: shared notes on what's planned, who's on what, what's done and " +
                    "what needs the human. Items are referenced by number.";
            }).WithStdioServerTransport().WithToolsFromAssembly(serializerOptions: ToolResults.JsonOptions);

            using var host = builder.Build();
            await host.RunAsync();
            return 0;
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync($"Invalid startup arguments: {ex.Message}");
            await Console.Error.WriteLineAsync(
                "Usage: ai-workitems --project <Guid> [--branch-prefix <prefix>] [--database <absolute path>] " +
                "[--call <tool> [--arguments-file <absolute JSON path>]]");
            return 2;
        }
        catch (WorkItemException ex)
        {
            await Console.Error.WriteLineAsync($"Cannot start ai-workitems ({ex.Code}): {ex.Message}");
            return 1;
        }
        catch (JsonException ex)
        {
            await Console.Error.WriteLineAsync($"Invalid tool arguments JSON: {ex.Message}");
            return 2;
        }
        catch (Exception ex) when (ex is McpException or IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or OperationCanceledException)
        {
            await Console.Error.WriteLineAsync(ex is OperationCanceledException
                ? "Tool call timed out."
                : $"Tool call failed: {ex.Message}");
            return 1;
        }
    }
}
