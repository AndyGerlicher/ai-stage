using System.Diagnostics;

namespace WorkItems.Mcp.Tests;

internal sealed class TestDatabase : IDisposable
{
    private readonly string root;
    public string Path { get; }
    public string Root => root;
    public WorkItemStore Store { get; }
    public Project Project { get; }

    public TestDatabase(string? repoPath = null)
    {
        var repository = new DirectoryInfo(AppContext.BaseDirectory);
        // .git is a file in linked worktrees.
        while (repository is not null && !System.IO.Path.Exists(System.IO.Path.Combine(repository.FullName, ".git")))
            repository = repository.Parent;
        if (repository is null) throw new InvalidOperationException("Cannot locate repository for isolated test files.");
        root = System.IO.Path.Combine(repository.FullName, "tests", "WorkItems.Mcp.Tests", "bin",
            "protocol-fixtures", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Path = System.IO.Path.Combine(root, "projects.db");
        Store = new WorkItemStore(Path);
        string repo = repoPath ?? System.IO.Path.Combine(root, "repo");
        Project = Store.CreateProject("Linux migration", repo, repo, "Split the port into reviewable PRs");
    }

    /// <summary>Creates a Git repository with one commit beside the database.</summary>
    public static string CreateGitRepository(string parent)
    {
        string repo = System.IO.Path.Combine(parent, "git", "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init");
        return repo;
    }

    public static string Git(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0) throw new InvalidOperationException($"git {string.Join(' ', args)} failed: {error}");
        return output.Trim();
    }

    public void Dispose()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                Directory.Delete(root, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
            {
                Thread.Sleep(100);
            }
        }
    }
}
