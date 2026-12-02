using System.Collections.Immutable;
using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using WorkItems;

namespace AiWorkItems;

[McpServerToolType]
public sealed class ProjectTools(WorkItemStore store, ProjectScope scope)
{
    private const string ActorDescription = "Who is making the change, e.g. a sub-agent's name. Default: agent.";

    [McpServerTool(Name = "get_project", ReadOnly = true, OpenWorld = false)]
    [Description("Read this project's name, goal, repository and item counts.")]
    public CallToolResult GetProject() => ToolResults.Run(() =>
    {
        var project = store.GetProject(scope.ProjectId);
        var items = store.ListItems(scope.ProjectId);
        return new
        {
            project.Name,
            project.Goal,
            Repository = project.RepoPath,
            project.Folder,
            project.IsArchived,
            BranchPrefix = scope.BranchPrefix,
            Counts = Enum.GetValues<WorkItemState>().ToDictionary(state => state.ToString(),
                state => items.Count(item => item.State == state)),
        };
    });

    [McpServerTool(Name = "list_items", ReadOnly = true, OpenWorld = false)]
    [Description("List the project's items, optionally only those in one state.")]
    public CallToolResult ListItems(
        [Description("Only items in this state.")] WorkItemState? state = null) =>
        ToolResults.Run(() => store.ListItems(scope.ProjectId).Where(item => state is null || item.State == state).ToArray());

    [McpServerTool(Name = "get_item", ReadOnly = true, OpenWorld = false)]
    [Description("Read one item with its history of changes and notes.")]
    public CallToolResult GetItem([Description("Item number.")] int item) => ToolResults.Run(() => new
    {
        Item = store.GetItem(scope.ProjectId, item),
        History = store.GetHistory(scope.ProjectId, item),
    });

    [McpServerTool(Name = "create_item", OpenWorld = false)]
    [Description("Add an item to the board.")]
    public CallToolResult CreateItem(
        [Description("Short title.")] string title,
        [Description("Scope, context and what done looks like.")] string description = "",
        [Description("Initial state. Default Backlog.")] WorkItemState state = WorkItemState.Backlog,
        [Description("Who owns it, if anyone.")] string? owner = null,
        [Description("Item numbers this depends on.")] int[]? dependsOn = null,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() => store.CreateItem(scope.ProjectId,
            new WorkItemDraft(title, description, state, owner, [.. dependsOn ?? []]), Actor(actor)));

    [McpServerTool(Name = "update_item", OpenWorld = false)]
    [Description("Change any fields of an item; omitted fields stay as they are and an empty string clears a field. " +
        "Any state change is allowed, except that leaving NeedsHuman requires the human's answer (use ask_human to enter it).")]
    public CallToolResult UpdateItem(
        [Description("Item number.")] int item,
        [Description("New title.")] string? title = null,
        [Description("New description.")] string? description = null,
        [Description("New state.")] WorkItemState? state = null,
        [Description("Who owns it.")] string? owner = null,
        [Description("Git branch for this work.")] string? branch = null,
        [Description("Absolute path of the worktree folder for this work.")] string? worktree = null,
        [Description("Git ref this item's worktree was based on.")] string? baseRef = null,
        [Description("Resolved commit SHA the worktree started from.")] string? baseCommit = null,
        [Description("Pull request URL.")] string? pullRequest = null,
        [Description("Outcome summary.")] string? result = null,
        [Description("Complete list of item numbers this depends on.")] int[]? dependsOn = null,
        [Description("The human's answer, when the item is in NeedsHuman.")] string? answer = null,
        [Description("Progress note to record with the change.")] string? note = null,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() =>
        {
            if (state == WorkItemState.NeedsHuman)
                throw new WorkItemException(WorkItemErrorCode.QuestionRequired, "Use ask_human to move an item to NeedsHuman.");
            return store.UpdateItem(scope.ProjectId, item, new WorkItemUpdate
            {
                Title = title,
                Description = description,
                State = state,
                Owner = owner,
                Branch = branch,
                Worktree = worktree,
                BaseRef = baseRef,
                BaseCommit = baseCommit,
                PullRequest = pullRequest,
                Result = result,
                DependsOn = dependsOn is null ? null : [.. dependsOn],
                Answer = answer,
                Note = note,
            }, Actor(actor));
        });

    [McpServerTool(Name = "add_note", OpenWorld = false)]
    [Description("Record progress or findings on an item.")]
    public CallToolResult AddNote(
        [Description("Item number.")] int item,
        [Description("The note.")] string note,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() => store.AddNote(scope.ProjectId, item, note, Actor(actor)));

    [McpServerTool(Name = "ask_human", OpenWorld = false)]
    [Description("Move an item to NeedsHuman with the question you need answered; it shows up as needing attention. " +
        "Also ask the question in the conversation. An answer recorded on the board does not notify or resume the agent; " +
        "check the item's Answer before continuing.")]
    public CallToolResult AskHuman(
        [Description("Item number.")] int item,
        [Description("The specific question.")] string question,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() => store.AskHuman(scope.ProjectId, item, question, Actor(actor)));

    [McpServerTool(Name = "delete_item", Destructive = true, OpenWorld = false)]
    [Description("Remove an item that shouldn't be on the board, e.g. a duplicate.")]
    public CallToolResult DeleteItem(
        [Description("Item number.")] int item,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() =>
        {
            store.DeleteItem(scope.ProjectId, item, Actor(actor));
            return new { Deleted = item };
        });

    [McpServerTool(Name = "create_worktree", OpenWorld = false)]
    [Description("Create a Git worktree on a new branch so work can proceed in parallel without sharing a checkout. " +
        "It lands in a short agent slot (<repo>.wt\\a<n>). The branch gets the user's prefix and is shortened to " +
        "lowercase kebab-case; existing branch names are refused. The resolved starting ref and commit are recorded. " +
        "For coding work that depends on another item's code, pass that item's branch or commit as startPoint; " +
        "item dependencies alone do not set Git ancestry. Optionally links the worktree to an item.")]
    public CallToolResult CreateWorktree(
        [Description("Short descriptive branch name, e.g. 'linux-scheduler'. Don't include item numbers; branches appear in PRs.")] string branch,
        [Description("Commit or branch to start from. Use the prerequisite item's branch or commit for dependent code. " +
            "Default: origin's default branch after fetching.")] string? startPoint = null,
        [Description("Item number to link the worktree and branch to.")] int? item = null,
        [Description(ActorDescription)] string? actor = null) =>
        ToolResults.Run(() =>
        {
            var project = store.GetProject(scope.ProjectId);
            if (project.IsArchived)
                throw new WorkItemException(WorkItemErrorCode.ArchivedProject, $"Project '{project.Name}' is archived.");
            if (item is { } number) store.GetItem(scope.ProjectId, number);
            var created = ProjectWorktrees.Create(project.RepoPath, scope.BranchPrefix, branch, startPoint);
            WorkItem? linked = item is { } n
                ? store.UpdateItem(scope.ProjectId, n, new()
                {
                    Branch = created.Branch,
                    Worktree = created.Path,
                    BaseRef = created.BaseRef,
                    BaseCommit = created.BaseCommit,
                }, Actor(actor))
                : null;
            return new { created.Path, created.Branch, created.BaseRef, created.BaseCommit, Item = linked };
        });

    private static string Actor(string? actor) => string.IsNullOrWhiteSpace(actor) ? "agent" : actor.Trim();
}
