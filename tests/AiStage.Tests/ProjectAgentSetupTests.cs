using System.Diagnostics;
using System.Text.Json;
using AiFrame.Services;
using AiStage.Services;
using WorkItems;
using Xunit;

namespace AiStage.Tests;

public sealed class ProjectAgentSetupTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "ai-stage-project-" + Guid.NewGuid().ToString("N"));
    private readonly Project _project = new(Guid.NewGuid(), "Linux migration", @"D:\src\engine", @"D:\src\engine",
        "Turn the step-1 branch into small PRs.", "manager-session", false, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void Configuration_scopes_tools_to_the_project_and_resumes_its_conversation()
    {
        var context = ProjectAgentSetup.WriteConfiguration(@"C:\installed apps\ai-workitems.exe", _directory, _project, "user/");

        using var json = JsonDocument.Parse(File.ReadAllText(context.McpConfigFile));
        var server = json.RootElement.GetProperty("mcpServers").GetProperty("ai-workitems");
        Assert.Equal(@"C:\installed apps\ai-workitems.exe", server.GetProperty("command").GetString());
        Assert.Equal(["--project", _project.Id.ToString(), "--branch-prefix", "user/"],
            server.GetProperty("args").EnumerateArray().Select(value => value.GetString()!).ToArray());
        Assert.Equal("manager-session", context.SessionId);

        string brief = File.ReadAllText(Path.Combine(context.InstructionsDirectory, "project.instructions.md"));
        Assert.Contains("# Project: Linux migration", brief);
        Assert.Contains("Turn the step-1 branch into small PRs.", brief);
        Assert.Contains("Never put them in commits", brief);
        Assert.Contains("DependsOn is not Git ancestry", brief);
        Assert.Contains("Board answers do not notify or resume you", brief);
        Assert.Contains($"powershell -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(_directory, "board.ps1")}\"", brief);
        Assert.True(brief.Split('\n').Length < 30, "The brief should stay short.");
    }

    [Fact]
    public async Task Fallback_command_forwards_the_project_and_argument_file()
    {
        ProjectAgentSetup.WriteConfiguration(Path.Combine(AppContext.BaseDirectory, "AiStage.Tests.exe"), _directory, _project, "");
        string argumentsFile = Path.Combine(_directory, "arguments with 'quotes'.json");
        File.WriteAllText(argumentsFile, "{}");
        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_directory, "board.ps1"),
            "update_item", "-ArgumentsFile", argumentsFile })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(process.ExitCode == 0, await errors);
        using var json = JsonDocument.Parse(await output);
        Assert.Equal(["--project", _project.Id.ToString(), "--call", "update_item", "--arguments-file", argumentsFile],
            json.RootElement.GetProperty("Arguments").EnumerateArray().Select(value => value.GetString()!).ToArray());
    }

    [Theory]
    [InlineData(@"""C:\app\ai-frame.exe"" ""D:\src\engine"" --branch-prefix ""user/"" --project 6f0c1e2a-0000-4000-8000-000000000001",
        @"D:\src\engine", "6f0c1e2a-0000-4000-8000-000000000001")]
    [InlineData(@"ai-frame.exe --agent-launch-commands ""copilot --yolo"" D:\src\engine", @"D:\src\engine", null)]
    public void Frame_command_lines_identify_folder_and_project(string commandLine, string folder, string? project)
    {
        var parsed = FrameWindowActivator.ParseArguments(commandLine);
        Assert.Equal(folder, parsed.Folder);
        Assert.Equal(project is null ? null : Guid.Parse(project), parsed.ProjectId);
    }
}
