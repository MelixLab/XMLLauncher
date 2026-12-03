using System.Runtime.CompilerServices;
using LinxLauncher.Models;
using LinxLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;

namespace LinxLauncher.Views;

public sealed partial class VersionsPage
{
    private sealed record Visit(string Library, bool Installed, string Search, int Filter, string? Anchor, double Offset,
        VersionSummary? Selected, Guid? Instance, LoaderKind Loader, string? Build, double DetailOffset, string? Focus,
        ResourcePageTarget? Source, bool ExternalDetail, Visit? BeforeResult, Guid? EntryInstance);
    private static readonly ConditionalWeakTable<Frame, Dictionary<int, Visit>> Visits = new();
    private Visit? _beforeResult;
    private bool _externalDetail;
    private int _visitDepth;
    private Guid? _entryInstance;
    private string? _outgoingAction;
    private bool _ownsReturnFocus;
    private bool _visitControlFocused;
    private (Visit State, int Generation)? _restoreWhenReady;

    internal bool RestoresVisitFocus() => _ownsReturnFocus;

    internal void FocusAfterShellBack()
    {
        if (!_active || !_ownsReturnFocus || !_showingDetail || FindVisit() is not { Focus.Length: > 0 } visit) return;
        // GoBack has attached the cached page, but its controls may still be awaiting layout.
        Frame.UpdateLayout();
        FocusVisitControl(visit);
    }

    private void FocusVisitControl(Visit visit)
    {
        if (!_visitControlFocused && !string.IsNullOrWhiteSpace(visit.Focus) &&
            FindName(visit.Focus) is Control { IsEnabled: true, Visibility: Visibility.Visible } control)
            _visitControlFocused = control.Focus(FocusState.Keyboard);
    }

    private static Guid? RouteInstance(object? argument) => argument switch
    {
        Guid id => id,
        string text when Guid.TryParseExact(text, "D", out var id) => id,
        _ => null
    };

    private Visit? FindVisit()
    {
        if (Frame == null || !Visits.TryGetValue(Frame, out var history)) return null;
        if (history.TryGetValue(_visitDepth, out var visit) && visit.EntryInstance == _entryInstance) return visit;
        // The native frame can report its old stack depth while projecting Back.
        if (_entryInstance is not Guid id) return null;
        var matches = history.Values.Where(v => v.EntryInstance == id).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private void NavigateFromAction(Button button, string route, object parameter)
    {
        _outgoingAction = button.Name;
        try { MainWindow.Instance?.NavigateTo(route, parameter); }
        finally { _outgoingAction = null; }
    }

    private Visit CaptureVisit()
    {
        var focus = _outgoingAction ?? (XamlRoot == null ? null : (FocusManager.GetFocusedElement(XamlRoot) as FrameworkElement)?.Name);
        return new(_libraryAtOpen, _installedOnly, SearchBox.Text, _filter, _returnVersionId,
            _showingDetail && !_wide ? _listOffset : ListViewer()?.VerticalOffset ?? 0,
            _selected, _target?.InstanceId, _loader, (LoaderVersionBox.SelectedItem as LoaderVersion)?.Name,
            DetailScroll.VerticalOffset, string.IsNullOrWhiteSpace(focus) ? null : focus, _resourceSource, _externalDetail, _beforeResult, _entryInstance);
    }

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        if (_active && Frame != null)
        {
            var history = Visits.GetValue(Frame, static _ => new());
            if (e.NavigationMode == NavigationMode.New)
                foreach (var depth in history.Keys.Where(d => d > _visitDepth).ToArray()) history.Remove(depth);
            history[_visitDepth] = CaptureVisit();
        }
        base.OnNavigatingFrom(e);
    }

    private async Task RestoreVisitAsync(Visit visit)
    {
        _visitControlFocused = false;
        try
        {
            _beforeResult = visit.BeforeResult;
            _externalDetail = visit.ExternalDetail;
            _libraryAtOpen = Paths.GameDir;
            _resourceSource = visit.Source;
            SetMode(visit.Installed, requestManifest: false);
            var visitGeneration = _detailGeneration;
            _initializingFilter = true;
            _filter = visit.Filter;
            FilterBox.SelectedIndex = _filter;
            SearchBox.Text = visit.Search;
            _initializingFilter = false;
            if (!_installedOnly && _manifest == null) await LoadManifestAsync();
            if (!_active || visitGeneration != _detailGeneration) return;
            ApplyFilter();
            _returnVersionId = visit.Anchor;
            _listOffset = visit.Offset;
            if (visit.Selected == null || !string.Equals(visit.Library, Paths.GameDir, StringComparison.OrdinalIgnoreCase) && visit.Instance == null)
            { ScheduleViewRestore(visit, visitGeneration); return; }
            InstanceTarget? target = visit.Instance is Guid id ? AppState.Instances.Capture(id) : null;
            ShowVersion(visit.Selected, target, restoreLoader: visit.Loader, restoreBuild: visit.Build);
            _listOffset = visit.Offset;
            if (_beforeResult is not null) VersionBreadcrumb.ParentTitle = LibraryTitle;
            var generation = _detailGeneration;
            await _detailRead;
            if (!_active || generation != _detailGeneration) return;
            ScheduleViewRestore(visit, generation);
        }
        catch (Exception ex)
        {
            Log.Error("Versions.RestoreVisit", ex);
            if (_active) MainWindow.Instance?.Toast(FirstLine(ex.Message), true);
        }
    }

    private void ScheduleViewRestore(Visit visit, int generation)
    {
        _restoreWhenReady = (visit, generation);
        LayoutUpdated -= RestoreAfterLayout;
        LayoutUpdated += RestoreAfterLayout;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => RestoreAfterLayout(null, null));
    }

    private void RestoreAfterLayout(object? sender, object? args)
    {
        if (_restoreWhenReady is not { } pending) return;
        if (_active && pending.Generation == _detailGeneration &&
            (!IsLoaded || XamlRoot == null || (_showingDetail && (DetailScroll.ViewportHeight <= 0 || DetailContent.ActualHeight <= 0)))) return;
        LayoutUpdated -= RestoreAfterLayout;
        _restoreWhenReady = null;
        if (!_active || pending.Generation != _detailGeneration) return;
        try
        {
            if (!_showingDetail) { RestoreListFocus(); return; }
            var state = pending.State;
            if (_wide) ListViewer()?.ChangeView(null, state.Offset, null, true);
            var offset = Math.Clamp(state.DetailOffset, 0, DetailScroll.ScrollableHeight);
            DetailScroll.ChangeView(null, offset, null, true);
            FocusVisitControl(state);
        }
        catch (Exception ex) { Log.Error("Versions.RestoreViewport", ex); }
    }

    private void OpenInstalledResult(InstanceTarget target)
    {
        var source = CaptureVisit();
        OpenRoute(target.InstanceId);
        _beforeResult = source;
        _externalDetail = false;
        VersionBreadcrumb.ParentTitle = LibraryTitle;
    }
}
