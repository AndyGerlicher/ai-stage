# ai-stage

A fast, opinionated way to manage AI coding **sessions** across your repos and worktrees on Windows — without giving up the CLI you already like.

<p align="center">
  <img width="720" alt="ai-stage — repo and worktree session manager" src="https://github.com/user-attachments/assets/3460235c-dfd3-4479-abcc-5864ce0f82d8" />
</p>

When you open a session, you get an **Agent + CLI** pair docked side-by-side, both pinned to the same repo or worktree folder. Switch between them with a keystroke and keep working.

<p align="center">
  <img width="720" alt="ai-frame — Agent and CLI tabs in a single window" src="https://github.com/user-attachments/assets/6c620b3f-3ab1-4f53-a296-1cdeed8a4c3b" />
</p>

## Design principles

1. **Sessions, repos, and worktrees — fast.** ai-stage is a launcher and session manager. Add a repo, spin up a worktree, start a Copilot session against it, and jump back to it later. Counts on each row tell you what's already running where.
2. **Don't reinvent the terminal.** The CLI UI is already great — ai-stage doesn't try to re-render it, recolor it, or wrap it in a chat box. Each session is just a Windows Terminal hosting your Agent and a Dev Cmd shell, framed in a window so you can flip between them with `Ctrl+Tab`.

## What's in this repo

| Project | Role |
|---|---|
| **ai-stage** | The session manager (top image). Lists repos, worktrees, and active sessions. Launches `ai-frame` for each session. |
| **ai-frame** | The per-session window (bottom image). Embeds two Windows Terminal tabs — Agent and CLI — both pinned to the session folder, plus a board tab for projects. See [`src/ai-frame/README.md`](src/ai-frame/README.md). |
| **AgentSessions** | Shared library that discovers and tracks running agent sessions (e.g. GitHub Copilot CLI). |
| **WorkItems** | Shared local storage for projects and their boards. |
| **ai-workitems** | Project-scoped stdio MCP tools the coordinating agent uses. |

## How a session works

- ai-stage launches `ai-frame.exe <folder>`.
- ai-frame opens **two Windows Terminal instances** and parents them into a single WPF window via Win32 `SetParent` — Windows Terminal still does all the rendering.
- Tab 1 runs your **Agent** (e.g. GitHub Copilot CLI). Tab 2 is a **VS Developer Command Prompt** in the same folder.
- `Ctrl+Tab` flips between them. Close the window, the session ends. Reopen it from ai-stage to come right back.

## Projects

For bigger efforts, a **project** gives one coordinating agent a board to plan
and delegate with. A repository can have any number of projects (say, "Linux
migration" alongside "Flaky test cleanup"), and small fixes keep using plain
sessions.

- Create one with the **New project** button on a repository row, or the **+**
  in the **PROJECTS** section. Give it a name and a goal, and pick where the
  coordinator runs (the main checkout or a worktree).
- Opening a project launches ai-frame with a **Board** tab next to Agent and
  Console. The agent gets the board's MCP tools and a short brief: coordinate,
  prefer focused sub-agents for substantial work, keep the board current at
  milestones, and ask you through **Needs you**. How it splits and assigns work
  is up to the agent.
- Each project reuses one Copilot conversation, so reopening it resumes where
  you left off with the board attached. Use **Start a new conversation** from
  the project's menu to begin fresh; the board stays.
- The agent can create worktrees for items (`create_worktree`). They go in short
  agent slots, `<repo>.wt\a1`, `a2`, …, next to your numbered ones, on a new
  branch with your prefix and a short kebab-case name (existing names are refused).
- Agent worktrees are hidden from the repo list. The repo row shows a badge like
  "12 agent worktrees · 5 finished"; click it to show them or remove the finished
  ones (all linked items done, or not used by any open item). Removal keeps
  branches and skips worktrees with uncommitted changes or an open window. Each
  project's menu has the same cleanup for its own worktrees, and opening an agent
  worktree offers to open its project instead.
- Cards move freely between Backlog, Ready, Working, Needs you, and Done. The one
  rule: Needs you takes a question and leaves with an answer. Answer in the
  agent conversation or on the card. The **PROJECTS** section shows what needs
  you across all projects.
- Item numbers are local, and the brief tells the agent to keep them out of
  commits and PRs.

Boards live in `%LOCALAPPDATA%\ai-stage\work-items\projects.db`, created with your
first project, not in your repository. Board tools are wired up for launch commands
that run `copilot` directly; other agents still open, just without board tools. If Copilot doesn't
surface the tools, the brief includes a `board.ps1` command that calls the same
tools.
## Install

Grab the latest **`ai-stage-Setup.exe`** from the [Releases page](https://github.com/AndyGerlicher/ai-stage/releases) and run it. The installer is powered by [Velopack](https://velopack.io/), so once installed the app checks for and applies updates on its own — no need to re-download the setup for new versions.

Requires [Windows Terminal](https://aka.ms/terminal).

## Build from source

Requires [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and [Windows Terminal](https://aka.ms/terminal).

```powershell
dotnet build
dotnet run --project src\ai-stage
```

Run tests with `dotnet test ai-stage.slnx`. To verify the self-contained MCP
bundle after publishing, set `AI_STAGE_MCP_TEST_EXECUTABLE` to the absolute path
of `publish\ai-stage\ai-workitems.exe` and run
`dotnet test tests\WorkItems.Mcp.Tests`.

Or launch a single session directly:

```powershell
dotnet run --project src\ai-frame -- .
```

## Status

Personal project, Windows-only, moves fast. Issues and ideas welcome.
