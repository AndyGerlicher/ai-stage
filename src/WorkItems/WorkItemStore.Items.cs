using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace WorkItems;

public sealed partial class WorkItemStore
{
    public ImmutableArray<WorkItem> ListItems(Guid projectId) => Read((c, t) =>
    {
        ReadProject(c, t, projectId);
        using var command = Command(c, t, "SELECT Payload FROM Items WHERE ProjectId=$project ORDER BY Number;",
            ("$project", projectId));
        using var reader = command.ExecuteReader();
        var items = ImmutableArray.CreateBuilder<WorkItem>();
        while (reader.Read()) items.Add(Deserialize<WorkItem>(reader.GetString(0)));
        return items.ToImmutable();
    });

    public WorkItem GetItem(Guid projectId, int number) => Read((c, t) => ReadItem(c, t, projectId, number));

    public ImmutableArray<WorkItemEvent> GetHistory(Guid projectId, int number) => Read((c, t) =>
    {
        ReadItem(c, t, projectId, number);
        using var command = Command(c, t, """
            SELECT Timestamp, Actor, Text FROM History WHERE ProjectId=$project AND Number=$number ORDER BY Sequence;
            """, ("$project", projectId), ("$number", number));
        using var reader = command.ExecuteReader();
        var history = ImmutableArray.CreateBuilder<WorkItemEvent>();
        while (reader.Read())
            history.Add(new(new DateTimeOffset(reader.GetInt64(0), TimeSpan.Zero), reader.GetString(1), reader.GetString(2)));
        return history.ToImmutable();
    });

    public WorkItem CreateItem(Guid projectId, WorkItemDraft draft, string actor)
    {
        ArgumentNullException.ThrowIfNull(draft);
        string title = RequireText(draft.Title, "A title is required.");
        if (draft.State == WorkItemState.NeedsHuman)
            throw Error(WorkItemErrorCode.QuestionRequired, "Create the item first, then ask the question.");
        return Write((c, t) =>
        {
            var project = ReadProject(c, t, projectId, writable: true);
            int number = checked((int)Scalar<long>(c, t, "SELECT NextNumber FROM Projects WHERE Id=$id;", ("$id", projectId)));
            var dependsOn = Dependencies(c, t, projectId, number, draft.DependsOn);
            var now = DateTimeOffset.UtcNow;
            var item = new WorkItem(projectId, number, title, draft.Description?.Trim() ?? "", draft.State,
                Optional(draft.Owner), null, null, null, null, dependsOn, null, null, 1, now, now);
            Execute(c, t, """
                UPDATE Projects SET NextNumber=NextNumber+1 WHERE Id=$project;
                INSERT INTO Items(ProjectId, Number, State, Payload) VALUES($project, $number, $state, $payload);
                """, ("$project", projectId), ("$number", number), ("$state", item.State.ToString()),
                ("$payload", Serialize(item)));
            AddHistory(c, t, item, actor, $"created in {item.State}" + (item.Owner is null ? "" : $", owner {item.Owner}"));
            TouchProject(c, t, project);
            return item;
        });
    }

    public WorkItem UpdateItem(Guid projectId, int number, WorkItemUpdate update, string actor)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (update.Title is not null) RequireText(update.Title, "A title cannot be empty.");
        string? worktree = Optional(update.Worktree) is { } requestedWorktree ? WorktreePath(requestedWorktree) : update.Worktree;
        return WriteIfChanged((c, t) =>
        {
            var project = ReadProject(c, t, projectId, writable: true);
            var item = ReadItem(c, t, projectId, number);
            bool worktreeChanged = update.Worktree is not null && worktree != item.Worktree;
            var changes = new List<string>();
            var updated = item;

            if (update.Title is { } title && title.Trim() != item.Title)
            {
                updated = updated with { Title = title.Trim() };
                changes.Add($"title → {updated.Title}");
            }
            if (update.Description is { } description && description.Trim() != item.Description)
            {
                updated = updated with { Description = description.Trim() };
                changes.Add("description edited");
            }
            updated = Text(updated, update.Owner, item.Owner, "owner", (i, v) => i with { Owner = v }, changes);
            updated = Text(updated, update.Branch, item.Branch, "branch", (i, v) => i with { Branch = v }, changes);
            updated = Text(updated, worktree, item.Worktree, "worktree", (i, v) => i with { Worktree = v }, changes);
            if (worktreeChanged)
            {
                updated = Text(updated, "", updated.BaseRef, "base ref", (i, v) => i with { BaseRef = v }, changes);
                updated = Text(updated, "", updated.BaseCommit, "base commit", (i, v) => i with { BaseCommit = v }, changes);
            }
            updated = Text(updated, update.BaseRef, updated.BaseRef, "base ref", (i, v) => i with { BaseRef = v }, changes);
            updated = Text(updated, update.BaseCommit, updated.BaseCommit, "base commit", (i, v) => i with { BaseCommit = v }, changes);
            updated = Text(updated, update.PullRequest, item.PullRequest, "pull request", (i, v) => i with { PullRequest = v }, changes);
            updated = Text(updated, update.Result, item.Result, "result", (i, v) => i with { Result = v }, changes);
            if (update.DependsOn is { } requested)
            {
                var dependsOn = Dependencies(c, t, projectId, number, requested);
                if (!dependsOn.SequenceEqual(item.DependsOn))
                {
                    updated = updated with { DependsOn = dependsOn };
                    changes.Add(dependsOn.IsEmpty ? "dependencies cleared"
                        : "depends on " + string.Join(", ", dependsOn.Select(n => $"#{n}")));
                }
            }
            updated = ApplyAttention(updated, update, changes);
            if (Optional(update.Note) is { } note) changes.Add($"note: {note}");
            if (changes.Count == 0) return (item, false);

            updated = updated with { Version = item.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
            Execute(c, t, "UPDATE Items SET State=$state, Payload=$payload WHERE ProjectId=$project AND Number=$number;",
                ("$state", updated.State.ToString()), ("$payload", Serialize(updated)),
                ("$project", projectId), ("$number", number));
            AddHistory(c, t, updated, actor, string.Join("\n", changes));
            TouchProject(c, t, project);
            return (updated, true);
        });
    }

