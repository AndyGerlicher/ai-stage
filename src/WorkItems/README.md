# WorkItems

Non-WPF `net11.0` SQLite store for projects and their boards, shared by ai-stage,
ai-frame and the `ai-workitems` MCP server. No agent execution or scheduling.

- **Project**: a name, the repository (`RepoPath`), the folder its coordinating
  agent runs in (`Folder`), a goal, and the agent conversation it resumes
  (`ManagerSessionId`). A repository can have any number of projects.
- **Item**: numbered per project (`#1`, `#2`, …; numbers aren't reused). Title,
  description, state, owner label, branch, worktree, pull request, result,
  dependencies (item numbers), and the latest question/answer.
- **History**: every change and note, with who made it.

## Rules

Writes are last-write-wins; there's no version check or claim step. Any state
can move to any other, with one exception: **NeedsHuman** needs a question to
enter and an answer to leave. `Answer` without a target state returns owned
items to Working and unowned ones to Ready. Archived projects are read only.

## Usage

```csharp
var store = new WorkItemStore();          // %LOCALAPPDATA%\ai-stage\work-items\projects.db
var project = store.CreateProject("Linux migration", repoPath, folder, goal);
var item = store.CreateItem(project.Id, new WorkItemDraft("Port the scheduler"), actor: "agent");
store.UpdateItem(project.Id, item.Number, new WorkItemUpdate { State = WorkItemState.Working, Owner = "sub-agent A" }, "agent");
store.AskHuman(project.Id, item.Number, "Keep the Windows path?", "agent");
store.Answer(project.Id, item.Number, "Yes", Environment.UserName);
```

`WorkItemUpdate` is partial: null leaves a field alone, an empty string clears it.
Worktree links must be absolute paths; they're stored normalized. Updates that change
nothing don't bump the revision.
Errors are `WorkItemException` with a machine-readable `Code`.

`GetRevision()` increases with every committed change to any project; poll it
(cheap) and reload when it changes. Every call opens a short-lived connection, so
the store is safe to use from several processes at once (WAL, 5-second busy wait).
Run calls off the UI thread.

`DetachWorktree(path, …)` clears item links to a worktree that was reset or
deleted. `ProjectWorktrees.Create(repo, prefix, branch, startPoint)` adds a worktree
in the next agent slot (`<repo>.wt\a<n>`) on a new branch normalized by
`NormalizeBranch` (prefix, lowercase kebab-case, at most 40 characters); existing
branch names are refused. `IsAgentSlot(path)` identifies agent worktrees.
