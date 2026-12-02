using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using AiFrame.ViewModels;
using WorkItems;

namespace AiFrame.Dialogs;

internal partial class WorkItemDetailsWindow : Window
{
    private readonly ProjectBoardViewModel _model;
    private WorkItem? _item;
    private bool _busy;

    public WorkItemDetailsWindow(ProjectBoardViewModel model, WorkItem? item)
    {
        InitializeComponent();
        _model = model;
        _item = item;
        ApplyItem();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_item is not null) await LoadHistoryAsync();
        else TitleEditor.Focus();
    }

    private void ApplyItem()
    {
        bool existing = _item is not null;
        Title = existing ? $"#{_item!.Number} — {_item.Title}" : "New item";
        ItemSummary.Text = existing
            ? $"#{_item!.Number} · {WorkItemStates.Label(_item.State)} · updated {_item.UpdatedAt.ToLocalTime():g}"
            : "New item";
        TitleEditor.Text = _item?.Title ?? "";
        DescriptionEditor.Text = _item?.Description ?? "";
        OwnerEditor.Text = _item?.Owner ?? "";
        BranchEditor.Text = _item?.Branch ?? "";
        WorktreeEditor.Text = _item?.Worktree ?? "";
        BaseRefText.Text = _item?.BaseRef ?? "";
        BaseCommitText.Text = _item?.BaseCommit ?? "";
        PullRequestEditor.Text = _item?.PullRequest ?? "";
        ResultEditor.Text = _item?.Result ?? "";
        DependsOnEditor.Text = _item is null ? "" : string.Join(", ", _item.DependsOn);
        StateEditor.ItemsSource = Enum.GetValues<WorkItemState>()
            .Where(state => existing || state != WorkItemState.NeedsHuman)
            .Select(state => new StateChoice(state, WorkItemStates.Label(state))).ToArray();
        StateEditor.SelectedValue = _item?.State ?? WorkItemState.Backlog;

        bool waiting = _item?.State == WorkItemState.NeedsHuman;
        QuestionPanel.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        QuestionText.Text = _item?.Question ?? "";
        AnswerText.Text = !waiting && _item?.Answer is { } answer ? $"Last answer: {answer}" : "";
        AnswerEditor.Clear();

        HistoryTab.IsEnabled = existing;
        DeleteButton.Visibility = existing ? Visibility.Visible : Visibility.Collapsed;
        SaveButton.Content = existing ? "Save" : "Create";
        bool writable = _model.CanWrite;
        Editor.IsEnabled = writable;
        QuestionPanel.IsEnabled = writable;
        SaveButton.IsEnabled = writable;
        DeleteButton.IsEnabled = writable;
        OpenPullRequestButton.IsEnabled = Uri.TryCreate(_item?.PullRequest, UriKind.Absolute, out var uri) &&
            uri.Scheme is "https" or "http";
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!TryParseDependencies(out var dependsOn)) return;
        var target = StateEditor.SelectedValue as WorkItemState? ?? WorkItemState.Backlog;
        if (_item is null)
        {
            var draft = new WorkItemDraft(TitleEditor.Text, DescriptionEditor.Text, target, OwnerEditor.Text, dependsOn);
            if (await RunAsync(() => _model.CreateAsync(draft)) is { } created)
            {
                var details = new WorkItemUpdate
                {
                    Branch = BranchEditor.Text,
                    Worktree = WorktreeEditor.Text,
                    PullRequest = PullRequestEditor.Text,
                    Result = ResultEditor.Text,
                };
                await RunAsync(() => _model.UpdateAsync(created, details));
            }
            return;
        }

        string? question = null, answer = null;
        if (target != _item.State && target == WorkItemState.NeedsHuman)
        {
            question = TextPromptWindow.Ask(this, $"#{_item.Number} needs you", "What needs to be decided?");
            if (question is null) return;
        }
        else if (target != _item.State && _item.State == WorkItemState.NeedsHuman)
        {
            answer = AnswerEditor.Text.Trim().Length > 0 ? AnswerEditor.Text
                : TextPromptWindow.Ask(this, $"Answer #{_item.Number}", _item.Question ?? "Answer");
            if (answer is null) return;
        }
        var update = new WorkItemUpdate
        {
            Title = TitleEditor.Text,
            Description = DescriptionEditor.Text,
            State = target,
            Owner = OwnerEditor.Text,
            Branch = BranchEditor.Text,
            Worktree = WorktreeEditor.Text,
            PullRequest = PullRequestEditor.Text,
            Result = ResultEditor.Text,
            DependsOn = dependsOn,
            Question = question,
            Answer = answer,
        };
        var item = _item;
        await RunAsync(() => _model.UpdateAsync(item, update));
    }

    private async void OnAnswer(object sender, RoutedEventArgs e)
    {
        if (_item is null || string.IsNullOrWhiteSpace(AnswerEditor.Text)) return;
        var item = _item;
        string answer = AnswerEditor.Text;
        await RunAsync(() => _model.UpdateAsync(item, new() { Answer = answer }));
    }

    private async void OnAddNote(object sender, RoutedEventArgs e)
    {
        if (_item is null || string.IsNullOrWhiteSpace(NoteEditor.Text)) return;
        var item = _item;
        string note = NoteEditor.Text;
        if (await RunAsync(() => _model.AddNoteAsync(item, note)) is not null) NoteEditor.Clear();
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_item is null || _busy) return;
        if (MessageBox.Show(this, $"Delete #{_item.Number} “{_item.Title}” and its history?", "Delete item",
            MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        _busy = true;
        try
        {
            if (await _model.DeleteAsync(_item)) Close();
            else ErrorText.Text = _model.ActionError;
        }
        finally { _busy = false; }
    }

    private void OnOpenPullRequest(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(PullRequestEditor.Text.Trim()) { UseShellExecute = true }); }
        catch (Exception ex) { ErrorText.Text = $"Couldn't open the pull request: {ex.Message}"; }
    }

    private async Task<WorkItem?> RunAsync(Func<Task<WorkItem?>> action)
    {
        if (_busy) return null;
        _busy = true;
        ErrorText.Text = "";
        try
        {
            var updated = await action();
            if (updated is null)
            {
                ErrorText.Text = _model.ActionError;
                return null;
            }
            _item = updated;
            ApplyItem();
            await LoadHistoryAsync();
            return updated;
        }
        finally { _busy = false; }
    }

    private async Task LoadHistoryAsync()
    {
        if (_item is null) return;
        var history = await _model.ReadHistoryAsync(_item);
        if (history is null)
        {
            ErrorText.Text = _model.ActionError;
            return;
        }
        HistoryText.Text = string.Join("\n\n", history.Value.Reverse().Select(entry =>
            $"{entry.Timestamp.ToLocalTime():g} · {entry.Actor}\n{entry.Text}"));
    }

    private bool TryParseDependencies(out ImmutableArray<int> dependsOn)
    {
        var numbers = ImmutableArray.CreateBuilder<int>();
        foreach (string part in DependsOnEditor.Text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (!int.TryParse(part.TrimStart('#'), out int number))
            {
                ErrorText.Text = $"“{part}” isn't an item number. Use numbers like 2, 5.";
                dependsOn = default;
                return false;
            }
            numbers.Add(number);
        }
        dependsOn = numbers.ToImmutable();
        return true;
    }

    private void OnClosing(object? sender, CancelEventArgs e) => e.Cancel = _busy;

    private sealed record StateChoice(WorkItemState State, string Label);
}
