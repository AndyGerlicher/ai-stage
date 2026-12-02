using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AiWorkItems;

internal static class ToolCommand
{
    internal static async Task<int> RunAsync(StartupArguments startup)
    {
        Dictionary<string, object?> arguments = [];
        if (startup.ArgumentsFile is { } path)
        {
            string json = await File.ReadAllTextAsync(path);
            arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(json)
                ?? throw new ArgumentException("Tool arguments must be a JSON object.");
        }

        string executable = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot locate the MCP executable.");
        List<string> serverArguments = [];
        if (Path.GetFileNameWithoutExtension(executable).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            serverArguments.Add(typeof(Program).Assembly.Location);
        serverArguments.AddRange(["--project", startup.Scope.ProjectId.ToString()]);
        if (startup.Scope.BranchPrefix.Length > 0)
            serverArguments.AddRange(["--branch-prefix", startup.Scope.BranchPrefix]);
        if (startup.DatabasePath is { } database)
            serverArguments.AddRange(["--database", database]);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "ai-workitems-command",
            Command = executable,
            Arguments = serverArguments,
        });
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: deadline.Token);
        var result = await client.CallToolAsync(startup.ToolName!, arguments, cancellationToken: deadline.Token);
        string output = result.StructuredContent is { } structured
            ? structured.GetRawText()
            : result.Content.OfType<TextContentBlock>().Single().Text;
        await Console.Out.WriteLineAsync(output);
        return result.IsError == true ? 1 : 0;
    }
}
