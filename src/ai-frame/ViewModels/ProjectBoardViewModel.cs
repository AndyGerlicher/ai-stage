using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using WorkItems;

namespace AiFrame.ViewModels;

internal sealed class WorkItemCardViewModel(WorkItem item) : INotifyPropertyChanged
{
    public WorkItem Item { get; } = item;
    public string Heading => $"#{Item.Number}  {Item.Title}";
    public string Owner => Item.Owner ?? "";
    public string Links => string.Join(" · ", new[]
    {
        Item.Branch,
        Item.BaseRef is null ? null : $"base {Item.BaseRef}",
        Item.PullRequest is null ? null : "PR",
        Item.DependsOn.IsEmpty ? null : "after " + string.Join(", ", Item.DependsOn.Select(n => $"#{n}")),
    }.Where(text => text is not null));
    public string Question => Item.State == WorkItemState.NeedsHuman ? $"❓ {Item.Question}" : "";
    public string Result => Item.State == WorkItemState.Done && Item.Result is { } result ? result : "";
    public string Age
    {
        get
        {
            var age = DateTimeOffset.UtcNow - Item.UpdatedAt;
            return age.TotalDays >= 1 ? $"{(int)age.TotalDays}d ago" :
                age.TotalHours >= 1 ? $"{(int)age.TotalHours}h ago" : $"{Math.Max(0, (int)age.TotalMinutes)}m ago";
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    internal void RefreshAge() => PropertyChanged?.Invoke(this, new(nameof(Age)));
}

internal sealed class WorkItemColumnViewModel(WorkItemState state)
{
    public WorkItemState State { get; } = state;
    public string Name => WorkItemStates.Label(State);
    public ObservableCollection<WorkItemCardViewModel> Items { get; } = [];
}

internal static class WorkItemStates
{
    public static string Label(WorkItemState state) => state == WorkItemState.NeedsHuman ? "Needs you" : state.ToString();
}

/// <summary>One project's board. Polls the shared database so agent changes show up within a second.</summary>
internal sealed class ProjectBoardViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly WorkItemStore _store;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private Task? _pollTask;
    private bool _disposed;
    private long _revision = -1;
    private Project _project;
    private string _loadError = "";
    private string _actionError = "";
    private string _integrationStatus = "";
    private int _needsHumanCount;

    private ProjectBoardViewModel(WorkItemStore store, Project project)
    {
        _store = store;
        _project = project;
        Columns = Enum.GetValues<WorkItemState>().Select(state => new WorkItemColumnViewModel(state)).ToArray();
    }

    public static async Task<ProjectBoardViewModel> OpenAsync(Guid projectId, WorkItemStore? store = null)
    {
        var (database, project) = await Task.Run(() =>
        {
            var database = store ?? new WorkItemStore();
            return (database, database.GetProject(projectId));
        });
        var model = new ProjectBoardViewModel(database, project);
        await model.RefreshAsync(force: true);
        return model;
    }

    public Project Project => _project;
    public IReadOnlyList<WorkItemColumnViewModel> Columns { get; }
    public IReadOnlyList<WorkItem> Items => Columns.SelectMany(column => column.Items).Select(card => card.Item)
        .OrderBy(item => item.Number).ToArray();
    public bool IsReadOnly => _project.IsArchived;
    public bool CanWrite => !_disposed && !IsReadOnly;
    public int NeedsHumanCount => _needsHumanCount;
    public string TabLabel => $"▤ Board{(NeedsHumanCount == 0 ? "" : $" ({NeedsHumanCount} need{(NeedsHumanCount == 1 ? "s" : "")} you)")}" +
        (LoadError.Length == 0 ? "" : " (!)");
    public string Heading => _project.Name + (IsReadOnly ? " (archived, read only)" : "");
    public string Goal => _project.Goal;
    public string LoadError => _loadError;
    public string ActionError => _actionError;
    public string IntegrationStatus
    {
        get => _integrationStatus;
        set { _integrationStatus = value; Changed(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Returns the conversation the project's agent resumes, creating its ID on first use.</summary>
    public async Task<Project> EnsureManagerSessionAsync()
    {
        if (_project.ManagerSessionId is null)
            _project = await Task.Run(() => _store.SetManagerSession(_project.Id, Guid.NewGuid().ToString()));
        return _project;
    }

    public void StartPolling()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _pollTask ??= PollAsync();
    }

    private async Task PollAsync()
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(_lifetime.Token))
                await RefreshAsync();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }

    public async Task RefreshAsync(bool force = false)
    {
        if (_disposed) return;
        await _refreshGate.WaitAsync();
        try
        {
            if (_disposed) return;
            long known = force ? -1 : _revision;
            var snapshot = await Task.Run(() =>
            {
                long revision = _store.GetRevision();
                if (revision == known) return default;
                return (Revision: revision, Project: _store.GetProject(_project.Id), Items: _store.ListItems(_project.Id));
            });
            if (_disposed) return;
            if (snapshot.Project is not null)
            {
                _revision = snapshot.Revision;
                _project = snapshot.Project;
                foreach (var column in Columns)
                {
                    column.Items.Clear();
                    foreach (var item in snapshot.Items.Where(item => item.State == column.State))
                        column.Items.Add(new(item));
                }
                _needsHumanCount = snapshot.Items.Count(item => item.State == WorkItemState.NeedsHuman);
                Changed(nameof(Items));
                Changed(nameof(Project));
                Changed(nameof(Heading));
                Changed(nameof(Goal));
                Changed(nameof(IsReadOnly));
                Changed(nameof(CanWrite));
                Changed(nameof(NeedsHumanCount));
            }
            foreach (var card in Columns.SelectMany(column => column.Items)) card.RefreshAge();
            if (_loadError.Length > 0)
            {
                _loadError = "";
                Changed(nameof(LoadError));
            }
            Changed(nameof(TabLabel));
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                _loadError = $"Couldn't load the board; it may be out of date. {Describe(ex)}";
                Changed(nameof(LoadError));
                Changed(nameof(TabLabel));
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public Task<WorkItem?> CreateAsync(WorkItemDraft draft) => MutateAsync(() => _store.CreateItem(_project.Id, draft, Actor));
    public Task<WorkItem?> UpdateAsync(WorkItem item, WorkItemUpdate update) =>
        MutateAsync(() => _store.UpdateItem(_project.Id, item.Number, update, Actor));
    public Task<WorkItem?> AddNoteAsync(WorkItem item, string note) =>
        MutateAsync(() => _store.AddNote(_project.Id, item.Number, note, Actor));
    public async Task<bool> DeleteAsync(WorkItem item) =>
        await MutateAsync(() => { _store.DeleteItem(_project.Id, item.Number, Actor); return item; }) is not null;

    public async Task<WorkItem?> ReadItemAsync(int number)
    {
        try { return await Task.Run(() => _store.GetItem(_project.Id, number)); }
        catch (Exception ex) { SetActionError(Describe(ex)); return null; }
    }

    public async Task<ImmutableArray<WorkItemEvent>?> ReadHistoryAsync(WorkItem item)
    {
        try { return await Task.Run(() => _store.GetHistory(item.ProjectId, item.Number)); }
        catch (Exception ex) { SetActionError(Describe(ex)); return null; }
    }

    private static string Actor => Environment.UserName;

    private async Task<WorkItem?> MutateAsync(Func<WorkItem> mutation)
    {
        if (!CanWrite)
        {
            SetActionError("This project is archived and read only.");
            return null;
        }
        SetActionError("");
        try
        {
            var result = await Task.Run(mutation);
            await RefreshAsync(force: true);
            return result;
        }
        catch (Exception ex)
        {
            SetActionError(Describe(ex));
            await RefreshAsync(force: true);
            return null;
        }
    }

    private static string Describe(Exception error) => error is WorkItemException domain
        ? domain.Message : $"{error.GetType().Name}: {error.Message}";

    private void SetActionError(string error)
    {
        _actionError = error;
        Changed(nameof(ActionError));
    }

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new(name));

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _lifetime.Cancel();
        if (_pollTask is not null)
        {
            try { await _pollTask; }
            catch (OperationCanceledException) { }
        }
        _lifetime.Dispose();
    }
}
