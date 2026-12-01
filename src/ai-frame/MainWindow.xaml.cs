using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using AgentSessions;
using AiFrame.Controls;
using AiFrame.Native;
using AiFrame.Services;
using AiFrame.ViewModels;

namespace AiFrame;

public partial class MainWindow : Window
{
    private TerminalHostControl? _consoleHost;
    private TerminalHostControl? _copilotHost;
    private FrameTab _activeTab = FrameTab.Agent;
    private ProjectBoardViewModel? _board;
    private FrameTabShortcut? _tabShortcut;
    private Task? _startupTask;
    private Task? _bindingTask;
    private bool _closing;
    private bool _allowClose;
    private string _shortcutError = "";

    public string WorkingDirectory { get; set; } = Environment.CurrentDirectory;
    /// <summary>Project whose board and coordinating agent this frame hosts; null for a plain session.</summary>
    public Guid? ProjectId { get; set; }

    private bool HasBoard => ProjectId is not null;

    /// <summary>
    /// Optional path to a UTF-8 text file containing an initial prompt for the agent.
    /// When set and the file exists, the resolved provider's launch command consumes
    /// it on startup. Set by App.xaml.cs from the <c>--initial-prompt-file &lt;path&gt;</c>
    /// CLI flag (typically passed by ai-stage).
    /// </summary>
    public string? InitialPromptFile { get; set; }

    /// <summary>Registered agent provider id (e.g. <c>"github-copilot"</c>). Null = use default.</summary>
    public string? AgentId { get; set; }

    /// <summary>Raw command-line override. When set, overrides provider lookup entirely.</summary>
    public string? AgentCommandOverride { get; set; }

    /// <summary>Optional tab title override; falls back to the resolved provider's DisplayName.</summary>
    public string? AgentTitleOverride { get; set; }

    /// <summary>Multi-line launch script forwarded to the resolved agent
    /// provider. Set by ai-stage via <c>--agent-launch-commands</c>; null =
    /// let the provider use its built-in <c>DefaultLaunchCommands</c>.</summary>
    public string? AgentLaunchCommands { get; set; }

    /// <summary>Console tab shell; default <see cref="Services.ConsoleShell.VsDevCmd"/>.</summary>
    public Services.ConsoleShell ConsoleShell { get; set; } = Services.ConsoleShell.VsDevCmd;

    /// <summary>Optional command line to execute in the Console tab after shell init.</summary>
    public string? ConsoleInitCommand { get; set; }

    /// <summary>Executable name invoked by the "Open in editor" toolbar button.
    /// Set by ai-stage via <c>--preferred-editor</c>; defaults to <c>"code-insiders"</c>
    /// for standalone ai-frame launches.</summary>
    public string PreferredEditor { get; set; } = "code-insiders";

    /// <summary>Display name for the agent tab. Defaults to "Copilot" when unresolved.</summary>
    public string AgentDisplayName { get; private set; } = "Copilot";

    /// <summary>
    /// Prefix stripped from the branch name when building the window title.
    /// Set by ai-stage via <c>--branch-prefix</c> to keep title cosmetics in sync
    /// with ai-stage's configured prefix; defaults to no prefix (full branch name
    /// shown) for standalone ai-frame launches.
    /// </summary>
    public string BranchPrefix { get; set; } = "";

    public MainWindow()
    {
        InitializeComponent();
        Native.WindowEffects.EnableThinBorder(this);
        Icon = new System.Windows.Media.Imaging.BitmapImage(
            new Uri("pack://application:,,,/Resources/app-icon.png"));
        BoardPanel.ReturnToAgentRequested += (_, _) => SwitchToTab(FrameTab.Agent);
        BoardPanel.RetryRequested += async (_, _) =>
        {
            if (!HasBoard || _closing || _board is not null || _bindingTask is { IsCompleted: false }) return;
            _bindingTask = BindBoardAsync();
            await _bindingTask;
            if (_board is not null)
                _board.IntegrationStatus = "Board tools weren't connected when the agent started. Reopen the project to connect them.";
        };
        PreviewKeyDown += OnFrameKeyDown;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _startupTask = StartFrameAsync();
        try { await _startupTask; }
        catch (Exception ex) { StatusText.Text = $"Startup failed: {ex.Message}"; }
    }

