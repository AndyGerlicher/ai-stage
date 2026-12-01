using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AgentSessions;
using AiStage.Models;
using AiStage.Services;
using WorkItems;

namespace AiStage;

// Projects: named boards (any number per repository) whose coordinating agent runs in an ai-frame.
public partial class MainWindow
{
    private readonly ObservableCollection<ProjectNode> _projects = new();
    private ProjectBoardMonitor? _projectMonitor;
    private ProjectSnapshot? _projectSnapshot;
    private bool _showArchivedProjects;

    private void StartProjects()
    {
        ProjectsList.ItemsSource = _projects;
        _projectMonitor = new ProjectBoardMonitor(Dispatcher);
        _projectMonitor.Updated += snapshot =>
        {
            _projectSnapshot = snapshot;
            ProjectsErrorText.Visibility = Visibility.Collapsed;
            ApplyProjects();
        };
        _projectMonitor.Failed += message =>
        {
            ProjectsErrorText.Text = $"Projects unavailable: {message}";
            ProjectsErrorText.Visibility = Visibility.Visible;
            ProjectsSection.Visibility = Visibility.Visible;
        };
        _projectMonitor.Start();
        Closed += (_, _) => _projectMonitor.Dispose();
    }

    private void ApplyProjects()
    {
        if (_projectSnapshot is null) return;
        var visible = _projectSnapshot.Projects.Where(summary => _showArchivedProjects || !summary.Project.IsArchived).ToList();
        for (int i = _projects.Count - 1; i >= 0; i--)
            if (!visible.Any(summary => summary.Project.Id == _projects[i].Id))
                _projects.RemoveAt(i);
        for (int i = 0; i < visible.Count; i++)
        {
            int worktrees = _projectSnapshot.WorktreeCount(visible[i].Project.Id);
            var existing = _projects.FirstOrDefault(node => node.Id == visible[i].Project.Id);
            if (existing is null)
            {
                _projects.Insert(i, ProjectNode.From(visible[i], worktrees));
                continue;
            }
            existing.Apply(visible[i], worktrees);
            int index = _projects.IndexOf(existing);
            if (index != i) _projects.Move(index, i);
        }

        int archived = _projectSnapshot.Projects.Count(summary => summary.Project.IsArchived);
        ArchivedToggle.Visibility = archived > 0 ? Visibility.Visible : Visibility.Collapsed;
        ArchivedToggle.Content = _showArchivedProjects ? "Hide archived" : $"Show archived ({archived})";
        int needsHuman = _projectSnapshot.Projects.Where(summary => !summary.Project.IsArchived).Sum(summary => summary.NeedsHuman);
        ProjectsAttentionText.Text = needsHuman == 0 ? "" : $"{needsHuman} need{(needsHuman == 1 ? "s" : "")} you";
        ProjectsSection.Visibility = _projectSnapshot.Projects.Count > 0 || ProjectsErrorText.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
        ApplyWorktreeTags();
    }

    /// <summary>
    /// Shows which project item each worktree belongs to and which agent worktrees are finished. Also adds
    /// agent worktrees created since the last scan, so the counts stay current. Reapplied after every rescan.
    /// </summary>
    private void ApplyWorktreeTags()
    {
        var snapshot = _projectSnapshot;
        if (snapshot is not null) AddNewAgentWorktrees(snapshot);
        foreach (var repo in _repos)
        {
            repo.HasProjects = snapshot is not null && snapshot.Projects.Any(summary => string.Equals(
                Path.TrimEndingDirectorySeparator(summary.Project.RepoPath), Path.TrimEndingDirectorySeparator(repo.Path),
                StringComparison.OrdinalIgnoreCase));
            foreach (var worktree in repo.Worktrees)
            {
                worktree.ProjectTag = snapshot?.TagFor(worktree.Path) ?? "";
                // Without project data, nothing counts as finished, so cleanup never removes active work.
                worktree.IsFinished = repo.HasProjects && snapshot!.IsFinished(worktree.Path);
            }
            repo.FinishedAgentWorktrees = repo.Worktrees.Count(worktree => worktree.IsFinished);
        }
    }