    public WorkItem AddNote(Guid projectId, int number, string note, string actor) =>
        UpdateItem(projectId, number, new() { Note = RequireText(note, "A note is required.") }, actor);

    public WorkItem AskHuman(Guid projectId, int number, string question, string actor) =>
        UpdateItem(projectId, number, new() { Question = RequireText(question, "A question is required.") }, actor);

    /// <summary>
    /// Records the human's answer and leaves NeedsHuman. Without <paramref name="next"/>, owned work returns to
    /// Working and unowned work to Ready.
    /// </summary>
    public WorkItem Answer(Guid projectId, int number, string answer, string actor, WorkItemState? next = null) =>
        UpdateItem(projectId, number, new() { Answer = RequireText(answer, "An answer is required."), State = next }, actor);

    public void DeleteItem(Guid projectId, int number, string actor) => Write((c, t) =>
    {
        var project = ReadProject(c, t, projectId, writable: true);
        ReadItem(c, t, projectId, number);
        Execute(c, t, """
            DELETE FROM Items WHERE ProjectId=$project AND Number=$number;
            DELETE FROM History WHERE ProjectId=$project AND Number=$number;
            """, ("$project", projectId), ("$number", number));
        using (var command = Command(c, t, "SELECT Payload FROM Items WHERE ProjectId=$project;", ("$project", projectId)))
        {
            var dependents = new List<WorkItem>();
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var item = Deserialize<WorkItem>(reader.GetString(0));
                    if (item.DependsOn.Contains(number)) dependents.Add(item);
                }
            foreach (var item in dependents)
            {
                var updated = item with { DependsOn = item.DependsOn.Remove(number), Version = item.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
                Execute(c, t, "UPDATE Items SET Payload=$payload WHERE ProjectId=$project AND Number=$number;",
                    ("$payload", Serialize(updated)), ("$project", projectId), ("$number", item.Number));
                AddHistory(c, t, updated, actor, $"dependency #{number} removed (item deleted)");
            }
        }
        TouchProject(c, t, project);
        return 0;
    });

    /// <summary>Clears the worktree link on every active-project item that points at <paramref name="worktreePath"/>.</summary>
    public int DetachWorktree(string worktreePath, string actor, string reason)
    {
        string path = FullPath(worktreePath, "worktree");
        return WriteIfChanged((c, t) =>
        {
            var linked = new List<WorkItem>();
            using (var command = Command(c, t, """
                SELECT i.Payload FROM Items i JOIN Projects p ON p.Id = i.ProjectId WHERE p.Archived = 0;
                """))
            using (var reader = command.ExecuteReader())
                while (reader.Read())
                {
                    var item = Deserialize<WorkItem>(reader.GetString(0));
                    if (item.Worktree is { } linkedPath && string.Equals(Path.TrimEndingDirectorySeparator(linkedPath), path,
                        StringComparison.OrdinalIgnoreCase))
                        linked.Add(item);
                }
            foreach (var item in linked)
            {
                var updated = item with { Worktree = null, Version = item.Version + 1, UpdatedAt = DateTimeOffset.UtcNow };
                Execute(c, t, "UPDATE Items SET Payload=$payload WHERE ProjectId=$project AND Number=$number;",
                    ("$payload", Serialize(updated)), ("$project", item.ProjectId), ("$number", item.Number));
                AddHistory(c, t, updated, actor, $"worktree unlinked: {reason}");
            }
            return (linked.Count, linked.Count > 0);
        });
    }

