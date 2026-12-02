using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Xunit;

namespace WorkItems.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
    private readonly WorkItemStore store;
    private readonly Project project;

    public StoreTests()
    {
        Directory.CreateDirectory(root);
        store = new WorkItemStore(Path.Combine(root, "projects.db"));
        project = store.CreateProject("Linux migration", Path.Combine(root, "repo"), Path.Combine(root, "repo"), "Make it build");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void A_repository_can_hold_several_projects_with_independent_numbering_and_counts()
    {
        var other = store.CreateProject("Bug bash", project.RepoPath, project.Folder);
        store.CreateItem(project.Id, new("First"), "agent");
        var working = store.CreateItem(project.Id, new("Second", State: WorkItemState.Working), "agent");
        store.AskHuman(project.Id, working.Number, "Which toolchain?", "agent");
        Assert.Equal(1, store.CreateItem(other.Id, new("Elsewhere"), "agent").Number);

        var summaries = store.ListProjects().ToDictionary(summary => summary.Project.Id);
        Assert.Equal((1, 1, 2), (summaries[project.Id].Backlog, summaries[project.Id].NeedsHuman, summaries[project.Id].Open));
        Assert.Equal(1, summaries[other.Id].Backlog);
        Assert.Equal(["First", "Second"], store.ListItems(project.Id).Select(item => item.Title));
    }

    [Fact]
    public void Any_state_change_is_allowed_and_recorded_with_its_note()
    {
        var item = store.CreateItem(project.Id, new("Port the scheduler"), "manager");
        long revision = store.GetRevision();
        item = store.UpdateItem(project.Id, item.Number, new() { State = WorkItemState.Done, Result = "Shipped", Note = "skipped review" }, "manager");
        item = store.UpdateItem(project.Id, item.Number, new() { State = WorkItemState.Working, Owner = "sub-agent A" }, "manager");

        Assert.Equal((WorkItemState.Working, "sub-agent A", "Shipped", 3L), (item.State, item.Owner, item.Result, item.Version));
        Assert.True(store.GetRevision() > revision);
        var history = store.GetHistory(project.Id, item.Number);
        Assert.Equal(3, history.Length);
        Assert.Contains("Backlog → Done", history[1].Text);
        Assert.Contains("note: skipped review", history[1].Text);
        Assert.Equal("manager", history[2].Actor);
    }

    [Fact]
    public void Updates_change_only_supplied_fields_and_empty_strings_clear_them()
    {
        var item = store.CreateItem(project.Id, new("Item", "Details", Owner: "A"), "agent");
        item = store.UpdateItem(project.Id, item.Number, new()
        {
            Branch = "user/linux",
            BaseRef = "user/previous",
            BaseCommit = "abc123",
            PullRequest = "https://example/pr/1",
        }, "agent");
        item = store.UpdateItem(project.Id, item.Number, new() { Owner = "", Title = "Renamed" }, "agent");

        Assert.Equal(("Renamed", "Details", (string?)null, "user/linux", "user/previous", "abc123", "https://example/pr/1"),
            (item.Title, item.Description, item.Owner, item.Branch, item.BaseRef, item.BaseCommit, item.PullRequest));
        var unchanged = store.UpdateItem(project.Id, item.Number, new() { Title = "Renamed" }, "agent");
        Assert.Equal(item.Version, unchanged.Version);
    }

    [Fact]
    public void Needs_human_requires_a_question_to_enter_and_an_answer_to_leave()
    {
        var item = store.CreateItem(project.Id, new("Decide", Owner: "sub-agent B", State: WorkItemState.Working), "agent");
        Assert.Equal(WorkItemErrorCode.QuestionRequired, Throws(() =>
            store.UpdateItem(project.Id, item.Number, new() { State = WorkItemState.NeedsHuman }, "agent")));

        item = store.AskHuman(project.Id, item.Number, "Keep the Windows path?", "agent");
        Assert.Equal((WorkItemState.NeedsHuman, "Keep the Windows path?"), (item.State, item.Question));
        Assert.Equal(WorkItemErrorCode.AnswerRequired, Throws(() =>
            store.UpdateItem(project.Id, item.Number, new() { State = WorkItemState.Ready }, "agent")));
        item = store.UpdateItem(project.Id, item.Number, new() { Note = "still waiting", Owner = "sub-agent C" }, "agent");
        Assert.Equal(WorkItemState.NeedsHuman, item.State);

        item = store.Answer(project.Id, item.Number, "Yes, keep it", "user");
        Assert.Equal((WorkItemState.Working, "Yes, keep it"), (item.State, item.Answer));
        Assert.Equal(WorkItemErrorCode.InvalidArgument, Throws(() => store.Answer(project.Id, item.Number, "again", "user")));

        var unowned = store.CreateItem(project.Id, new("Unowned"), "agent");
        store.AskHuman(project.Id, unowned.Number, "Is this needed?", "agent");
        Assert.Equal(WorkItemState.Ready, store.Answer(project.Id, unowned.Number, "Yes", "user").State);
        Assert.Equal(WorkItemState.Done, store.UpdateItem(project.Id, unowned.Number,
            new() { Question = "Done?" }, "agent") is var asked && asked.State == WorkItemState.NeedsHuman
            ? store.Answer(project.Id, unowned.Number, "Already done", "user", WorkItemState.Done).State : default);
    }

    [Fact]
    public void Dependencies_must_exist_and_are_removed_when_their_item_is_deleted()
    {
        var first = store.CreateItem(project.Id, new("First"), "agent");
        var second = store.CreateItem(project.Id, new("Second", DependsOn: [first.Number]), "agent");
        Assert.Equal(WorkItemErrorCode.NotFound, Throws(() =>
            store.UpdateItem(project.Id, second.Number, new() { DependsOn = [99] }, "agent")));
        Assert.Equal(WorkItemErrorCode.InvalidArgument, Throws(() =>
            store.UpdateItem(project.Id, second.Number, new() { DependsOn = [second.Number] }, "agent")));

        store.DeleteItem(project.Id, first.Number, "user");
        Assert.Empty(store.GetItem(project.Id, second.Number).DependsOn);
        Assert.Equal(WorkItemErrorCode.NotFound, Throws(() => store.GetItem(project.Id, first.Number)));
        Assert.Equal(3, store.CreateItem(project.Id, new("Third"), "agent").Number);
    }

    [Fact]
    public void Archived_projects_are_hidden_and_read_only_until_restored()
    {
        var item = store.CreateItem(project.Id, new("Keep"), "agent");
        store.SetArchived(project.Id, true);
        Assert.DoesNotContain(store.ListProjects(), summary => summary.Project.Id == project.Id);
        Assert.Contains(store.ListProjects(includeArchived: true), summary => summary.Project.Id == project.Id);
        Assert.Single(store.ListItems(project.Id));
        Assert.Equal(WorkItemErrorCode.ArchivedProject, Throws(() => store.AddNote(project.Id, item.Number, "x", "agent")));

        store.SetArchived(project.Id, false);
        store.AddNote(project.Id, item.Number, "back", "agent");
    }

    [Fact]
    public void Project_settings_and_manager_session_persist()
    {
        var updated = store.UpdateProject(project.Id, "Linux port", Path.Combine(root, "repo.wt", "1"), "New goal");
        store.SetManagerSession(project.Id, "session-1");
        var reopened = new WorkItemStore(store.DatabasePath).GetProject(project.Id);
        Assert.Equal(("Linux port", updated.Folder, "New goal", "session-1"),
            (reopened.Name, reopened.Folder, reopened.Goal, reopened.ManagerSessionId));
        Assert.Null(store.SetManagerSession(project.Id, null).ManagerSessionId);
    }

    [Fact]
    public void Detaching_a_worktree_clears_links_and_records_why()
    {
        string worktree = Path.Combine(root, "repo.wt", "2");
        var item = store.CreateItem(project.Id, new("Linked"), "agent");
        store.UpdateItem(project.Id, item.Number, new() { Worktree = worktree + "\\", Branch = "user/x" }, "agent");

        Assert.Equal(1, store.DetachWorktree(worktree, "user", "deleted"));
        item = store.GetItem(project.Id, item.Number);
        Assert.Equal(((string?)null, "user/x"), (item.Worktree, item.Branch));
        Assert.Contains("deleted", store.GetHistory(project.Id, item.Number)[^1].Text);
    }

    [Fact]
    public async Task Concurrent_writers_from_separate_processes_do_not_lose_updates()
    {
        var item = store.CreateItem(project.Id, new("Shared"), "agent");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(index => Task.Run(() =>
            new WorkItemStore(store.DatabasePath).AddNote(project.Id, item.Number, $"note {index}", $"agent {index}"))));
        Assert.Equal(9, store.GetItem(project.Id, item.Number).Version);
        Assert.Equal(9, store.GetHistory(project.Id, item.Number).Length);
    }

    [Fact]
    public void Foreign_or_newer_databases_are_rejected()
    {
        string foreign = Path.Combine(root, "foreign.db");
        using (var connection = new SqliteConnection($"Data Source={foreign};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE Other(Id INTEGER);";
            command.ExecuteNonQuery();
        }
        Assert.Equal(WorkItemErrorCode.UnsupportedSchema, Throws(() => new WorkItemStore(foreign)));

        using (var connection = new SqliteConnection($"Data Source={store.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version=2;";
            command.ExecuteNonQuery();
        }
        Assert.Equal(WorkItemErrorCode.UnsupportedSchema, Throws(() => new WorkItemStore(store.DatabasePath)));
    }

    [Fact]
    public async Task Agent_worktrees_get_short_agent_slots_and_new_normalized_branches()
    {
        string repo = Path.Combine(root, "git", "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        Git(repo, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "--allow-empty", "-m", "init");
        Directory.CreateDirectory(Path.Combine(root, "git", "repo.wt", "1"));
        Directory.CreateDirectory(Path.Combine(root, "git", "repo.wt", "a1"));

        var created = ProjectWorktrees.Create(repo, "user/", "Split: Scheduler PR", "HEAD");
        string path = created.Path;
        string branch = created.Branch;
        Assert.Equal(Path.Combine(root, "git", "repo.wt", "a2"), path);
        Assert.Equal("user/split-scheduler-pr", branch);
        Assert.Equal(branch, Git(path, "branch", "--show-current"));
        Assert.Equal("HEAD", created.BaseRef);
        Assert.Equal(Git(repo, "rev-parse", "HEAD"), created.BaseCommit);
        Assert.Equal(created.BaseCommit, Git(path, "rev-parse", "HEAD"));
        var dependent = ProjectWorktrees.Create(repo, "user/", "Follow-up", branch);
        Assert.Equal(branch, dependent.BaseRef);
        Assert.Equal(created.BaseCommit, dependent.BaseCommit);
        Assert.Equal(dependent.BaseCommit, Git(dependent.Path, "rev-parse", "HEAD"));
        Assert.Equal(WorkItemErrorCode.WorktreeFailed,
            Throws(() => ProjectWorktrees.Create(repo, "user/", "Missing base", "missing-base")));
        Assert.True(ProjectWorktrees.IsAgentSlot(path));
        Assert.False(ProjectWorktrees.IsAgentSlot(Path.Combine(root, "git", "repo.wt", "1")));
        Assert.Equal(WorkItemErrorCode.InvalidArgument,
            Throws(() => ProjectWorktrees.Create(repo, "user/", "user/split-scheduler-pr", "HEAD")));

        var parallel = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(index => Task.Run(() => ProjectWorktrees.Create(repo, "user/", $"parallel-{index}", "HEAD"))));
        Assert.Equal(4, parallel.Select(created => created.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Worktree_links_must_be_absolute_and_are_stored_normalized()
    {
        var item = store.CreateItem(project.Id, new("Linked"), "agent");
        Assert.Equal(WorkItemErrorCode.InvalidArgument,
            Throws(() => store.UpdateItem(project.Id, item.Number, new() { Worktree = @"..\repo.wt\a1" }, "agent")));

        item = store.UpdateItem(project.Id, item.Number, new()
        {
            Worktree = root.Replace('\\', '/') + "/repo.wt/a1/",
            BaseRef = "main",
            BaseCommit = "abc123",
        }, "agent");
        Assert.Equal(Path.Combine(root, "repo.wt", "a1"), item.Worktree);
        item = store.UpdateItem(project.Id, item.Number, new() { Worktree = Path.Combine(root, "repo.wt", "a2") }, "agent");
        Assert.Null(item.BaseRef);
        Assert.Null(item.BaseCommit);
    }

    [Fact]
    public void Updates_that_change_nothing_do_not_wake_pollers()
    {
        var item = store.CreateItem(project.Id, new("Same", Owner: "agent A"), "agent");
        long revision = store.GetRevision();
        store.UpdateItem(project.Id, item.Number, new() { Title = "Same", Owner = "agent A" }, "agent");
        Assert.Equal(0, store.DetachWorktree(Path.Combine(root, "nothing-links-here"), "user", "deleted"));
        Assert.Equal(revision, store.GetRevision());
    }

    [Theory]
    [InlineData("", "Fix the Linux build", "fix-the-linux-build")]
    [InlineData("dev/me/", "dev/me/linux/Toolchain", "dev/me/linux/toolchain")]
    [InlineData("", "a very long branch name that keeps going and going forever", "a-very-long-branch-name-that-keeps-going")]
    [InlineData("u/", "--weird__chars!!", "u/weird-chars")]
    public void Branch_names_are_prefixed_kebab_case_and_short(string prefix, string input, string expected) =>
        Assert.Equal(expected, ProjectWorktrees.NormalizeBranch(prefix, input));

    [Fact]
    public void Branch_names_need_a_letter_or_digit() =>
        Assert.Equal(WorkItemErrorCode.InvalidArgument, Throws(() => ProjectWorktrees.NormalizeBranch("u/", "#!")));

    private static WorkItemErrorCode Throws(Func<object?> action) => Assert.Throws<WorkItemException>(action).Code;
    private static WorkItemErrorCode Throws(Action action) => Assert.Throws<WorkItemException>(action).Code;

    private static string Git(string directory, params string[] args)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return output.Trim();
    }
}
