using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AgentSessions.Internal;

namespace AgentSessions.Providers.GitHubCopilot;

/// <summary>
/// The default agent provider: the GitHub Copilot CLI (<c>copilot</c>).
/// </summary>
public sealed class GitHubCopilotProvider : IAgentProvider
{
    public const string ProviderId = "github-copilot";

    /// <summary>Default launch script when the user hasn't customized it.</summary>
    public const string CopilotDefaultLaunchCommands = "copilot --allow-all-tools";

    public string Id => ProviderId;
    public string DisplayName => "Copilot";
    public string DefaultLaunchCommands => CopilotDefaultLaunchCommands;

    /// <summary>
    /// True when the last launch-command line runs <c>copilot</c> directly, so a launch context can be applied.
    /// </summary>
    public bool SupportsLaunchContext(string commands)
    {
        var lines = LaunchCommandComposer.ParseLines(commands);
        if (lines.Count == 0)
            return false;

        return TryParseDirectCommand(lines[^1], out _, out _);
    }

    /// <summary>
    /// Builds the command ai-frame runs in the agent terminal.
    /// Non-empty / non-<c>#</c>-comment lines from <paramref name="commands"/>
    /// are chained with <c>&amp;&amp;</c> in order; the last line is the
    /// persistent interactive Copilot process.
    /// <para>
    /// When <paramref name="initialPromptFile"/> is supplied and exists, the
    /// final line is wrapped in a PowerShell shim that reads the prompt and
    /// passes it via <c>-i</c>, deleting the file afterwards so each prompt
    /// is consumed exactly once. Earlier lines (e.g. <c>copilot update</c>)
    /// run unmodified. A <paramref name="context"/> adds MCP configuration,
    /// an instructions directory and <c>--session-id</c> to the final line.
    /// </para>
    /// </summary>
    public string BuildLaunchCommand(string? initialPromptFile, string commands, AgentLaunchContext? context = null)
    {
        var lines = LaunchCommandComposer.ParseLines(commands);
        if (lines.Count == 0)
            return "";

        bool hasPrompt = !string.IsNullOrEmpty(initialPromptFile) && File.Exists(initialPromptFile);
        if (!hasPrompt && context is null)
            return LaunchCommandComposer.Chain(lines);

        if (context is not null && !SupportsLaunchContext(commands))
            throw new NotSupportedException("Project tools require a direct copilot command as the last launch-command line.");

        string preamble = LaunchCommandComposer.ChainPreamble(lines);
        string finalCmd = lines[^1];
        var script = new StringBuilder("$ErrorActionPreference = 'Stop'; ");
        bool direct = TryParseDirectCommand(finalCmd, out string executable, out string arguments);
        if (context is not null)
        {
            string directory = context.InstructionsDirectory.Replace("'", "''");
            script.Append($"$env:COPILOT_CUSTOM_INSTRUCTIONS_DIRS = (@($env:COPILOT_CUSTOM_INSTRUCTIONS_DIRS, '{directory}') | Where-Object {{ $_ }}) -join ','; ");
            arguments += " --additional-mcp-config " + QuoteNativeArgument("@" + context.McpConfigFile);
            // The fallback script lives outside the worktree; grant only the generated project files.
            arguments += " --add-dir " + QuoteNativeArgument(Path.GetDirectoryName(Path.GetFullPath(context.McpConfigFile))!);
            if (!string.IsNullOrWhiteSpace(context.SessionId) && !SelectsSession(arguments))
                arguments += " --session-id " + QuoteNativeArgument(context.SessionId);
        }
        if (hasPrompt)
        {
            string escapedPath = initialPromptFile!.Replace("'", "''");
            script.Append($"$p = [IO.File]::ReadAllText('{escapedPath}'); ");
            script.Append($"Remove-Item -LiteralPath '{escapedPath}' -ErrorAction SilentlyContinue; ");
        }
        if (direct)
        {
            // PowerShell 5's native binder loses embedded quotes in rich prompts.
            script.Append("""
                function Quote-Win32Arg([string]$value) {
                    '"' + [regex]::Replace([regex]::Replace($value, '(\\*)"', '$1$1\"'), '(\\+)$', '$1$1') + '"'
                };
                """);
            // Process.Start only resolves .exe files; npm installs are .cmd/.ps1 shims that PowerShell must run.
            script.Append($"$exe = '{executable.Replace("'", "''")}'; ");
            script.Append("$resolved = Get-Command -Name $exe -CommandType Application, ExternalScript -ErrorAction SilentlyContinue | ");
            script.Append("Select-Object -First 1; ");
            script.Append("if ($resolved -and $resolved.Extension -eq '.exe') { ");
            script.Append("$start = New-Object System.Diagnostics.ProcessStartInfo; ");
            script.Append("$start.FileName = $resolved.Source; ");
            script.Append($"$start.Arguments = '{arguments.Replace("'", "''")}'");
            script.Append(hasPrompt ? " + ' -i ' + (Quote-Win32Arg $p); " : "; ");
            script.Append("$start.UseShellExecute = $false; $start.WorkingDirectory = $PWD.ProviderPath; ");
            script.Append("$process = [System.Diagnostics.Process]::Start($start); $process.WaitForExit(); exit $process.ExitCode ");
            script.Append($"}} else {{ & $exe {arguments}{(hasPrompt ? " -i $p" : "")}; exit $LASTEXITCODE }}");
        }
        else
        {
            script.Append(finalCmd);
            script.Append(" -i $p; exit $LASTEXITCODE");
        }

        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script.ToString()));
        return preamble + $"powershell.exe -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encoded}";
    }

    public IAgentSessionStore CreateSessionStore() => new GitHubCopilotSessionMonitor();

    private static bool TryParseDirectCommand(string command, out string executable, out string arguments)
    {
        executable = "";
        arguments = "";
        if (command.IndexOfAny(['&', '|', ';', '<', '>', '`', '\r', '\n']) >= 0)
            return false;
        int end = command.StartsWith('"') ? command.IndexOf('"', 1) : command.IndexOfAny([' ', '\t']);
        if (command.StartsWith('"') && end < 0)
            return false;
        executable = end < 0 ? command : command[..(command.StartsWith('"') ? end + 1 : end)].Trim('"');
        arguments = end < 0 ? "" : command[(command.StartsWith('"') ? end + 1 : end)..].Trim();
        string name = Path.GetFileName(executable);
        return name.Equals("copilot", StringComparison.OrdinalIgnoreCase)
            || name.Equals("copilot.exe", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SelectsSession(string arguments) =>
        Regex.IsMatch(arguments, @"(^|\s)(--resume|-r|--continue|--session-id)(\s|=|$)");

    private static string QuoteNativeArgument(string argument) =>
        "\"" + Regex.Replace(Regex.Replace(argument, "(\\\\*)\"", "$1$1\\\""), "(\\\\+)$", "$1$1") + "\"";
}
