using AiFrame.ViewModels;
using AiStage.Models;
using AiStage.Services;
using Microsoft.Data.Sqlite;
using WorkItems;
using Xunit;

namespace AiStage.Tests;

public sealed class ProjectBoardTests : IAsyncLifetime
{
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "project-board-data", Guid.NewGuid().ToString("N"));
    private WorkItemStore _store = null!;
    private Project _project = null!;
    private ProjectBoardViewModel _model = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _store = new WorkItemStore(Path.Combine(_root, "projects.db"));
        _project = _store.CreateProject("Linux migration", Path.Combine(_root, "repo"), Path.Combine(_root, "repo"));
        _model = await ProjectBoardViewModel.OpenAsync(_project.Id, _store);
    }

    public async Task DisposeAsync()
    {
        await _model.DisposeAsync();
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Questions_show_as_needing_you_until_answered()
    {
        var item = (await _model.CreateAsync(new("Pick a toolchain", Owner: "sub-agent A", State: WorkItemState.Working)))!;
        Assert.Null(await _model.UpdateAsync(item, new() { State = WorkItemState.NeedsHuman }));
        Assert.Contains("question", _model.ActionError, StringComparison.OrdinalIgnoreCase);

        item = (await _model.UpdateAsync(item, new() { Question = "Clang or GCC?" }))!;
        Assert.Equal(1, _model.NeedsHumanCount);
        Assert.Contains("1 needs you", _model.TabLabel);
        Assert.Single(_model.Columns.Single(column => column.State == WorkItemState.NeedsHuman).Items);

        item = (await _model.UpdateAsync(item, new() { Answer = "Clang" }))!;
        Assert.Equal((WorkItemState.Working, 0), (item.State, _model.NeedsHumanCount));
        Assert.Equal("▤ Board", _model.TabLabel);
    }

    [Fact]
    public async Task Polling_shows_changes_made_by_agents_in_other_processes()
    {
        _model.StartPolling();
        new WorkItemStore(_store.DatabasePath).CreateItem(_project.Id, new("From the agent"), "agent");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_model.Items.Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        Assert.Equal("From the agent", Assert.Single(_model.Items).Title);
    }

    [Fact]
    public async Task Archived_projects_are_read_only()
    {
        _store.SetArchived(_project.Id, true);
        await _model.RefreshAsync(force: true);
        Assert.False(_model.CanWrite);
        Assert.Null(await _model.CreateAsync(new("Nope")));
        Assert.Contains("archived", _model.ActionError);
    }

    [Fact]
    public async Task The_manager_conversation_id_is_created_once_and_kept()
    {
        var first = await _model.EnsureManagerSessionAsync();
        var second = await _model.EnsureManagerSessionAsync();
        Assert.False(string.IsNullOrEmpty(first.ManagerSessionId));
        Assert.Equal(first.ManagerSessionId, second.ManagerSessionId);
        Assert.Equal(first.ManagerSessionId, _store.GetProject(_project.Id).ManagerSessionId);
    }

    [Fact]
    public void Launcher_snapshot_links_worktrees_and_finds_finished_agent_worktrees()
    {
        string wt = Path.Combine(_root, "repo.wt");
        string working = Path.Combine(wt, "a1"), done = Path.Combine(wt, "a2"), orphan = Path.Combine(wt, "a3"),
            user = Path.Combine(wt, "1"), coordinator = Path.Combine(wt, "a4");
        void Link(string path, WorkItemState state)
        {
            var item = _store.CreateItem(_project.Id, new("Item"), "agent");
            _store.UpdateItem(_project.Id, item.Number, new() { Worktree = path, State = state }, "agent");
        }
        Link(working, WorkItemState.Working);
        Link(done, WorkItemState.Done);
        _store.CreateProject("Runs in a4", _project.RepoPath, coordinator);
        var archived = _store.CreateProject("Old", _project.RepoPath, _project.Folder);
        var old = _store.CreateItem(archived.Id, new("Old"), "agent");
        _store.UpdateItem(archived.Id, old.Number, new() { Worktree = orphan }, "agent");
        _store.SetArchived(archived.Id, true);

        var snapshot = ProjectBoardMonitor.Load(_store);
        Assert.Equal("Linux migration #1 · working", snapshot.TagFor(working.ToUpperInvariant() + "\\"));
        Assert.Equal("", snapshot.TagFor(orphan));
        Assert.Equal(2, snapshot.WorktreeCount(_project.Id));
        Assert.False(snapshot.IsFinished(working));
        Assert.True(snapshot.IsFinished(done));
        Assert.True(snapshot.IsFinished(orphan));
        Assert.False(snapshot.IsFinished(user));
        Assert.False(snapshot.IsFinished(coordinator));
    }

    [Fact]
    public void Repo_rows_hide_agent_worktrees_until_shown()
    {
        var repo = new RepoNode { Name = "repo", Path = Path.Combine(_root, "repo"), Branch = "main" };
        WorktreeNode Worktree(string slot) => new()
        {
            Name = slot, Path = Path.Combine(_root, "repo.wt", slot), Branch = "u/" + slot,
            ParentRepoPath = repo.Path, BranchPrefix = "u/",
        };
        repo.Worktrees.Add(Worktree("1"));
        repo.Worktrees.Add(Worktree("a1"));
        repo.Worktrees.Add(Worktree("a2"));
        repo.Worktrees[2].IsFinished = true;
        repo.FinishedAgentWorktrees = 1;

        Assert.Equal("", repo.AgentWorktreeText);
        Assert.Equal(3, repo.WorktreesView.Cast<WorktreeNode>().Count());

        repo.HasProjects = true;
        Assert.Equal("2 agent worktrees · 1 finished", repo.AgentWorktreeText);
        Assert.Equal(["1"], repo.WorktreesView.Cast<WorktreeNode>().Select(w => w.Name));
        repo.ShowAgentWorktrees = true;
        Assert.Equal(3, repo.WorktreesView.Cast<WorktreeNode>().Count());
    }

    [Fact]
    public async Task Launcher_does_not_create_a_database_until_a_project_is_created()
    {
        string path = Path.Combine(_root, "unused", "projects.db");
        using var monitor = new ProjectBoardMonitor(System.Windows.Threading.Dispatcher.CurrentDispatcher, path);
        ProjectSnapshot? published = null;
        monitor.Updated += snapshot => published = snapshot;

        await monitor.RefreshAsync(force: true);

        Assert.Same(ProjectSnapshot.Empty, published);
        Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
    }
}
