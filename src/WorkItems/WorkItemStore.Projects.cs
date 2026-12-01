using System.Collections.Immutable;
using Microsoft.Data.Sqlite;

namespace WorkItems;

public sealed partial class WorkItemStore
{
    public Project CreateProject(string name, string repoPath, string folder, string goal = "")
    {
        var now = DateTimeOffset.UtcNow;
        var project = new Project(Guid.NewGuid(), RequireText(name, "A project name is required."),
            FullPath(repoPath, "repository"), FullPath(folder, "folder"), goal?.Trim() ?? "", null, false, now, now);
        return Write((c, t) =>
        {
            Execute(c, t, "INSERT INTO Projects(Id, Payload) VALUES($id, $payload);",
                ("$id", project.Id), ("$payload", Serialize(project)));
            return project;
        });
    }

    public Project UpdateProject(Guid id, string name, string folder, string goal)
    {
        string trimmedName = RequireText(name, "A project name is required.");
        string fullFolder = FullPath(folder, "folder");
        return ChangeProject(id, project => project with { Name = trimmedName, Folder = fullFolder, Goal = goal?.Trim() ?? "" });
    }

    /// <summary>Records the agent conversation that reopening the project resumes; null starts a new one next time.</summary>
    public Project SetManagerSession(Guid id, string? sessionId) =>
        ChangeProject(id, project => project with { ManagerSessionId = Optional(sessionId) });

    public Project SetArchived(Guid id, bool archived) =>
        ChangeProject(id, project => project with { IsArchived = archived }, allowArchived: true);

    public Project GetProject(Guid id) => Read((c, t) => ReadProject(c, t, id));

    public ImmutableArray<ProjectSummary> ListProjects(bool includeArchived = false) => Read((c, t) =>
    {
        var counts = new Dictionary<(string, string), int>();
        using (var command = Command(c, t, "SELECT ProjectId, State, COUNT(*) FROM Items GROUP BY ProjectId, State;"))
        using (var reader = command.ExecuteReader())
            while (reader.Read())
                counts[(reader.GetString(0), reader.GetString(1))] = reader.GetInt32(2);

        var projects = ImmutableArray.CreateBuilder<ProjectSummary>();
        using (var command = Command(c, t, "SELECT Id, Payload FROM Projects WHERE Archived=0 OR $all;",
            ("$all", includeArchived)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                string id = reader.GetString(0);
                int Count(WorkItemState state) => counts.GetValueOrDefault((id, state.ToString()));
                projects.Add(new(Deserialize<Project>(reader.GetString(1)), Count(WorkItemState.Backlog),
                    Count(WorkItemState.Ready), Count(WorkItemState.Working), Count(WorkItemState.NeedsHuman),
                    Count(WorkItemState.Done)));
            }
        }
        return projects.OrderBy(summary => summary.Project.IsArchived)
            .ThenByDescending(summary => summary.Project.UpdatedAt).ToImmutableArray();
    });

    private Project ChangeProject(Guid id, Func<Project, Project> change, bool allowArchived = false) => Write((c, t) =>
    {
        var project = ReadProject(c, t, id, writable: !allowArchived);
        var updated = change(project) with { UpdatedAt = DateTimeOffset.UtcNow };
        Execute(c, t, "UPDATE Projects SET Payload=$payload, Archived=$archived WHERE Id=$id;",
            ("$payload", Serialize(updated)), ("$archived", updated.IsArchived), ("$id", id));
        return updated;
    });

    private static Project ReadProject(SqliteConnection c, SqliteTransaction t, Guid id, bool writable = false)
    {
        using var command = Command(c, t, "SELECT Payload FROM Projects WHERE Id=$id;", ("$id", id));
        if (command.ExecuteScalar() is not string payload)
            throw Error(WorkItemErrorCode.NotFound, $"Project {id:D} was not found.");
        var project = Deserialize<Project>(payload);
        if (writable && project.IsArchived)
            throw Error(WorkItemErrorCode.ArchivedProject, $"Project '{project.Name}' is archived and read-only.");
        return project;
    }

    private static void TouchProject(SqliteConnection c, SqliteTransaction t, Project project) =>
        Execute(c, t, "UPDATE Projects SET Payload=$payload WHERE Id=$id;",
            ("$payload", Serialize(project with { UpdatedAt = DateTimeOffset.UtcNow })), ("$id", project.Id));

    private static string FullPath(string path, string what)
    {
        RequireText(path, $"A {what} path is required.");
        try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim())); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw Error(WorkItemErrorCode.InvalidArgument, $"Invalid {what} path '{path}': {ex.Message}");
        }
    }
}
