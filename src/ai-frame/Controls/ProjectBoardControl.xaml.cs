using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AiFrame.Dialogs;
using AiFrame.ViewModels;
using WorkItems;

namespace AiFrame.Controls;

public partial class ProjectBoardControl : UserControl
{
    private ProjectBoardViewModel? _model;
    private Point _dragStart;
    private WorkItem? _dragItem;

    public ProjectBoardControl() => InitializeComponent();

    public event EventHandler? ReturnToAgentRequested;
    public event EventHandler? RetryRequested;

    internal void Bind(ProjectBoardViewModel model)
    {
        _model = model;
        DataContext = model;
        InitializationStatus.Text = "";
    }

    internal void ShowBindingError(string message) => InitializationStatus.Text =
        $"Board unavailable: {message}\nThe terminals still work. Use Refresh to retry.";

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_model is null) RetryRequested?.Invoke(this, EventArgs.Empty);
        else await _model.RefreshAsync(force: true);
    }

    private void OnReturnToAgent(object sender, RoutedEventArgs e) =>
        ReturnToAgentRequested?.Invoke(this, EventArgs.Empty);

    private void OnCreate(object sender, RoutedEventArgs e)
    {
        if (_model is { CanWrite: true }) ShowDetails(null);
    }

    private void OnOpenItem(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: WorkItemCardViewModel card }) ShowDetails(card.Item);
    }

    private void ShowDetails(WorkItem? item)
    {
        if (_model is null) return;
        new WorkItemDetailsWindow(_model, item) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private void OnCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(this);
        _dragItem = sender is Button { DataContext: WorkItemCardViewModel card } ? card.Item : null;
    }

    private void OnCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_model is not { CanWrite: true } || _dragItem is null || e.LeftButton != MouseButtonState.Pressed)
            return;
        var point = e.GetPosition(this);
        if (Math.Abs(point.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(point.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var item = _dragItem;
        _dragItem = null;
        DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(typeof(WorkItem), item), DragDropEffects.Move);
        e.Handled = true;
    }

    private void OnColumnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = _model is { CanWrite: true } && e.Data.GetData(typeof(WorkItem)) is WorkItem item &&
            sender is Border { DataContext: WorkItemColumnViewModel column } && column.State != item.State
            ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnColumnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_model is not { CanWrite: true } || e.Data.GetData(typeof(WorkItem)) is not WorkItem item ||
            sender is not Border { DataContext: WorkItemColumnViewModel column } || item.State == column.State) return;
        if (await MoveAsync(_model, item, column.State, Window.GetWindow(this)) is null && _model.ActionError.Length > 0)
            MessageBox.Show(Window.GetWindow(this), _model.ActionError, "Move item", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Moves an item, asking for the question or answer that Needs you requires.</summary>
    internal static async Task<WorkItem?> MoveAsync(ProjectBoardViewModel model, WorkItem item, WorkItemState target,
        Window? owner)
    {
        if (target == WorkItemState.NeedsHuman)
        {
            string? question = TextPromptWindow.Ask(owner, $"#{item.Number} needs you",
                "What needs to be decided? Answer it in the agent conversation or on the card.");
            return question is null ? null : await model.UpdateAsync(item, new() { State = target, Question = question });
        }
        if (item.State == WorkItemState.NeedsHuman)
        {
            string? answer = TextPromptWindow.Ask(owner, $"Answer #{item.Number}", item.Question ?? "Answer");
            return answer is null ? null : await model.UpdateAsync(item, new() { State = target, Answer = answer });
        }
        return await model.UpdateAsync(item, new() { State = target });
    }
}
