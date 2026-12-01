using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace WorkItems.Mcp.Tests;

public sealed class CommandTests
{
    [Fact]
    public async Task Command_fallback_reads_and_writes_the_same_board_as_the_server()
    {
        using var database = new TestDatabase();
        const string title = "R\u00e9sum\u00e9 \"quoted\" task\nwith a second line";
        var created = await CallAsync(database, "create_item", new { title, state = "Ready" });
        Assert.Equal(title, database.Store.GetItem(database.Project.Id, 1).Title);
        Assert.Equal("Ready", created.Data.GetProperty("state").GetString());

        var list = await CallAsync(database, "list_items");
        Assert.Equal(1, Assert.Single(list.Data.EnumerateArray()).GetProperty("number").GetInt32());

        var rejected = await CallAsync(database, "update_item", new { item = 1, state = "NeedsHuman" }, expectedExit: 1);
        Assert.Equal("QuestionRequired", rejected.Error.GetProperty("code").GetString());
        await CallAsync(database, "ask_human", new { item = 1, question = "Which option?" });
        Assert.Equal(WorkItemState.NeedsHuman, database.Store.GetItem(database.Project.Id, 1).State);
    }

    [Fact]
    public async Task Unknown_project_or_tool_and_missing_arguments_file_fail_explicitly()
    {
        using var database = new TestDatabase();
        var unknownProject = await RunAsync(database, Guid.NewGuid(), "--call", "get_project");
        Assert.NotEqual(0, unknownProject.ExitCode);
        Assert.Empty(unknownProject.Output);
        Assert.Contains("Tool call failed:", unknownProject.Errors);

        var unknownTool = await RunAsync(database, database.Project.Id, "--call", "reset_workspace");
        Assert.NotEqual(0, unknownTool.ExitCode);
        Assert.Empty(unknownTool.Output);

        var missing = await RunAsync(database, database.Project.Id, "--call", "create_item",
            "--arguments-file", Path.Combine(database.Root, "missing.json"));
        Assert.NotEqual(0, missing.ExitCode);
        Assert.Empty(missing.Output);
        Assert.Empty(database.Store.ListItems(database.Project.Id));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{broken")]
    public async Task Invalid_argument_objects_fail_without_writing(string json)
    {
        using var database = new TestDatabase();
        string file = Path.Combine(database.Root, "invalid.json");
        File.WriteAllText(file, json);
        var result = await RunAsync(database, database.Project.Id, "--call", "create_item", "--arguments-file", file);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("arguments", result.Errors, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(database.Store.ListItems(database.Project.Id));
    }

    [Theory]
    [InlineData("--arguments-file", "relative.json")]
    [InlineData("--call", " ")]
    [InlineData("--board-id", "x")]
    public async Task Invalid_command_options_do_not_start_a_server(string flag, string value)
    {
        using var database = new TestDatabase();
        var result = await RunAsync(database, database.Project.Id, flag, value);
        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.Output);
        Assert.Contains("Invalid startup arguments:", result.Errors);
    }

    private static async Task<CommandResult> CallAsync(TestDatabase database, string tool, object? arguments = null,
        int expectedExit = 0)
    {
        List<string> options = ["--call", tool];
        if (arguments is not null)
        {
            string path = Path.Combine(database.Root, $"arguments '{Guid.NewGuid():N}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(arguments));
            options.AddRange(["--arguments-file", path]);
        }
        var result = await RunAsync(database, database.Project.Id, options.ToArray());
        Assert.True(result.ExitCode == expectedExit, result.Errors);
        using var json = JsonDocument.Parse(result.Output);
        Assert.Equal(expectedExit == 0, json.RootElement.GetProperty("success").GetBoolean());
        return new(json.RootElement.Clone());
    }

    private static async Task<(int ExitCode, string Output, string Errors)> RunAsync(TestDatabase database,
        Guid projectId, params string[] options)
    {
        string? packaged = Environment.GetEnvironmentVariable("AI_STAGE_MCP_TEST_EXECUTABLE");
        string assembly = typeof(AiWorkItems.Program).Assembly.Location;
        var start = new ProcessStartInfo(packaged ?? "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (packaged is null) start.ArgumentList.Add(assembly);
        foreach (string argument in new[] { "--project", projectId.ToString(), "--database", database.Path }.Concat(options))
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        return (process.ExitCode, await output, await errors);
    }

    private sealed record CommandResult(JsonElement Result)
    {
        internal JsonElement Data => Result.GetProperty("data");
        internal JsonElement Error => Result.GetProperty("error");
    }
}
