using System.IO;
using System.Windows.Threading;
using WorkItems;

namespace AiStage.Services;

internal sealed record WorktreeLink(Guid ProjectId, string ProjectName, int Number, WorkItemState State);

internal sealed record ProjectSnapshot(IReadOnlyList<ProjectSummary> Projects,
    IReadOnlyDictionary<string, IReadOnlyList<WorktreeLink>> WorktreeLinks)
{
    public static readonly ProjectSnapshot Empty = new([], new Dictionary<string, IReadOnlyList<WorktreeLink>>());

    public IReadOnlyList<WorktreeLink> LinksFor(string worktreePath) =>
        WorktreeLinks.TryGetValue(Path.TrimEndingDirectorySeparator(worktreePath), out var links) ? links : [];

    /// <summary>e.g. "Linux migration #4 · working"; empty when the worktree isn't linked to an active project.</summary>
    public string TagFor(string worktreePath) => string.Join(", ", LinksFor(worktreePath).Select(link =>
        $"{link.ProjectName} #{link.Number} · {(link.State == WorkItemState.NeedsHuman ? "needs you" : link.State.ToString().ToLowerInvariant())}"));

    /// <summary>
    /// An agent worktree is finished when no open item of an active project links to it and no project
    /// coordinator runs in it.
    /// </summary>
    public bool IsFinished(string worktreePath) =>
        ProjectWorktrees.IsAgentSlot(worktreePath)
        && LinksFor(worktreePath).All(link => link.State == WorkItemState.Done)
        && !Projects.Any(summary => !summary.Project.IsArchived && string.Equals(
            Path.TrimEndingDirectorySeparator(summary.Project.Folder), Path.TrimEndingDirectorySeparator(worktreePath),
            StringComparison.OrdinalIgnoreCase));

    public int WorktreeCount(Guid projectId) =>
        WorktreeLinks.Values.Count(links => links.Any(link => link.ProjectId == projectId));
}

/// <summary>
/// Polls the shared project database (a single revision read when nothing changed) and publishes
/// project summaries plus the worktrees linked to project items, on the UI thread.
/// </summary>
internal sealed class ProjectBoardMonitor : IDisposable
{
    private readonly DispatcherTimer _timer;
    private readonly string _databasePath;
    private WorkItemStore? _store;
    private long _revision = -1;
    private bool _refreshing;
    private bool _publishedEmpty;

    public ProjectBoardMonitor(Dispatcher dispatcher, string? databasePath = null)
    {
        _databasePath = databasePath ?? WorkItemStore.DefaultDatabasePath;
        _timer = new DispatcherTimer(TimeSpan.FromSeconds(2), DispatcherPriority.Background,
            async (_, _) => await RefreshAsync(), dispatcher);
    }

    public event Action<ProjectSnapshot>? Updated;
    public event Action<string>? Failed;

    /// <summary>
    /// Opens (and creates, if needed) the database on first use so construction can't fail on the UI thread.
    /// Call it only for actions that need the database, such as creating a project.
    /// </summary>
    public Task<WorkItemStore> GetStoreAsync() => _store is not null
        ? Task.FromResult(_store)
        : Task.Run(() => _store ??= new WorkItemStore(_databasePath));

    public void Start()
    {
        _timer.Start();
        _ = RefreshAsync(force: true);
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            // Until someone creates a project there's no database; don't create one just by watching.
            if (_store is null && !await Task.Run(() => File.Exists(_databasePath)))
            {
                if (force || !_publishedEmpty)
                {
                    _publishedEmpty = true;
                    Updated?.Invoke(ProjectSnapshot.Empty);
                }
                return;
            }
            var store = await GetStoreAsync();
            long known = force ? -1 : _revision;
            var snapshot = await Task.Run(() =>
            {
                long revision = store.GetRevision();
                ProjectSnapshot? loaded = revision == known ? null : Load(store);
                return (Revision: revision, Loaded: loaded);
            });
            _revision = snapshot.Revision;
            if (snapshot.Loaded is { } loaded) Updated?.Invoke(loaded);
        }
        catch (Exception ex)
        {
            _revision = -1;
            Failed?.Invoke(ex.Message);
        }
        finally
        {
            _refreshing = false;
        }
    }

    internal static ProjectSnapshot Load(WorkItemStore store)
    {
        var projects = store.ListProjects(includeArchived: true);
        var links = new Dictionary<string, List<WorktreeLink>>(StringComparer.OrdinalIgnoreCase);
        foreach (var summary in projects.Where(summary => !summary.Project.IsArchived))
        {
            foreach (var item in store.ListItems(summary.Project.Id).Where(item => item.Worktree is not null))
            {
                string key = Path.TrimEndingDirectorySeparator(item.Worktree!);
                if (!links.TryGetValue(key, out var list)) links[key] = list = [];
                list.Add(new(summary.Project.Id, summary.Project.Name, item.Number, item.State));
            }
        }
        return new(projects, links.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<WorktreeLink>)pair.Value,
            StringComparer.OrdinalIgnoreCase));
    }

    public void Dispose() => _timer.Stop();
}
