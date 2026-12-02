using System.Collections.Immutable;

namespace WorkItems;

public enum WorkItemState { Backlog, Ready, Working, NeedsHuman, Done }

public enum WorkItemErrorCode
{
    InvalidArgument, NotFound, ArchivedProject, QuestionRequired, AnswerRequired,
    StorageFailure, UnsupportedSchema, WorktreeFailed
}

public sealed class WorkItemException(WorkItemErrorCode code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public WorkItemErrorCode Code { get; } = code;
}

/// <summary>A named piece of work in a repository. A repository can have any number of projects.</summary>
/// <param name="RepoPath">Main checkout of the repository; worktrees are created beside it.</param>
/// <param name="Folder">Where the coordinating agent runs (the repository or one of its worktrees).</param>
/// <param name="ManagerSessionId">Agent conversation reused whenever the project is opened.</param>
public sealed record Project(Guid Id, string Name, string RepoPath, string Folder, string Goal,
    string? ManagerSessionId, bool IsArchived, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

public sealed record ProjectSummary(Project Project, int Backlog, int Ready, int Working, int NeedsHuman, int Done)
{
    public int Open => Backlog + Ready + Working + NeedsHuman;
}

public sealed record WorkItem(Guid ProjectId, int Number, string Title, string Description, WorkItemState State,
    string? Owner, string? Branch, string? Worktree, string? PullRequest, string? Result,
    ImmutableArray<int> DependsOn, string? Question, string? Answer, long Version,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public string? BaseRef { get; init; }
    public string? BaseCommit { get; init; }
}

public sealed record ProjectWorktree(string Path, string Branch, string BaseRef, string BaseCommit);

public sealed record WorkItemEvent(DateTimeOffset Timestamp, string Actor, string Text);

public sealed record WorkItemDraft(string Title, string Description = "", WorkItemState State = WorkItemState.Backlog,
    string? Owner = null, ImmutableArray<int> DependsOn = default);

/// <summary>
/// Partial update: null leaves a field unchanged; an empty string clears an optional text field.
/// Entering NeedsHuman requires <see cref="Question"/>; leaving it requires <see cref="Answer"/>.
/// </summary>
public sealed record WorkItemUpdate
{
    public string? Title { get; init; }
    public string? Description { get; init; }
    public WorkItemState? State { get; init; }
    public string? Owner { get; init; }
    public string? Branch { get; init; }
    public string? Worktree { get; init; }
    public string? BaseRef { get; init; }
    public string? BaseCommit { get; init; }
    public string? PullRequest { get; init; }
    public string? Result { get; init; }
    public ImmutableArray<int>? DependsOn { get; init; }
    public string? Question { get; init; }
    public string? Answer { get; init; }
    public string? Note { get; init; }
}