    private async Task StartFrameAsync()
    {
        string projectTitle = GetProjectTitle();
        Title = projectTitle;
        // Center label shows the repo + branch (compact, legible); full path
        // is in the tooltip on hover so it's still discoverable.
        ProjectLabelText.Text = projectTitle;
        ProjectLabelText.ToolTip = WorkingDirectory;

        try
        {
            _tabShortcut = new FrameTabShortcut(new WindowInteropHelper(this).Handle, Dispatcher,
                reverse => SwitchToTab(FrameTabs.Next(_activeTab, reverse, HasBoard)));
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            _shortcutError = $"Native Ctrl+Tab unavailable: {ex.Message}";
            StatusText.Text = _shortcutError;
        }

        BoardTabButton.Visibility = HasBoard ? Visibility.Visible : Visibility.Collapsed;
        if (HasBoard)
        {
            _bindingTask = BindBoardAsync();
            await _bindingTask;
            if (_board is not null)
            {
                Title = $"{_board.Project.Name} — {projectTitle}";
                ProjectLabelText.Text = Title;
            }
        }
        if (_closing) return;

        // Resolve provider + launch command up front so the tab title can be set
        // before terminal attach. AgentCommandOverride bypasses provider lookup.
        string command;
        if (!string.IsNullOrEmpty(AgentCommandOverride))
        {
            command = AgentCommandOverride;
            AgentDisplayName = AgentTitleOverride ?? "Agent";
            if (_board is not null)
                _board.IntegrationStatus = "Board tools not connected: raw agent commands aren't modified.";
        }
        else
        {
            IAgentProvider provider;
            if (string.IsNullOrEmpty(AgentId))
            {
                provider = AgentRegistry.Default;
            }
            else
            {
                provider = AgentRegistry.Get(AgentId)
                    ?? throw new InvalidOperationException(
                        $"Unknown agent provider id '{AgentId}'. " +
                        $"Registered: {string.Join(", ", AgentRegistry.Providers.Select(p => p.Id))}");
            }
            AgentDisplayName = AgentTitleOverride ?? provider.DisplayName;
            string commands = AgentLaunchCommands ?? provider.DefaultLaunchCommands;
            ProjectAgentLaunch? setup = null;
            if (_board is not null)
            {
                try
                {
                    var project = await _board.EnsureManagerSessionAsync();
                    setup = ProjectAgentSetup.Prepare(provider, commands, project, BranchPrefix);
                    _board.IntegrationStatus = setup.Message;
                }
                catch (Exception ex)
                {
                    _board.IntegrationStatus = $"Board tools not connected: {ex.Message}";
                }
            }
            command = provider.BuildLaunchCommand(InitialPromptFile, commands, setup?.LaunchContext);
        }
        CopilotTabButton.Content = "★ " + AgentDisplayName;

        string instanceId = Guid.NewGuid().ToString("N")[..8];
        _copilotHost = new TerminalHostControl(AgentDisplayName, $"ai-frame-Agent-{instanceId}");
        _consoleHost = new TerminalHostControl("Console", $"ai-frame-Console-{instanceId}");

        // Add both (overlapping, toggle visibility)
        TerminalContainer.Children.Add(_copilotHost);
        TerminalContainer.Children.Add(_consoleHost);

        // Build both host HWNDs before hiding any tab. Attach may complete after a tab switch.
        await Dispatcher.InvokeAsync(() =>
        {
            TerminalContainer.Visibility = Visibility.Visible;
            TerminalContainer.UpdateLayout();
            ApplyTabVisibility(focus: false);
        }, DispatcherPriority.Loaded);
        if (_closing) return;

        StatusText.Text = "Starting terminals…";

        string? vsDevCmdPath = VsDevCmd.ResolvePath();

        var agentSpec = TerminalLaunchSpec.ForAgent(ConsoleShell, command);
        var consoleSpec = new TerminalLaunchSpec(ConsoleShell, ConsoleInitCommand);

        try
        {
            // Launch Agent first (primary tab), then Console — sequential to avoid WT merging
            await _copilotHost.AttachTerminalAsync(WorkingDirectory, vsDevCmdPath, agentSpec);
            ApplyTabVisibility(focus: false);
            if (_closing) return;
            await _consoleHost.AttachTerminalAsync(WorkingDirectory, vsDevCmdPath, consoleSpec);

            StatusText.Text = string.Join(" ", new[]
            {
                _copilotHost.IsTerminalAttached ? "" : "Agent terminal unavailable.",
                _consoleHost.IsTerminalAttached ? "" : "Console terminal unavailable.",
                _shortcutError,
            }.Where(message => message.Length > 0));
            ApplyTabVisibility(focus: IsActive);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Error: {ex.Message}";
        }
    }

