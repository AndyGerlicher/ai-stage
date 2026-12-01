using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AgentSessions;
using AgentSessions.Providers.ClaudeCode;
using AgentSessions.Providers.GitHubCopilot;
using AiFrame.Services;
using Xunit;

namespace AiStage.Tests;

public sealed class AgentLaunchTests
{
    [Fact]
    public void CopilotContextIsBoundToFinalCommandAndPreservesExistingInstructions()
    {
        var provider = new GitHubCopilotProvider();
        var context = new AgentLaunchContext(@"C:\boards & notes\mcp's.json", @"C:\notes\agent's instructions", "1234-session");

        string command = provider.BuildLaunchCommand(null, "# comment\ncopilot update\ncopilot --allow-all-tools", context);

        Assert.StartsWith("copilot update && powershell.exe", command);
        string script = Decode(command);
        Assert.Contains("$env:COPILOT_CUSTOM_INSTRUCTIONS_DIRS", script);
        Assert.Contains("'C:\\notes\\agent''s instructions'", script);
        Assert.Contains("$exe = 'copilot'", script);
        Assert.Contains("--allow-all-tools --additional-mcp-config \"@C:\\boards & notes\\mcp''s.json\"", script);
        Assert.Contains("--add-dir \"C:\\boards & notes\"", script);
        Assert.Contains("--session-id \"1234-session\"", script);
        Assert.DoesNotContain("copilot update", script);
    }

    [Theory]
    [InlineData("copilot --resume")]
    [InlineData("copilot --continue --allow-all-tools")]
    [InlineData("copilot --session-id=abc")]
    [InlineData("copilot -r abc")]
    public void ExplicitSessionSelectionIsNotOverridden(string commands)
    {
        string script = Decode(new GitHubCopilotProvider().BuildLaunchCommand(null, commands,
            new AgentLaunchContext("mcp.json", "instructions", "project-session")));
        Assert.DoesNotContain("project-session", script);
    }

