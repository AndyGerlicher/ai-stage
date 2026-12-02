using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace WorkItems;

/// <summary>
/// Creates agent worktrees in short slots beside ai-stage's numbered ones: &lt;repo&gt;.wt\a1, a2, …
/// The numbered slots (&lt;repo&gt;.wt\1, 2, …) stay the user's.
/// </summary>
public static partial class ProjectWorktrees
{
    public const string AgentSlotPrefix = "a";
    public const int MaxBranchNameLength = 40;

    /// <summary>Creates a worktree on a new branch. Refuses branch names that already exist.</summary>
    /// <returns>The worktree path, normalized branch name, and resolved base.</returns>
    public static ProjectWorktree Create(string repoPath, string branchPrefix, string branch, string? startPoint = null)
    {
        string repo = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repoPath));
        string name = NormalizeBranch(branchPrefix, branch);
        string? parent = Path.GetDirectoryName(repo);
        if (parent is null)
            throw new WorkItemException(WorkItemErrorCode.WorktreeFailed, $"Cannot place worktrees beside '{repo}'.");

        if (Git(repo, TimeSpan.FromSeconds(10), "rev-parse", "--verify", "--quiet", $"refs/heads/{name}").Ok)
            throw new WorkItemException(WorkItemErrorCode.InvalidArgument,
                $"Branch '{name}' already exists. Pick a different name, or pass it as startPoint to build on it.");

        if (string.IsNullOrWhiteSpace(startPoint))
        {
            Git(repo, TimeSpan.FromSeconds(60), "fetch", "origin");
            var head = Git(repo, TimeSpan.FromSeconds(10), "symbolic-ref", "--short", "refs/remotes/origin/HEAD");
            startPoint = head.Ok && head.Output.Length > 0 ? head.Output : "HEAD";
        }
        string baseRef = startPoint.Trim();
        var resolvedBase = Git(repo, TimeSpan.FromSeconds(10), "rev-parse", "--verify", "--end-of-options",
            $"{baseRef}^{{commit}}");
        if (!resolvedBase.Ok || resolvedBase.Output.Length == 0)
            throw new WorkItemException(WorkItemErrorCode.WorktreeFailed,
                $"Could not resolve worktree base '{baseRef}' to a commit: {resolvedBase.Error.Trim()}");
        string baseCommit = resolvedBase.Output;

        string root = Path.Combine(parent, Path.GetFileName(repo) + ".wt");
        Directory.CreateDirectory(root);
        // Agents (separate MCP processes) can create worktrees at the same time; serialize picking and filling a slot.
        using var slots = new Mutex(false, @"Local\ai-stage-agent-slots-" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(root.ToUpperInvariant())))[..32]);
        bool owned;
        try { owned = slots.WaitOne(TimeSpan.FromMinutes(3)); }
        catch (AbandonedMutexException) { owned = true; }
        if (!owned)
            throw new WorkItemException(WorkItemErrorCode.WorktreeFailed, "Another worktree is still being created. Try again.");
        try
        {
            string target = Path.Combine(root, AgentSlotPrefix + NextAgentSlot(root));
            var created = Git(repo, TimeSpan.FromMinutes(2), "worktree", "add", "-b", name, target, baseCommit);
            if (!created.Ok)
                throw new WorkItemException(WorkItemErrorCode.WorktreeFailed, $"git worktree add failed: {created.Error.Trim()}");
            return new(target, name, baseRef, baseCommit);
        }
        finally
        {
            slots.ReleaseMutex();
        }
    }

    /// <summary>
    /// Adds <paramref name="prefix"/> (unless already present) to a lowercase kebab-case name of at most
    /// <see cref="MaxBranchNameLength"/> characters. Slashes in the name are kept as separators.
    /// </summary>
    public static string NormalizeBranch(string prefix, string branch)
    {
        prefix = prefix?.Trim() ?? "";
        string name = branch?.Trim() ?? "";
        if (prefix.Length > 0 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            name = name[prefix.Length..];
        var segments = name.ToLowerInvariant().Split('/')
            .Select(segment => NonAlphanumeric().Replace(segment, "-").Trim('-'))
            .Where(segment => segment.Length > 0);
        string normalized = string.Join('/', segments);
        if (normalized.Length > MaxBranchNameLength)
            normalized = normalized[..MaxBranchNameLength].TrimEnd('-', '/');
        if (normalized.Length == 0)
            throw new WorkItemException(WorkItemErrorCode.InvalidArgument,
                "A branch name needs at least one letter or digit, e.g. 'linux-scheduler'.");
        return prefix + normalized;
    }

    /// <summary>True for an agent slot folder such as …\repo.wt\a3.</summary>
    public static bool IsAgentSlot(string path)
    {
        string full = Path.TrimEndingDirectorySeparator(path);
        string? parent = Path.GetFileName(Path.GetDirectoryName(full));
        return parent is not null && parent.EndsWith(".wt", StringComparison.OrdinalIgnoreCase)
            && AgentSlot().IsMatch(Path.GetFileName(full));
    }

    public static int NextAgentSlot(string worktreeRoot) => NextFree(worktreeRoot,
        name => name.StartsWith(AgentSlotPrefix, StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(name.AsSpan(AgentSlotPrefix.Length), out int n) ? n : 0);

    private static int NextFree(string root, Func<string, int> slotOf)
    {
        var used = Directory.Exists(root)
            ? Directory.GetDirectories(root).Select(dir => slotOf(Path.GetFileName(dir))).ToHashSet()
            : [];
        int slot = 1;
        while (used.Contains(slot)) slot++;
        return slot;
    }

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlphanumeric();

    [GeneratedRegex(@"^a\d+$", RegexOptions.IgnoreCase)]
    private static partial Regex AgentSlot();

    private static (bool Ok, string Output, string Error) Git(string directory, TimeSpan timeout, params string[] args)
    {
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (string arg in args) start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(timeout))
            {
                process.Kill(entireProcessTree: true);
                return (false, "", $"git {args[0]} timed out.");
            }
            return (process.ExitCode == 0, output.Result.Trim(), error.Result);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new WorkItemException(WorkItemErrorCode.WorktreeFailed, $"Git could not run: {ex.Message}", ex);
        }
    }
}