    private async Task BindBoardAsync()
    {
        if (_board is not null) return;
        try
        {
            _board = await ProjectBoardViewModel.OpenAsync(ProjectId!.Value);
            if (_closing) return;
            BoardPanel.Bind(_board);
            BoardTabButton.Content = _board.TabLabel;
            _board.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(ProjectBoardViewModel.TabLabel))
                    BoardTabButton.Content = _board.TabLabel;
                if (args.PropertyName is nameof(ProjectBoardViewModel.LoadError) or nameof(ProjectBoardViewModel.IntegrationStatus))
                    BoardTabButton.ToolTip = $"{_board.IntegrationStatus}\n{_board.LoadError}\nCtrl+Tab / Ctrl+Shift+Tab";
            };
            _board.StartPolling();
        }
        catch (Exception ex)
        {
            BoardPanel.ShowBindingError(ex.Message);
            BoardTabButton.Content = "▤ Board (!)";
        }
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        // WPF can't change visibility inside Closing; hide and clean up right after it.
        _ = Dispatcher.InvokeAsync(CloseFrameAsync);
    }

    /// <summary>
    /// Hides the frame at once, then waits for any terminal still starting (disposing a host mid-launch would
    /// orphan its Windows Terminal window) before disposing hosts and the board and really closing.
    /// </summary>
    private async Task CloseFrameAsync()
    {
        Hide();
        var failures = new List<string>();
        _tabShortcut?.Dispose();
        try
        {
            if (_startupTask is not null) await _startupTask;
            if (_bindingTask is not null) await _bindingTask;
        }
        catch (Exception ex) { failures.Add($"Startup: {ex.Message}"); }
        try { _consoleHost?.Dispose(); }
        catch (Exception ex) { failures.Add($"Console cleanup: {ex.Message}"); }
        try { _copilotHost?.Dispose(); }
        catch (Exception ex) { failures.Add($"Agent cleanup: {ex.Message}"); }
        if (_board is not null)
        {
            try { await _board.DisposeAsync(); }
            catch (Exception ex) { failures.Add($"Board: {ex.Message}"); }
        }
        if (failures.Count > 0)
            MessageBox.Show(string.Join("\n", failures), "Frame cleanup failed",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        _allowClose = true;
        Close();
    }

    #region Tab Switching

    private void OnConsoleTabClick(object sender, RoutedEventArgs e) => SwitchToTab(FrameTab.Console);
    private void OnCopilotTabClick(object sender, RoutedEventArgs e) => SwitchToTab(FrameTab.Agent);
    private void OnBoardTabClick(object sender, RoutedEventArgs e) => SwitchToTab(FrameTab.Board);

    private void SwitchToTab(FrameTab tab)
    {
        if (_closing || tab == FrameTab.Board && !HasBoard) return;
        _activeTab = tab;
        ApplyTabVisibility(focus: true);
    }

    private void ApplyTabVisibility(bool focus)
    {
        bool agent = _activeTab == FrameTab.Agent;
        bool console = _activeTab == FrameTab.Console;
        _consoleHost?.SetVisible(false);
        _copilotHost?.SetVisible(false);
        if (_consoleHost is not null) _consoleHost.Visibility = console ? Visibility.Visible : Visibility.Collapsed;
        if (_copilotHost is not null) _copilotHost.Visibility = agent ? Visibility.Visible : Visibility.Collapsed;
        TerminalContainer.Visibility = agent || console ? Visibility.Visible : Visibility.Collapsed;
        BoardPanel.Visibility = _activeTab == FrameTab.Board ? Visibility.Visible : Visibility.Collapsed;
        ConsoleTabButton.Tag = console ? "active" : "inactive";
        CopilotTabButton.Tag = agent ? "active" : "inactive";
        BoardTabButton.Tag = _activeTab == FrameTab.Board ? "active" : "inactive";
        var host = agent ? _copilotHost : console ? _consoleHost : null;
        host?.SetVisible(true);
        if (focus)
        {
            if (host is not null) host.FocusTerminal();
            else
            {
                Win32.SetFocus(new WindowInteropHelper(this).Handle);
                Keyboard.Focus(BoardPanel);
            }
        }
    }

    private void OnFrameKeyDown(object sender, KeyEventArgs e)
    {
        if (_tabShortcut is null && e.Key == Key.Tab && (Keyboard.Modifiers & ModifierKeys.Control) != 0 &&
            (Keyboard.Modifiers & ModifierKeys.Alt) == 0)
        {
            SwitchToTab(FrameTabs.Next(_activeTab, (Keyboard.Modifiers & ModifierKeys.Shift) != 0, HasBoard));
            e.Handled = true;
        }
    }

    #endregion

    #region Custom Title Bar — Minimize / Maximize / Close

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        ToggleMaximize();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void ToggleMaximize()
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            MaximizeButton.Content = "\uE922"; // Maximize icon
        }
        else
        {
            WindowState = WindowState.Maximized;
            MaximizeButton.Content = "\uE923"; // Restore icon
        }
    }

    #endregion

    #region Folder Switcher

    private void OnOpenInExplorerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{WorkingDirectory}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not open Explorer:\n{ex.Message}",
                "Open in Explorer",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnOpenInVSCodeInsidersClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = PreferredEditor,
                Arguments = $"\"{WorkingDirectory}\"",
                WorkingDirectory = WorkingDirectory,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Could not launch editor ({PreferredEditor}):\n{ex.Message}",
                "Open in editor",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    #endregion

    #region Title Helpers

    /// <summary>
    /// Builds a human-friendly project title from the working directory.
    /// For worktrees under a *.wt folder: "RepoName — branch-suffix".
    /// For regular repos: "FolderName — branch".
    /// </summary>
    private string GetProjectTitle()
    {
        string folderName = System.IO.Path.GetFileName(WorkingDirectory);
        string? parentDir = System.IO.Path.GetDirectoryName(WorkingDirectory);
        string? parentName = parentDir is not null ? System.IO.Path.GetFileName(parentDir) : null;

        // Detect worktree slot: parent dir ends with .wt
        string repoName = parentName is not null && parentName.EndsWith(".wt", StringComparison.OrdinalIgnoreCase)
            ? parentName[..^3]  // strip .wt suffix
            : folderName;

        string branch = ReadGitBranch();
        if (string.IsNullOrEmpty(branch))
            return repoName;

        // Strip the configured branch prefix for a cleaner title.
        string displayBranch = branch.StartsWith(BranchPrefix, StringComparison.Ordinal)
            ? branch[BranchPrefix.Length..]
            : branch;

        return $"{repoName} — {displayBranch}";
    }

    /// <summary>Reads the current branch from .git/HEAD (or worktree HEAD) without spawning git.</summary>
    private string ReadGitBranch()
    {
        try
        {
            string gitPath = System.IO.Path.Combine(WorkingDirectory, ".git");

            // In a worktree, .git is a file containing "gitdir: <path>"
            string headPath;
            if (System.IO.File.Exists(gitPath))
            {
                string gitdirLine = System.IO.File.ReadAllText(gitPath).Trim();
                const string gitdirPrefix = "gitdir: ";
                if (!gitdirLine.StartsWith(gitdirPrefix, StringComparison.Ordinal))
                    return "";
                string gitdir = gitdirLine[gitdirPrefix.Length..];
                if (!System.IO.Path.IsPathRooted(gitdir))
                    gitdir = System.IO.Path.GetFullPath(System.IO.Path.Combine(WorkingDirectory, gitdir));
                headPath = System.IO.Path.Combine(gitdir, "HEAD");
            }
            else if (System.IO.Directory.Exists(gitPath))
            {
                headPath = System.IO.Path.Combine(gitPath, "HEAD");
            }
            else
            {
                return "";
            }

            if (!System.IO.File.Exists(headPath))
                return "";

            string content = System.IO.File.ReadAllText(headPath).Trim();
            const string refPrefix = "ref: refs/heads/";
            if (content.StartsWith(refPrefix, StringComparison.Ordinal))
                return content[refPrefix.Length..];

            // Detached HEAD
            return content.Length >= 7 ? content[..7] : "";
        }
        catch
        {
            return "";
        }
    }

    #endregion
}