    private void AddNewAgentWorktrees(ProjectSnapshot snapshot)
    {
        var repoOf = snapshot.Projects.ToDictionary(summary => summary.Project.Id, summary => summary.Project.RepoPath);
        foreach (var (path, links) in snapshot.WorktreeLinks)
        {
            if (!ProjectWorktrees.IsAgentSlot(path) || !Directory.Exists(path)) continue;
            if (_repos.Any(r => r.Worktrees.Any(w => string.Equals(Path.TrimEndingDirectorySeparator(w.Path), path,
                    StringComparison.OrdinalIgnoreCase)))) continue;
            var repo = _repos.FirstOrDefault(r => links.Any(link => repoOf.TryGetValue(link.ProjectId, out var repoPath)
                && string.Equals(r.Path, repoPath, StringComparison.OrdinalIgnoreCase)));
            if (repo is null) continue;
            string slot = Path.GetFileName(path);
            repo.Worktrees.Add(new WorktreeNode
            {
                Name = slot,
                Path = path,
                Branch = GitMetadata.ReadBranch(Path.Combine(repo.Path, ".git", "worktrees", slot, "HEAD")),
                LastActivityUtc = DateTime.UtcNow,
                ParentRepoPath = repo.Path,
                BranchPrefix = BranchPrefix,
            });
        }
    }

