using System.Diagnostics;
using System.Text.Json;
using System.Threading.Channels;
using Xunit;

namespace WorkItems.Mcp.Tests;

internal sealed class ProtocolClient : IAsyncDisposable
{
    private readonly Process process;
    private readonly CancellationTokenSource lifetime = new(TimeSpan.FromMinutes(2));
    private readonly Channel<JsonElement> messages = Channel.CreateUnbounded<JsonElement>();
    private readonly Task stdout;
    private readonly Task<string> stderr;
    private int nextId;
    private bool closed;

    private ProtocolClient(Process process)
    {
        this.process = process;
        stderr = process.StandardError.ReadToEndAsync(lifetime.Token);
        stdout = ReadStdoutAsync();
    }

    public static ProtocolClient Start(params string[] args)
    {
        var packagedExecutable = Environment.GetEnvironmentVariable("AI_STAGE_MCP_TEST_EXECUTABLE");
        var executable = packagedExecutable ?? typeof(AiWorkItems.Program).Assembly.Location;
        Assert.True(Path.IsPathFullyQualified(executable) && File.Exists(executable),
            $"Missing server executable: {executable}.");
        Assert.True(File.Exists(Path.ChangeExtension(executable, ".runtimeconfig.json")),
            $"Missing server runtimeconfig beside {executable}.");
        var start = new ProcessStartInfo(packagedExecutable is null ? "dotnet" : executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        };
        if (packagedExecutable is null) start.ArgumentList.Add(executable);
        foreach (var argument in args) start.ArgumentList.Add(argument);
        return new(Process.Start(start) ?? throw new InvalidOperationException("Failed to start MCP server."));
    }

    public static async Task<ProtocolClient> ConnectAsync(TestDatabase database, Guid? projectId = null,
        string branchPrefix = "")
    {
        var arguments = new List<string> { "--project", (projectId ?? database.Project.Id).ToString(), "--database", database.Path };
        if (branchPrefix.Length > 0) arguments.AddRange(["--branch-prefix", branchPrefix]);
        var client = Start([.. arguments]);
        try
        {
            var initialized = await client.RequestAsync("initialize", new
            {
                protocolVersion = "2025-06-18",
                capabilities = new { },
                clientInfo = new { name = "WorkItems.Mcp.Tests", version = "1.0" }
            });
            Assert.Equal("2025-06-18", initialized.GetProperty("protocolVersion").GetString());
            Assert.True(initialized.GetProperty("capabilities").TryGetProperty("tools", out _));
            await client.NotifyAsync("notifications/initialized");
            return client;
        }
        catch
        {
            await client.DisposeAsync();
            throw;
        }
    }

    public Task<JsonElement> ListToolsAsync() => RequestAsync("tools/list", new { });

    public async Task<JsonElement> CallAsync(string name, object? arguments = null, string? error = null)
    {
        var structured = await CallOutcomeAsync(name, arguments);
        Assert.Equal(error is null, structured.GetProperty("success").GetBoolean());
        if (error is null) return structured.GetProperty("data").Clone();
        var failure = structured.GetProperty("error");
        Assert.Equal(error, failure.GetProperty("code").GetString());
        Assert.False(string.IsNullOrWhiteSpace(failure.GetProperty("message").GetString()));
        return failure.Clone();
    }

    public async Task<JsonElement> CallOutcomeAsync(string name, object? arguments = null)
    {
        var result = await RequestAsync("tools/call", new { name, arguments = arguments ?? new { } });
        var content = result.GetProperty("content");
        Assert.Single(content.EnumerateArray());
        Assert.Equal("text", content[0].GetProperty("type").GetString());
        using var text = JsonDocument.Parse(content[0].GetProperty("text").GetString()!);
        var structured = result.GetProperty("structuredContent");
        Assert.True(JsonElement.DeepEquals(structured, text.RootElement),
            "Text and structured tool results must carry the same JSON.");
        Assert.Equal(!structured.GetProperty("success").GetBoolean(),
            result.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        return structured.Clone();
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters)
    {
        var id = ++nextId;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        await process.StandardInput.WriteLineAsync(
            JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters }).AsMemory(), deadline.Token);
        await process.StandardInput.FlushAsync(deadline.Token);
        while (await messages.Reader.WaitToReadAsync(deadline.Token))
        {
            var message = await messages.Reader.ReadAsync(deadline.Token);
            if (!message.TryGetProperty("id", out var responseId)) continue;
            Assert.Equal(id, responseId.GetInt32());
            Assert.False(message.TryGetProperty("error", out var error), $"JSON-RPC error: {error}");
            return message.GetProperty("result").Clone();
        }
        throw new InvalidOperationException($"MCP stdout closed before a response. Stderr: {await stderr.WaitAsync(deadline.Token)}");
    }

    private async Task NotifyAsync(string method)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method }));
        await process.StandardInput.FlushAsync(lifetime.Token);
    }

    private async Task ReadStdoutAsync()
    {
        try
        {
            while (await process.StandardOutput.ReadLineAsync(lifetime.Token) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var message = document.RootElement;
                Assert.Equal("2.0", message.GetProperty("jsonrpc").GetString());
                Assert.True(message.TryGetProperty("id", out _) || message.TryGetProperty("method", out _),
                    $"Non-protocol stdout: {line}");
                await messages.Writer.WriteAsync(message.Clone(), lifetime.Token);
            }
            messages.Writer.Complete();
        }
        catch (Exception ex)
        {
            messages.Writer.TryComplete(ex);
            throw;
        }
    }

    public async Task<string> CompleteAsync(int expectedExitCode = 0)
    {
        process.StandardInput.Close();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await process.WaitForExitAsync(deadline.Token);
        await stdout;
        var logs = await stderr;
        Assert.True(expectedExitCode == process.ExitCode,
            $"Expected exit {expectedExitCode}, actual {process.ExitCode}. Stderr: {logs}");
        closed = true;
        return logs;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!closed)
            {
                process.StandardInput.Close();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try
                {
                    await process.WaitForExitAsync(deadline.Token);
                }
                catch (OperationCanceledException)
                {
                    process.Kill(entireProcessTree: true);
                    using var killDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await process.WaitForExitAsync(killDeadline.Token);
                }
                await Task.WhenAll(stdout, stderr);
            }
        }
        finally
        {
            lifetime.Cancel();
            lifetime.Dispose();
            process.Dispose();
        }
    }
}
