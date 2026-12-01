namespace AgentSessions;

/// <param name="McpConfigFile">Extra MCP configuration loaded for this launch.</param>
/// <param name="InstructionsDirectory">Extra custom-instructions directory for this launch.</param>
/// <param name="SessionId">Conversation to resume, or to create with this ID if it doesn't exist yet.</param>
public sealed record AgentLaunchContext(string McpConfigFile, string InstructionsDirectory, string? SessionId = null);