    private void OnAgentWorktreesClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: RepoNode repo } button) return;
        var menu = new ContextMenu { PlacementTarget = button };
        var toggle = new MenuItem { Header = repo.ShowAgentWorktrees ? "Hide agent worktrees" : "Show agent worktrees" };
        toggle.Click += (_, _) => repo.ShowAgentWorktrees = !repo.ShowAgentWorktrees;
        menu.Items.Add(toggle);
        var finished = repo.Worktrees.Where(worktree => worktree.IsFinished).Select(worktree => (repo, worktree)).ToList();
        var cleanup = new MenuItem
        {
            Header = $"Remove finished agent worktrees ({finished.Count})…",
            IsEnabled = finished.Count > 0,
            ToolTip = "Agent worktrees whose items are all done, or that no open item uses.",
        };
        cleanup.Click += (_, _) => _ = RemoveAgentWorktreesAsync(finished, $"in {repo.Name}");
        menu.Items.Add(cleanup);
        menu.IsOpen = true;
    }

    /// <summary>
    /// Removes worktrees after confirmation. Branches are kept, so committed work survives. Skips worktrees with
    /// uncommitted changes or an open frame or session.
    /// </summary>
    private async Task RemoveAgentWorktreesAsync(IReadOnlyList<(RepoNode Repo, WorktreeNode Worktree)> candidates, string scope)
    {
        if (candidates.Count == 0) return;
        string list = string.Join("\n", candidates.Take(12).Select(c =>
            $"  {c.Worktree.FolderLabel}   {c.Worktree.Branch}{(c.Worktree.ProjectTag.Length == 0 ? "" : $"   ({c.Worktree.ProjectTag})")}"))
            + (candidates.Count > 12 ? $"\n  … and {candidates.Count - 12} more" : "");
        if (MessageBox.Show(this,
                $"Remove {candidates.Count} finished agent worktree{(candidates.Count == 1 ? "" : "s")} {scope}?\n\n{list}\n\n" +
                "Their branches are kept, so committed work isn't lost. Worktrees with uncommitted changes or an " +
                "open window are skipped.",
                "Remove agent worktrees", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;

        var skipped = new List<string>();
        var removed = new List<string>();
        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var (repo, worktree) = candidates[i];
                string label = $"{repo.Name} {worktree.FolderLabel}";
                ShowBusy($"Removing {label} ({i + 1}/{candidates.Count})…");
                if (worktree.AgentSessionCount > 0 || await Task.Run(() => FrameWindowActivator.IsFolderOpen(worktree.Path)))
                {
                    skipped.Add($"{label}: open in a session");
                    continue;
                }
                string status = await WorktreeService.GetStatusAsync(worktree.Path);
                if (status.Length > 0)
                {
                    skipped.Add($"{label}: {(status.StartsWith('(') ? status.Trim('(', ')') : "uncommitted changes")}");
                    continue;
                }
                var result = await WorktreeService.DeleteAsync(repo.Path, worktree.Path);
                if (!result.Success)
                {
                    skipped.Add($"{label}: {result.Error?.Split('\n')[0]}");
                    continue;
                }
                repo.Worktrees.Remove(worktree);
                removed.Add(worktree.Path);
            }
        }
        finally
        {
            HideBusy();
        }

        if (removed.Count > 0 && _projectMonitor is not null)
        {
            try
            {
                var store = await _projectMonitor.GetStoreAsync();
                await Task.Run(() =>
                {
                    foreach (string path in removed)
                        store.DetachWorktree(path, Environment.UserName, "the finished worktree was removed in ai-stage");
                });
                await _projectMonitor.RefreshAsync(force: true);
            }
            catch (Exception ex)
            {
                skipped.Add($"Couldn't unlink removed worktrees from their items: {ex.Message}");
            }
        }
        ApplyWorktreeTags();
        if (skipped.Count > 0)
            MessageBox.Show(this, $"Removed {removed.Count}. Skipped {skipped.Count}:\n\n" + string.Join("\n", skipped),
                "Remove agent worktrees", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnToggleArchivedClick(object sender, RoutedEventArgs e)
    {
        _showArchivedProjects = !_showArchivedProjects;
        ApplyProjects();
    }

    private async void OnNewProjectClick(object sender, RoutedEventArgs e)
    {
        if (_repos.Count == 0)
        {
            MessageBox.Show(this, "No repositories found. Projects belong to a repository in the root folder.",
                "New project", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var selected = (sender as FrameworkElement)?.Tag as RepoNode ?? RepoTree.SelectedItem as RepoNode;
        var dialog = new ProjectDialog(_repos, selected) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var store = await _projectMonitor!.GetStoreAsync();
            var (name, repoPath, folder, goal) = (dialog.ProjectName, dialog.RepoPath, dialog.Folder, dialog.Goal);
            var project = await Task.Run(() => store.CreateProject(name, repoPath, folder, goal));
            await _projectMonitor.RefreshAsync(force: true);
            LaunchProject(project.Id, project.Folder);
        }
        catch (Exception ex)
        {
            ShowProjectError("Could not create the project", ex);
        }
    }

    private void OnOpenProjectClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ProjectNode project }) OpenProject(project);
    }

    private void OnProjectRowMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: ProjectNode project })
        {
            OpenProject(project);
            e.Handled = true;
        }
    }

    private void OnProjectMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ProjectNode project } button) ShowProjectMenu(button, project);
    }

    private void OnProjectRowRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ProjectNode project } element)
        {
            ShowProjectMenu(element, project);
            e.Handled = true;
        }
    }

    private void ShowProjectMenu(FrameworkElement target, ProjectNode project)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        MenuItem Item(string header, Action action, string? tip = null)
        {
            var item = new MenuItem { Header = header, ToolTip = tip };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
            return item;
        }
        if (!project.IsArchived)
        {
            Item("Open", () => OpenProject(project));
            Item("Start a new conversation", () => _ = StartNewConversationAsync(project),
                "Opens the project with a fresh agent conversation. The board is kept.");
            Item("Edit…", () => _ = EditProjectAsync(project));
            var finished = _repos.SelectMany(repo => repo.Worktrees.Where(worktree => worktree.IsFinished &&
                    (_projectSnapshot?.LinksFor(worktree.Path).Any(link => link.ProjectId == project.Id) ?? false))
                .Select(worktree => (repo, worktree))).ToList();
            Item($"Remove finished worktrees ({finished.Count})…",
                () => _ = RemoveAgentWorktreesAsync(finished, $"from {project.Name}"),
                "Agent worktrees linked only to this project's done items.").IsEnabled = finished.Count > 0;
            menu.Items.Add(new Separator());
            Item("Archive…", () => _ = SetArchivedAsync(project, true));
        }
        else
        {
            Item("Restore", () => _ = SetArchivedAsync(project, false));
        }
        menu.IsOpen = true;
    }

    /// <summary>Focuses the project's frame if it's open; otherwise launches one that resumes its conversation.</summary>
    private void OpenProject(ProjectNode project)
    {
        if (project.IsArchived) return;
        if (FrameWindowActivator.TryFocusProject(project.Id)) return;
        if (FrameWindowActivator.IsProjectOpen(project.Id)) return;
        if (!Directory.Exists(project.Folder))
        {
            MessageBox.Show(this, $"The project's folder no longer exists:\n{project.Folder}\n\nEdit the project to pick another one.",
                "Open project", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        LaunchProject(project.Id, project.Folder);
    }

    private void LaunchProject(Guid projectId, string folder)
    {
        string? agentLaunchCommands = null;
        if (AgentLaunchCommands.TryGetValue(DefaultAgentProvider ?? AgentRegistry.Default.Id, out var configured))
            agentLaunchCommands = configured;
        FrameLauncher.Launch(
            folder,
            agentId: DefaultAgentProvider,
            branchPrefix: BranchPrefix,
            consoleShell: ConsoleShell,
            consoleInit: ConsoleInitCommand,
            agentLaunchCommands: agentLaunchCommands,
            preferredEditor: PreferredEditor,
            projectId: projectId);
    }

    private async Task StartNewConversationAsync(ProjectNode project)
    {
        if (FrameWindowActivator.IsProjectOpen(project.Id))
        {
            MessageBox.Show(this, $"Close the open window for “{project.Name}” first.", "Start a new conversation",
                MessageBoxButton.OK, MessageBoxImage.Information);
            FrameWindowActivator.TryFocusProject(project.Id);
            return;
        }
        try
        {
            var store = await _projectMonitor!.GetStoreAsync();
            await Task.Run(() => store.SetManagerSession(project.Id, null));
            OpenProject(project);
        }
        catch (Exception ex)
        {
            ShowProjectError("Could not reset the conversation", ex);
        }
    }

    private async Task EditProjectAsync(ProjectNode project)
    {
        var repo = _repos.FirstOrDefault(r => string.Equals(r.Path, project.RepoPath, StringComparison.OrdinalIgnoreCase));
        var dialog = new ProjectDialog(project, repo) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var store = await _projectMonitor!.GetStoreAsync();
            var (name, folder, goal) = (dialog.ProjectName, dialog.Folder, dialog.Goal);
            await Task.Run(() => store.UpdateProject(project.Id, name, folder, goal));
            await _projectMonitor.RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            ShowProjectError("Could not save the project", ex);
        }
    }

    private async Task SetArchivedAsync(ProjectNode project, bool archived)
    {
        if (archived && MessageBox.Show(this,
                $"Archive “{project.Name}”?\n\nIts board becomes read only and it's hidden from the list. You can restore it later.",
                "Archive project", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        try
        {
            var store = await _projectMonitor!.GetStoreAsync();
            await Task.Run(() => store.SetArchived(project.Id, archived));
            await _projectMonitor.RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            ShowProjectError(archived ? "Could not archive the project" : "Could not restore the project", ex);
        }
    }

    /// <summary>Best effort: a reset or deleted worktree no longer holds the linked items' work.</summary>
    private async Task UnlinkProjectWorktreeAsync(string worktreePath, string reason)
    {
        // Leave the database alone (and uncreated) unless an item actually links to this worktree.
        if (_projectMonitor is null || _projectSnapshot is null || _projectSnapshot.LinksFor(worktreePath).Count == 0) return;
        try
        {
            var store = await _projectMonitor.GetStoreAsync();
            await Task.Run(() => store.DetachWorktree(worktreePath, Environment.UserName, reason));
            await _projectMonitor.RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            ProjectsErrorText.Text = $"Couldn't unlink {worktreePath} from project items: {ex.Message}";
            ProjectsErrorText.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Opening an agent worktree usually means "check on that work", which happens in the project. Returns true when
    /// the user chose the project or cancelled.
    /// </summary>
    private bool RedirectAgentWorktreeToProject(string path)
    {
        if (!ProjectWorktrees.IsAgentSlot(path) || _projectSnapshot is null) return false;
        var link = _projectSnapshot.LinksFor(path).FirstOrDefault();
        var project = link is null ? null : _projects.FirstOrDefault(p => p.Id == link.ProjectId);
        if (project is null) return false;
        var choice = MessageBox.Show(this,
            $"This worktree belongs to {project.Name} #{link!.Number}.\n\nOpen the project instead?\n\n" +
            "Yes opens the project. No opens a separate session in the worktree.",
            "Agent worktree", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (choice == MessageBoxResult.Yes) OpenProject(project);
        return choice != MessageBoxResult.No;
    }

    private void ShowProjectError(string message, Exception ex) =>
        MessageBox.Show(this, $"{message}:\n\n{ex.Message}", "Projects", MessageBoxButton.OK, MessageBoxImage.Warning);
}
