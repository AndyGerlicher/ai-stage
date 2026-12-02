using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiStage.Models;

namespace AiStage;

/// <summary>Creates or edits a project: a name, the repository it belongs to, where its coordinator runs and its goal.</summary>
internal partial class ProjectDialog : Window
{
    private sealed record Choice(string Path, string Label, RepoNode? Repo = null);

    private readonly bool _editing;

    public string ProjectName => NameBox.Text.Trim();
    public string RepoPath => (RepoCombo.SelectedItem as Choice)?.Path ?? "";
    public string Folder => (FolderCombo.SelectedItem as Choice)?.Path ?? RepoPath;
    public string Goal => GoalBox.Text.Trim();

    /// <summary>New project in one of the scanned repositories.</summary>
    public ProjectDialog(IEnumerable<RepoNode> repos, RepoNode? selected)
    {
        InitializeComponent();
        AiStage.Native.WindowEffects.EnableThinBorder(this);
        var choices = repos.Select(repo => new Choice(repo.Path, repo.Name, repo)).ToArray();
        RepoCombo.ItemsSource = choices;
        RepoCombo.SelectedItem = choices.FirstOrDefault(choice => ReferenceEquals(choice.Repo, selected)) ?? choices.FirstOrDefault();
        Loaded += (_, _) => NameBox.Focus();
    }

    /// <summary>Edit an existing project. The repository can't change.</summary>
    public ProjectDialog(ProjectNode project, RepoNode? repo)
    {
        InitializeComponent();
        AiStage.Native.WindowEffects.EnableThinBorder(this);
        _editing = true;
        TitleText.Text = $"Edit project — {project.Name}";
        OkButton.Content = "Save";
        FooterText.Text = "Changes reach the agent the next time the project opens.";
        NameBox.Text = project.Name;
        GoalBox.Text = project.Goal;
        var choice = new Choice(project.RepoPath, repo?.Name ?? System.IO.Path.GetFileName(project.RepoPath), repo);
        RepoCombo.ItemsSource = new[] { choice };
        RepoCombo.SelectedItem = choice;
        RepoCombo.IsEnabled = false;
        var folders = (IList<Choice>)FolderCombo.ItemsSource;
        var current = folders.FirstOrDefault(folder =>
            string.Equals(folder.Path, project.Folder, StringComparison.OrdinalIgnoreCase));
        if (current is null)
        {
            current = new Choice(project.Folder, $"{project.Folder} (not found)");
            FolderCombo.ItemsSource = folders.Append(current).ToArray();
        }
        FolderCombo.SelectedItem = current;
        Loaded += (_, _) => NameBox.Focus();
    }

    private void OnRepoChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RepoCombo.SelectedItem is not Choice { } repo) return;
        var folders = new List<Choice> { new(repo.Path, $"Main checkout{(repo.Repo is { } r ? $" — {r.Branch}" : "")}") };
        if (repo.Repo is { } node)
            folders.AddRange(node.Worktrees.Select(worktree => new Choice(worktree.Path, $"{worktree.FolderLabel} — {worktree.Branch}")));
        FolderCombo.ItemsSource = folders;
        FolderCombo.SelectedIndex = 0;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (ProjectName.Length == 0)
        {
            MessageBox.Show(this, "Give the project a name.", "ai-stage", MessageBoxButton.OK, MessageBoxImage.Information);
            NameBox.Focus();
            return;
        }
        if (!_editing && RepoPath.Length == 0)
        {
            MessageBox.Show(this, "Pick a repository.", "ai-stage", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            OnOkClick(sender, e);
            e.Handled = true;
        }
    }
}
