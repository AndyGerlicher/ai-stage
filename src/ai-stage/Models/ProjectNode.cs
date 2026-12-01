using WorkItems;

namespace AiStage.Models;

/// <summary>A project board row. Updated in place from <see cref="ProjectSummary"/> snapshots.</summary>
internal sealed class ProjectNode : ObservableNode
{
    private string _name = "";
    private string _folder = "";
    private string _goal = "";
    private bool _isArchived;
    private string _location = "";
    private string _summary = "";
    private int _needsHuman;

    public required Guid Id { get; init; }
    public required string RepoPath { get; init; }

    public string Name { get => _name; private set => SetField(ref _name, value); }
    public string Folder { get => _folder; private set => SetField(ref _folder, value); }
    public string Goal { get => _goal; private set => SetField(ref _goal, value); }
    public bool IsArchived { get => _isArchived; private set => SetField(ref _isArchived, value); }

    /// <summary>Repository name, plus the worktree slot when the coordinator runs in one.</summary>
    public string Location { get => _location; private set => SetField(ref _location, value); }

    /// <summary>Item counts, e.g. "2 working · 3 ready · 5 done".</summary>
    public string Summary { get => _summary; private set => SetField(ref _summary, value); }

    public int NeedsHuman
    {
        get => _needsHuman;
        private set
        {
            if (SetField(ref _needsHuman, value))
                OnPropertyChanged(nameof(NeedsHumanText));
        }
    }

    public string NeedsHumanText => NeedsHuman == 0 ? "" : $"{NeedsHuman} need{(NeedsHuman == 1 ? "s" : "")} you";

    public static ProjectNode From(ProjectSummary summary, int worktrees = 0)
    {
        var node = new ProjectNode { Id = summary.Project.Id, RepoPath = summary.Project.RepoPath };
        node.Apply(summary, worktrees);
        return node;
    }

    public void Apply(ProjectSummary summary, int worktrees = 0)
    {
        var project = summary.Project;
        Name = project.Name;
        Folder = project.Folder;
        Goal = project.Goal;
        IsArchived = project.IsArchived;
        NeedsHuman = summary.NeedsHuman;
        string repoName = System.IO.Path.GetFileName(project.RepoPath);
        string? parent = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(project.Folder));
        string folder = parent is not null && parent.EndsWith(".wt", StringComparison.OrdinalIgnoreCase)
            ? $"wt\\{System.IO.Path.GetFileName(project.Folder)}" : System.IO.Path.GetFileName(project.Folder);
        Location = string.Equals(project.Folder, project.RepoPath, StringComparison.OrdinalIgnoreCase)
            ? repoName : $"{repoName} · {folder}";
        var parts = new[]
        {
            (summary.Working, "working"), (summary.Ready, "ready"), (summary.Backlog, "backlog"), (summary.Done, "done"),
        }.Where(part => part.Item1 > 0).Select(part => $"{part.Item1} {part.Item2}")
            .Append(worktrees == 0 ? null : $"{worktrees} worktree{(worktrees == 1 ? "" : "s")}")
            .OfType<string>().ToArray();
        Summary = IsArchived ? "archived" : parts.Length == 0 ? "no items yet" : string.Join(" · ", parts);
    }
}
