namespace ChordDesk.App.Native;

/// <summary>
/// The surface a <see cref="WorkspaceTaskView"/> lives on: on Windows the
/// workspace shows tasks as tabs in its TabView (<paramref name="Open"/>
/// adds a tab under the invoking tab, <paramref name="Close"/> guards and
/// removes it). <paramref name="Owner"/> is the real page dialogs attach to.
/// </summary>
internal sealed record WorkspaceTaskHost(
    Page Owner,
    Action<WorkspaceTaskView> Open,
    Action<WorkspaceTaskView> Close);

/// <summary>
/// A task surface (chart/setlist editor, metadata lookup, print, preview)
/// that is a workspace tab on Windows and a modal page on Android. The view
/// keeps one ContentView identity in both worlds — no reparented content —
/// and dialogs anchor to the real owner page via <see cref="DialogOwner"/>.
/// </summary>
internal abstract class WorkspaceTaskView : ContentView
{
    private readonly WorkspaceTaskHost? _host;
    private TaskWrapperPage? _wrapper;
    private string _title = string.Empty;

    protected WorkspaceTaskView(WorkspaceTaskHost? host) => _host = host;

    /// <summary>Shown in the workspace tab and the modal page title.</summary>
    public string Title
    {
        get => _title;
        protected set
        {
            if (_title == value)
                return;
            _title = value;
            TitleChanged?.Invoke();
        }
    }

    /// <summary>Fired when the tab/page title changes.</summary>
    public event Action? TitleChanged;

    /// <summary>True while hosted as a workspace tab (Windows).</summary>
    protected bool IsTabbed => _host is not null;

    /// <summary>The host this view was created with — nested tasks reuse it
    /// so they tab into the same workspace.</summary>
    protected WorkspaceTaskHost? TaskHost => _host;

    /// <summary>The real page dialogs attach to — never a detached view.</summary>
    protected Page DialogOwner =>
        _host?.Owner ?? (Page?)_wrapper
        ?? throw new InvalidOperationException("The task view is not hosted yet.");

    /// <summary>Called right after the task is removed — cancel in-flight work.</summary>
    public virtual void OnClosed() { }

    /// <summary>
    /// Close guard: returning false keeps the task open. Override for dirty/
    /// busy checks and confirmations routed through <see cref="DialogOwner"/>.
    /// </summary>
    public virtual Task<bool> CanCloseAsync() => Task.FromResult(true);

    /// <summary>
    /// Hardware-back interception for the Android wrapper: the default is the
    /// guarded <see cref="CloseTaskAsync"/>; override to close an inner panel
    /// first. Returns true when the press was consumed.
    /// </summary>
    public virtual bool OnBackRequested()
    {
        _ = CloseTaskAsync();
        return true;
    }

    /// <summary>Open a nested task (metadata lookup, preview): a workspace
    /// tab on Windows, a stacked modal on Android.</summary>
    protected async Task OpenTaskAsync(WorkspaceTaskView child)
    {
        if (_host is not null)
            _host.Open(child);
        else
            await DialogOwner.Navigation.PushModalAsync(child.CreatePage());
    }

    /// <summary>Request close — the same dirty/busy guard as the tab X.</summary>
    protected async Task CloseTaskAsync()
    {
        if (_host is not null)
        {
            _host.Close(this);
            return;
        }
        if (await CanCloseAsync() && _wrapper is not null)
        {
            await _wrapper.Navigation.PopModalAsync();
            OnClosed();
        }
    }

    /// <summary>Unconditional close after a confirmed outcome
    /// (successful delete, applied lookup).</summary>
    protected async Task CompleteTaskAsync()
    {
        if (_host is not null)
        {
            _host.Close(this);
            return;
        }
        if (_wrapper is not null)
        {
            await _wrapper.Navigation.PopModalAsync();
            OnClosed();
        }
    }

    /// <summary>The Android modal surface for this view.</summary>
    public Page CreatePage()
    {
        _wrapper = new TaskWrapperPage(this);
        return _wrapper;
    }

    private sealed class TaskWrapperPage : ContentPage
    {
        private readonly WorkspaceTaskView _view;

        public TaskWrapperPage(WorkspaceTaskView view)
        {
            _view = view;
            Title = view.Title;
            SafeAreaEdges = SafeAreaEdges.Container;
            Content = view;
            view.TitleChanged += () => Title = view.Title;
        }

        protected override bool OnBackButtonPressed() =>
            _view.OnBackRequested() || base.OnBackButtonPressed();
    }
}
