using System.IO;
using System.Text;
using System.Text.Json;
using AgentSessions;
using WorkItems;

namespace AiFrame.Services;

internal sealed record ProjectAgentLaunch(AgentLaunchContext? LaunchContext, string Message);

/// <summary>
/// Writes a project's MCP configuration, brief and fallback command to a stable per-project folder, so every
/// launch and resume of the project's conversation sees the same board.
/// </summary>
internal static class ProjectAgentSetup
{
    public static string ProjectDirectory(Guid projectId) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ai-stage", "work-items", "projects", projectId.ToString("N"));

    public static ProjectAgentLaunch Prepare(IAgentProvider provider, string commands, Project project,
        string branchPrefix)
    {
        if (!provider.SupportsLaunchContext(commands))
            return new(null, "Board tools not connected: they need a launch command that runs copilot directly.");

        string executable = Path.Combine(AppContext.BaseDirectory, "ai-workitems.exe");
        if (!File.Exists(executable))
            return new(null, "Board tools not connected: ai-workitems.exe is missing from this installation.");

        string directory = ProjectDirectory(project.Id);
        if (directory.Contains(','))
            return new(null, "Board tools not connected: the local app-data path contains a comma, which Copilot instruction directories can't represent.");
        try
        {
            var context = WriteConfiguration(executable, directory, project, branchPrefix);
            return new(context, "Board tools connected.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(null, $"Board tools not connected: {ex.Message}");
        }
    }

    internal static AgentLaunchContext WriteConfiguration(string executable, string directory, Project project,
        string branchPrefix)
    {
        string instructions = Path.Combine(directory, "instructions");
        Directory.CreateDirectory(instructions);
        string configFile = Path.Combine(directory, "mcp.json");
        string commandFile = Path.Combine(directory, "board.ps1");
        string[] arguments = branchPrefix.Length == 0
            ? ["--project", project.Id.ToString()]
            : ["--project", project.Id.ToString(), "--branch-prefix", branchPrefix];
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["ai-workitems"] = new { type = "local", command = executable, args = arguments, tools = new[] { "*" } },
            },
        };
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(commandFile, Command(executable, arguments), utf8);
        File.WriteAllText(Path.Combine(instructions, "project.instructions.md"), Brief(project, commandFile), utf8);
        File.WriteAllText(configFile, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }), utf8);
        return new(configFile, instructions, project.ManagerSessionId);
    }

    private static string Command(string executable, string[] arguments) => $$"""
        param(
            [Parameter(Mandatory = $true)][string]$Tool,
            [string]$ArgumentsFile
        )
        $ErrorActionPreference = 'Stop'
        $arguments = @({{string.Join(", ", arguments.Select(Quote))}}, '--call', $Tool)
        if ($ArgumentsFile) { $arguments += @('--arguments-file', [IO.Path]::GetFullPath($ArgumentsFile)) }
        & {{Quote(executable)}} @arguments
        exit $LASTEXITCODE
        """;

    internal static string Brief(Project project, string commandFile)
    {
        var brief = new StringBuilder($"""
            # Project: {project.Name}

            You're coordinating this project. Its board (the ai-workitems tools) is the shared record of what's
            planned, who's on what, what's done and what needs the user. It outlives this conversation, so read it
            when you start or resume.

            """);
        if (project.Goal.Length > 0)
            brief.Append($"""

                Goal:
                {project.Goal}

                """);
        brief.Append($"""

            - Prefer focused sub-agents for substantial implementation, investigation and review. Do small changes
              and integration work directly when that's the clearest path. Keep the board current at meaningful
              milestones, and choose the decomposition that produces coherent, reviewable changes.
            - Sub-agents share this checkout unless they get their own, and parallel edits in one folder collide.
              create_worktree gives an item its own branch and worktree; use it rather than git worktree add. For
              dependent code, pass the prerequisite item's branch or commit as startPoint; DependsOn is not Git ancestry.
              The tool records the resolved base ref and commit on the item.
            - When you need a decision, use ask_human on the item and ask the user here. Record their answer on the item.
              Board answers do not notify or resume you, so reread the item after the user responds before continuing.
            - Item numbers only exist on this local board. Never put them in commits, branch names, PR text, code or files.
            - If the board tools don't appear, the same tools work through:
              powershell -NoProfile -ExecutionPolicy Bypass -File "{commandFile}" <tool> [-ArgumentsFile <JSON file>]
              e.g. list_items. Sub-agents can use this command too.
            """);
        return brief.ToString();
    }

    private static string Quote(string value) => "'" + value.Replace("'", "''") + "'";
}