    [Fact]
    public void InitialPromptAndBoardConfigurationUseOneEncodedScript()
    {
        string promptFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(promptFile, "existing user prompt");
            string command = new GitHubCopilotProvider().BuildLaunchCommand(promptFile, "copilot",
                new AgentLaunchContext(@"C:\path with spaces\mcp.json", @"C:\instructions"));

            string script = Decode(command);
            Assert.Contains("[IO.File]::ReadAllText", script);
            Assert.Contains("Remove-Item -LiteralPath", script);
            Assert.Contains("Quote-Win32Arg $p", script);
            Assert.Equal("existing user prompt", File.ReadAllText(promptFile));
        }
        finally
        {
            File.Delete(promptFile);
        }
    }

    [Theory]
    [InlineData(ConsoleShell.Cmd)]
    [InlineData(ConsoleShell.VsDevCmd)]
    [InlineData(ConsoleShell.PowerShell)]
    [InlineData(ConsoleShell.Pwsh)]
    public async Task CopilotBootstrapPreservesLiteralPathsAndPromptAtRuntime(ConsoleShell shell)
    {
        string promptFile = Path.GetTempFileName();
        try
        {
            const string prompt = "Keep the user's \"quoted\" request\nand $value `literal` %value% ! \u00e9 \\\" end\\\\";
            File.WriteAllText(promptFile, prompt);
            var context = new AgentLaunchContext(@"C:\boards & notes\mcp's.json", @"C:\notes\agent's instructions",
                "4c1d6a3e-session");
            string command = new GitHubCopilotProvider().BuildLaunchCommand(promptFile,
                "set \"KANBAN_PROBE_SETUP=done\"\ncopilot --additional-mcp-config \"@C:\\existing config.json\"", context);
            string script = Decode(command);
            string recorder = Path.Combine(AppContext.BaseDirectory, "AiStage.Tests.exe").Replace("'", "''");
            script = script.Replace("$exe = 'copilot'", $"$exe = '{recorder}'");
            command = command[..(command.LastIndexOf(' ') + 1)] + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            using var manager = new TerminalProcessManager("test");
            string invocation = manager.BuildShellInvocation(TerminalLaunchSpec.ForAgent(shell, command), null);
            int separator = invocation.IndexOf(' ');
            var start = new ProcessStartInfo(invocation[..separator])
            {
                Arguments = invocation[(separator + 1)..].Replace("-NoExit", "-NonInteractive").Replace("/k ", "/c "),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.Environment["COPILOT_CUSTOM_INSTRUCTIONS_DIRS"] = @"C:\existing";
            using var process = Process.Start(start)!;
            string output = await process.StandardOutput.ReadToEndAsync();
            string errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(process.ExitCode == 0, errors);
            using var json = JsonDocument.Parse(output);
            Assert.Equal(@"C:\existing,C:\notes\agent's instructions",
                json.RootElement.GetProperty("Instructions").GetString());
            string[] arguments = json.RootElement.GetProperty("Arguments").EnumerateArray()
                .Select(value => value.GetString()!).ToArray();
            Assert.Equal(["--additional-mcp-config", "@C:\\existing config.json",
                "--additional-mcp-config", "@" + context.McpConfigFile,
                "--add-dir", Path.GetDirectoryName(context.McpConfigFile)!,
                "--session-id", "4c1d6a3e-session", "-i", prompt], arguments);
            Assert.Equal("done", json.RootElement.GetProperty("Setup").GetString());
            Assert.False(File.Exists(promptFile));
        }
        finally
        {
            File.Delete(promptFile);
        }
    }

    [Fact]
    public async Task PromptLaunchRunsCopilotInstalledAsCmdShim()
    {
        string directory = Path.Combine(Path.GetTempPath(), "ai-stage-shim-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string promptFile = Path.Combine(directory, "prompt.txt");
        try
        {
            File.WriteAllText(Path.Combine(directory, "copilot.cmd"), "@echo shim %*");
            File.WriteAllText(promptFile, "hello");
            string command = new GitHubCopilotProvider().BuildLaunchCommand(promptFile, "copilot --allow-all-tools");
            var start = new ProcessStartInfo("powershell.exe")
            {
                Arguments = command["powershell.exe ".Length..],
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            string system = Environment.GetFolderPath(Environment.SpecialFolder.System);
            start.Environment["PATH"] = $@"{directory};{system};{system}\WindowsPowerShell\v1.0";
            using var process = Process.Start(start)!;
            string output = await process.StandardOutput.ReadToEndAsync();
            string errors = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

            Assert.True(process.ExitCode == 0, errors);
            Assert.Contains("shim --allow-all-tools -i hello", output);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("custom-wrapper.cmd")]
    [InlineData("copilot.cmd")]
    [InlineData("copilot && other-command")]
    [InlineData("powershell -File start-copilot.ps1")]
    public void UnsupportedCommandsAreNotRewritten(string command)
    {
        var provider = new GitHubCopilotProvider();
        Assert.False(provider.SupportsLaunchContext(command));
        Assert.Equal(command, provider.BuildLaunchCommand(null, command));
        Assert.Throws<NotSupportedException>(() => provider.BuildLaunchCommand(null, command,
            new AgentLaunchContext("mcp.json", "instructions")));
    }

    [Fact]
    public void UnconfiguredProvidersKeepTheirExistingLaunchCommands()
    {
        Assert.Equal("copilot --allow-all-tools",
            new GitHubCopilotProvider().BuildLaunchCommand(null, "copilot --allow-all-tools"));
        Assert.Equal("claude", new ClaudeCodeProvider().BuildLaunchCommand(null, "claude"));
        Assert.False(((IAgentProvider)new ClaudeCodeProvider()).SupportsLaunchContext("claude"));
    }

    [Theory]
    [InlineData(ConsoleShell.PowerShell)]
    [InlineData(ConsoleShell.Pwsh)]
    public void AgentPreamblesUseCmdSemanticsInsidePowerShell(ConsoleShell shell)
    {
        using var manager = new TerminalProcessManager("test");
        string invocation = manager.BuildShellInvocation(
            TerminalLaunchSpec.ForAgent(shell, "copilot update && copilot"), null);
        string script = Decode(invocation);

        Assert.StartsWith("& '", script);
        string wrapper = script[3..^1].Replace("''", "'");
        Assert.Contains("copilot update && copilot", File.ReadAllText(wrapper));
    }

    [Theory]
    [InlineData(ConsoleShell.PowerShell)]
    [InlineData(ConsoleShell.Pwsh)]
    public void ConsolePowerShellCommandsPreserveQuotes(ConsoleShell shell)
    {
        using var manager = new TerminalProcessManager("test");
        const string init = "Write-Host 'it is literal'; $value = \"with spaces\"";
        Assert.Equal(init, Decode(manager.BuildShellInvocation(new TerminalLaunchSpec(shell, init), null)));
    }

    private static string Decode(string command) =>
        Encoding.Unicode.GetString(Convert.FromBase64String(command[(command.LastIndexOf(' ') + 1)..]));
}
