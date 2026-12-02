namespace AiWorkItems;

public sealed record ProjectScope(Guid ProjectId, string BranchPrefix);

internal sealed record StartupArguments(ProjectScope Scope, string? DatabasePath, string? ToolName, string? ArgumentsFile)
{
    private static readonly string[] Flags = ["--project", "--database", "--branch-prefix", "--call", "--arguments-file"];

    public static StartupArguments Parse(string[] args)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var index = 0; index < args.Length; index++)
        {
            var flag = args[index];
            if (!Flags.Contains(flag))
                throw new ArgumentException($"Unknown option '{flag}'.");
            if (++index >= args.Length || args[index].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"Missing value for {flag}.");
            if (!values.TryAdd(flag, args[index]))
                throw new ArgumentException($"Option {flag} must be supplied only once.");
        }

        if (!values.TryGetValue("--project", out var project) || !Guid.TryParse(project, out var projectId) ||
            projectId == Guid.Empty)
            throw new ArgumentException("--project requires a project Guid.");
        values.TryGetValue("--database", out var database);
        if (database is not null && !Path.IsPathFullyQualified(database))
            throw new ArgumentException("--database requires an absolute path.");
        values.TryGetValue("--call", out var toolName);
        values.TryGetValue("--arguments-file", out var argumentsFile);
        if (toolName is not null && string.IsNullOrWhiteSpace(toolName))
            throw new ArgumentException("--call requires a tool name.");
        if (argumentsFile is not null && (toolName is null || !Path.IsPathFullyQualified(argumentsFile)))
            throw new ArgumentException("--arguments-file requires --call and an absolute JSON file path.");
        return new(new(projectId, values.GetValueOrDefault("--branch-prefix", "").Trim()), database, toolName, argumentsFile);
    }
}