    /// <summary>Worktree links must be absolute so ai-stage can match them to folders; stored normalized.</summary>
    private static string WorktreePath(string path) => Path.IsPathFullyQualified(path)
        ? FullPath(path, "worktree")
        : throw Error(WorkItemErrorCode.InvalidArgument, $"Worktree '{path}' must be an absolute folder path.");

    private static WorkItem ApplyAttention(WorkItem item, WorkItemUpdate update, List<string> changes)
    {
        string? question = Optional(update.Question);
        string? answer = Optional(update.Answer);
        if (update.Question is not null && question is null)
            throw Error(WorkItemErrorCode.QuestionRequired, "The question cannot be empty.");
        if (update.Answer is not null && answer is null)
            throw Error(WorkItemErrorCode.AnswerRequired, "The answer cannot be empty.");

        var target = update.State ?? (question is not null ? WorkItemState.NeedsHuman : item.State);
        bool waiting = item.State == WorkItemState.NeedsHuman;
        if (answer is not null && !waiting)
            throw Error(WorkItemErrorCode.InvalidArgument, $"#{item.Number} is not waiting on a question.");
        if (answer is not null && update.State is null)
            target = item.Owner is null ? WorkItemState.Ready : WorkItemState.Working;

        if (target == WorkItemState.NeedsHuman)
        {
            if (question is null && !waiting)
                throw Error(WorkItemErrorCode.QuestionRequired, "Moving to Needs human requires the question you need answered.");
            if (answer is not null)
                throw Error(WorkItemErrorCode.InvalidArgument, "An answer moves the item out of Needs human.");
            if (question is not null && question != item.Question)
            {
                changes.Add(waiting ? $"question → {question}" : $"needs human: {question}");
                return item with { State = target, Question = question, Answer = null };
            }
            return item;
        }

        if (waiting && answer is null)
            throw Error(WorkItemErrorCode.AnswerRequired,
                $"#{item.Number} is waiting on: {item.Question} Record the answer to move it out of Needs human.");
        if (question is not null)
            throw Error(WorkItemErrorCode.InvalidArgument, "A question moves the item to Needs human.");
        if (answer is not null) changes.Add($"answer: {answer}");
        if (target != item.State) changes.Add($"{item.State} → {target}");
        return item with { State = target, Answer = answer ?? item.Answer };
    }

    private static WorkItem Text(WorkItem item, string? requested, string? current, string label,
        Func<WorkItem, string?, WorkItem> set, List<string> changes)
    {
        if (requested is null) return item;
        string? value = Optional(requested);
        if (value == current) return item;
        changes.Add(value is null ? $"{label} cleared" : $"{label} → {value}");
        return set(item, value);
    }

    private static ImmutableArray<int> Dependencies(SqliteConnection c, SqliteTransaction t, Guid projectId, int number,
        ImmutableArray<int> requested)
    {
        if (requested.IsDefaultOrEmpty) return [];
        var result = requested.Distinct().Order().ToImmutableArray();
        foreach (int dependency in result)
        {
            if (dependency == number)
                throw Error(WorkItemErrorCode.InvalidArgument, "An item cannot depend on itself.");
            if (Scalar<long>(c, t, "SELECT COUNT(*) FROM Items WHERE ProjectId=$project AND Number=$number;",
                ("$project", projectId), ("$number", dependency)) == 0)
                throw Error(WorkItemErrorCode.NotFound, $"Dependency #{dependency} does not exist in this project.");
        }
        return result;
    }

    private static WorkItem ReadItem(SqliteConnection c, SqliteTransaction t, Guid projectId, int number)
    {
        ReadProject(c, t, projectId);
        using var command = Command(c, t, "SELECT Payload FROM Items WHERE ProjectId=$project AND Number=$number;",
            ("$project", projectId), ("$number", number));
        return command.ExecuteScalar() is string payload ? Deserialize<WorkItem>(payload)
            : throw Error(WorkItemErrorCode.NotFound, $"Item #{number} does not exist in this project.");
    }

    private static void AddHistory(SqliteConnection c, SqliteTransaction t, WorkItem item, string actor, string text) =>
        Execute(c, t, """
            INSERT INTO History(ProjectId, Number, Timestamp, Actor, Text) VALUES($project, $number, $now, $actor, $text);
            """, ("$project", item.ProjectId), ("$number", item.Number), ("$now", item.UpdatedAt.UtcTicks),
            ("$actor", Actor(actor)), ("$text", text));
}
