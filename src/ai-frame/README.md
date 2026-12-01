# ai-frame

A lightweight app that hosts your agent, console, and (for projects) a board
in a single window. Both terminals use Windows Terminal, with the VS Developer
Command Prompt by default.

## Quick Start

```
# Open ai-frame in the current directory
ai-frame.exe .

# Open ai-frame in a specific folder
ai-frame.exe D:\source\myproject

# Open ai-frame and pick a folder interactively
ai-frame.exe
```

## Keyboard Shortcuts

| Shortcut | Action |
|----------|--------|
| `Ctrl+Tab` | Cycle Agent and Console, plus Board for projects |
| `Ctrl+Shift+Tab` | Cycle tabs in reverse |

## Projects

`--project <id>` opens a project (created in ai-stage) instead of a plain
folder session. The folder defaults to the project's folder.

```powershell
ai-frame.exe --project 6f0c1e2a-...
```

A project frame adds a **Board** tab: Backlog, Ready, Working, Needs you, Done.
Drag cards between columns or open one to edit it, add notes, or answer its
question. The tab shows how many items need you.

For direct `copilot` launches the frame writes, under
`%LOCALAPPDATA%\ai-stage\work-items\projects\<id>\`:

- `mcp.json`: the `ai-workitems` MCP server scoped to the project,
- `instructions\project.instructions.md`: a short brief for the coordinating agent,
- `board.ps1`: the same tools from a shell, for when Copilot doesn't surface them.

It then starts Copilot with those plus `--session-id <project conversation>`, so
reopening the project resumes its conversation with the board attached. Nothing
is written to your repository or global Copilot configuration. Other launch
commands run unchanged, and the Board tab says the tools aren't connected.
## Explorer Integration

Right-click any folder → **Open with ai-frame**

```powershell
# Register (run once)
.\scripts\register-explorer.ps1

# Unregister
.\scripts\unregister-explorer.ps1
```

## Building

Requires [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0).

```
dotnet build
dotnet run --project src\ai-frame -- .
```

## How It Works

ai-frame launches two Windows Terminal (`wt.exe`) instances and embeds them inside a WPF window using Win32 `SetParent`. Windows Terminal handles all terminal rendering — ai-frame just provides the frame and tab switching.

Each terminal opens a VS Developer Command Prompt (`VsDevCmd.bat`), resolved automatically via `vswhere.exe`.
