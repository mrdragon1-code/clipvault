using System.Collections.ObjectModel;
using System.Diagnostics;
using ClipVault.Core;
using ClipVault.Core.Platform;
using ClipVault.Core.Vault;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using WinRT.Interop;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.App;

/// <summary>
/// The Win+V popup. Created once at start and only shown or hidden, so opening it costs a query and a
/// layout pass, not a window creation.
/// </summary>
public sealed partial class PopupWindow : Window
{
    private const int PageSize = 50;
    private static readonly System.Globalization.CultureInfo ItCulture = System.Globalization.CultureInfo.GetCultureInfo("it-IT");
    private const int WidthDip = 400, HeightDip = 540;
    private const int DragBandDip = 12; // the empty padding above the search box
    private static readonly Tab[] TabOrder = [Tab.All, Tab.Text, Tab.Images, Tab.Videos, Tab.Files, Tab.Notes];

    private readonly ObservableCollection<ItemVm> _items = [];
    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _searchDebounce;
    private readonly DispatcherQueueTimer _trim;
    private nint _target;
    private ulong _total;
    private bool _loadingMore;
    private long? _editingNote;
    private bool _visible;
    private bool _exiting;

    private static Vault Vault => App.Current.Vault;

    public PopupWindow()
    {
        InitializeComponent();
        _hwnd = WindowNative.GetWindowHandle(this);
        List.ItemsSource = _items;

        var presenter = OverlappedPresenter.CreateForDialog();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        presenter.SetBorderAndTitleBar(hasBorder: true, hasTitleBar: false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange) UpdateDragBand();
        };
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        AppWindow.Closing += (_, e) =>
        {
            if (_exiting) return;
            e.Cancel = true; // Alt+F4 hides, the tray "Esci" quits
            Hide();
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated && _visible) Hide();
        };

        var q = DispatcherQueue;
        _searchDebounce = q.CreateTimer();
        _searchDebounce.Interval = TimeSpan.FromMilliseconds(60);
        _searchDebounce.IsRepeating = false;
        _searchDebounce.Tick += (_, _) => Reload();
        _trim = q.CreateTimer();
        _trim.Interval = TimeSpan.FromSeconds(10);
        _trim.IsRepeating = false;
        _trim.Tick += (_, _) => TrimMemory();

        List.Loaded += (_, _) =>
        {
            if (FindScrollViewer() is { } sv) sv.ViewChanged += (_, _) => MaybeLoadMore(sv);
        };
    }

    public void SetTheme(ElementTheme theme) => Root.RequestedTheme = theme;

    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    // ---------- show / hide ----------

    public void ShowAtCursor()
    {
        if (_visible)
        {
            Hide();
            return;
        }
        var sw = Stopwatch.StartNew();
        _trim.Stop();
        _target = PasteService.CaptureTarget();
        if (_target == _hwnd) _target = 0;

        Search.Text = "";
        Tabs.SelectedItem = Tabs.Items[0];
        CloseEditor();
        Reload();
        PlaceNearCursor();
        AppWindow.Show(true);
        Activate();
        PasteService.Focus(_hwnd);
        _visible = true;
        Search.Focus(FocusState.Programmatic);
        CompositionTarget.Rendering += FirstFrame;
        _ = EnsureForegroundAsync();

        void FirstFrame(object? s, object e)
        {
            CompositionTarget.Rendering -= FirstFrame;
            DiagLog.Write($"popup-ms:{sw.ElapsedMilliseconds}");
        }
    }

    /// <summary>
    /// Windows sometimes ignores the first focus request. Keys typed then would land in the app below, so
    /// keep asking briefly until the popup really is in front.
    /// </summary>
    private async Task EnsureForegroundAsync()
    {
        for (int i = 1; i <= 10; i++)
        {
            await Task.Delay(15);
            if (!_visible) return;
            if (GetForegroundWindow() == _hwnd)
            {
                if (i > 1) DiagLog.Write($"popup-focus-retry:{i}");
                return;
            }
            Activate();
            PasteService.Focus(_hwnd);
            Search.Focus(FocusState.Programmatic);
        }
        DiagLog.Write("popup-focus-failed");
    }

    private void Hide()
    {
        _visible = false;
        AppWindow.Hide();
        _items.Clear(); // drop thumbnails while hidden
        _trim.Start();
    }

    /// <summary>Gives memory back while idle; the next show pages it in again.</summary>
    private static void TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        EmptyWorkingSet(GetCurrentProcess());
    }

    private void PlaceNearCursor()
    {
        GetCursorPos(out POINT p);
        var area = DisplayArea.GetFromPoint(new PointInt32(p.X, p.Y), DisplayAreaFallback.Nearest).WorkArea;
        double scale = GetDpiForWindow(_hwnd) / 96.0;
        int w = (int)(WidthDip * scale), h = (int)(HeightDip * scale);
        int x = Math.Clamp(p.X, area.X, area.X + area.Width - w);
        int y = p.Y + h <= area.Y + area.Height ? p.Y : p.Y - h; // open upward near the bottom edge
        y = Math.Clamp(y, area.Y, area.Y + area.Height - h);
        AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
        UpdateDragBand();
    }

    /// <summary>
    /// Lets the empty band at the top be dragged like a title bar. The window has no title bar, so Windows
    /// otherwise treats all of it as client area. The rectangle is in pixels, so it is refreshed whenever the
    /// window size changes (dragging onto a monitor with another scale resizes it).
    /// </summary>
    private void UpdateDragBand()
    {
        double scale = GetDpiForWindow(_hwnd) / 96.0;
        var band = new RectInt32(0, 0, AppWindow.ClientSize.Width, (int)(DragBandDip * scale));
        InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(NonClientRegionKind.Caption, [band]);
    }

    // ---------- data ----------

    private Tab CurrentTab => TabOrder[Math.Max(0, Tabs.Items.IndexOf(Tabs.SelectedItem))];

    public void OnCaptured()
    {
        if (_visible && _editingNote == null) Reload();
    }

    private void Reload()
    {
        long? keep = (List.SelectedItem as ItemVm)?.Id;
        _items.Clear();
        _total = 0;
        try
        {
            var page = Vault.Query(Search.Text, CurrentTab, 0, PageSize);
            _total = page.Total;
            foreach (var s in page.Items) _items.Add(new ItemVm(s));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"query-failed:{e.Code}");
        }
        int idx = keep is long k ? Math.Max(0, IndexOf(k)) : 0;
        List.SelectedIndex = _items.Count > 0 ? idx : -1;
        if (_items.Count > 0) List.ScrollIntoView(_items[List.SelectedIndex]);
        UpdateEmptyState();
        UpdateFooter();
    }

    private int IndexOf(long id)
    {
        for (int i = 0; i < _items.Count; i++)
            if (_items[i].Id == id) return i;
        return -1;
    }

    private void MaybeLoadMore(ScrollViewer sv)
    {
        if (_loadingMore || (ulong)_items.Count >= _total) return;
        if (sv.VerticalOffset < sv.ScrollableHeight - sv.ViewportHeight) return;
        LoadMore();
    }

    private void LoadMore()
    {
        _loadingMore = true;
        try
        {
            var page = Vault.Query(Search.Text, CurrentTab, _items.Count, PageSize);
            foreach (var s in page.Items) _items.Add(new ItemVm(s));
            _total = page.Total;
        }
        catch (VaultException e)
        {
            DiagLog.Write($"query-failed:{e.Code}");
        }
        finally
        {
            _loadingMore = false;
        }
    }

    private ScrollViewer? FindScrollViewer()
    {
        if (VisualTreeHelper.GetChildrenCount(List) == 0) return null;
        DependencyObject d = VisualTreeHelper.GetChild(List, 0);
        while (d is not ScrollViewer && VisualTreeHelper.GetChildrenCount(d) > 0) d = VisualTreeHelper.GetChild(d, 0);
        return d as ScrollViewer;
    }

    private void UpdateEmptyState()
    {
        bool empty = _items.Count == 0 && _editingNote == null;
        Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyAction.Visibility = Visibility.Collapsed;
        if (!empty) return;
        if (Search.Text.Length > 0)
        {
            EmptyTitle.Text = $"Nessun risultato per “{Search.Text}”";
            EmptyHint.Text = "Puoi filtrare con app:nome, tipo:immagine, oggi, ieri o data:2026-11-28.";
        }
        else if (CurrentTab == Tab.Notes)
        {
            EmptyTitle.Text = "Nessuna nota";
            EmptyHint.Text = "Le note restano finché non le elimini.";
            EmptyAction.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyTitle.Text = "Niente da mostrare";
            EmptyHint.Text = App.Current.Settings.Paused
                ? "La cattura è in pausa. Riattivala dal menu dell'icona nella barra."
                : "Copia qualcosa con Ctrl+C e lo ritrovi qui.";
        }
    }

    private void UpdateFooter()
    {
        if (_editingNote != null)
            Footer.Text = "Ctrl+Invio salva · Esc annulla";
        else if (App.Current.Settings.Paused)
            Footer.Text = "Cattura in pausa";
        else
            Footer.Text = _total switch
            {
                0 => "",
                1 => "1 voce · Invio incolla · Maiusc+Invio testo semplice",
                _ => $"{_total.ToString("N0", ItCulture)} voci · Invio incolla · Maiusc+Invio testo semplice",
            };
        NewNote.Visibility = _editingNote == null ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- events ----------

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_visible) return;
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_visible) Reload();
    }

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ItemVm vm) _ = PasteAsync(vm, plain: false);
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is ItemVm vm) _ = vm.EnsureThumbnailAsync(Vault);
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        Hide();
        App.Current.ShowSettings();
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        if (_editingNote != null)
        {
            if (e.Key == VirtualKey.Escape) { CloseEditor(); e.Handled = true; }
            else if (ctrl && (e.Key == VirtualKey.Enter || e.Key == VirtualKey.S)) { SaveEditor(); e.Handled = true; }
            return;
        }
        var selected = List.SelectedItem as ItemVm;
        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (Search.Text.Length > 0) Search.Text = "";
                else Hide();
                break;
            case VirtualKey.Enter when selected != null:
                _ = PasteAsync(selected, plain: shift);
                break;
            case VirtualKey.Down: Move(1); break;
            case VirtualKey.Up: Move(-1); break;
            case VirtualKey.PageDown: Move(6); break;
            case VirtualKey.PageUp: Move(-6); break;
            case VirtualKey.Tab when ctrl: SwitchTab(shift ? -1 : 1); break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number6 when ctrl:
                Tabs.SelectedItem = Tabs.Items[e.Key - VirtualKey.Number1];
                break;
            case VirtualKey.P when ctrl && selected != null: TogglePin(selected); break;
            case VirtualKey.Delete when shift && selected != null: DeleteItem(selected); break;
            case VirtualKey.N when ctrl: OpenEditor(null); break;
            case VirtualKey.E when ctrl && selected?.Kind == ItemKind.Note: OpenEditor(selected); break;
            default: return;
        }
        e.Handled = true;
    }

    private static bool IsDown(VirtualKey k) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void Move(int delta)
    {
        if (_items.Count == 0) return;
        int i = Math.Clamp(List.SelectedIndex + delta, 0, _items.Count - 1);
        if (i == _items.Count - 1 && (ulong)_items.Count < _total) LoadMore();
        List.SelectedIndex = i;
        List.ScrollIntoView(_items[i]);
    }

    private void SwitchTab(int delta)
    {
        int i = (Tabs.Items.IndexOf(Tabs.SelectedItem) + delta + Tabs.Items.Count) % Tabs.Items.Count;
        Tabs.SelectedItem = Tabs.Items[i];
    }

    private void OnItemContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if ((sender as FrameworkElement)?.DataContext is not ItemVm vm) return;
        List.SelectedItem = vm;
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Incolla", "Invio", () => _ = PasteAsync(vm, false)));
        if (vm.Kind is not ItemKind.Image)
            menu.Items.Add(Item("Incolla come testo semplice", "Maiusc+Invio", () => _ = PasteAsync(vm, true)));
        menu.Items.Add(Item(vm.Summary.Pinned ? "Sblocca" : "Fissa", "Ctrl+P", () => TogglePin(vm)));
        if (vm.Kind == ItemKind.Note) menu.Items.Add(Item("Modifica nota", "Ctrl+E", () => OpenEditor(vm)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Elimina", "Maiusc+Canc", () => DeleteItem(vm)));
        menu.ShowAt(sender, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions());
        args.Handled = true;

        static MenuFlyoutItem Item(string text, string keys, Action a)
        {
            var mi = new MenuFlyoutItem { Text = text, KeyboardAcceleratorTextOverride = keys };
            mi.Click += (_, _) => a();
            return mi;
        }
    }

    // ---------- actions ----------

    private void TogglePin(ItemVm vm)
    {
        try
        {
            Vault.SetPinned(vm.Id, !vm.Summary.Pinned);
            Reload();
        }
        catch (VaultException e) { DiagLog.Write($"pin-failed:{e.Code}"); }
    }

    private void DeleteItem(ItemVm vm)
    {
        int idx = List.SelectedIndex;
        try
        {
            Vault.Delete(vm.Id);
            _items.Remove(vm);
            _total = _total > 0 ? _total - 1 : 0;
            if (_items.Count > 0) List.SelectedIndex = Math.Min(idx, _items.Count - 1);
            UpdateEmptyState();
            UpdateFooter();
        }
        catch (VaultException e) { DiagLog.Write($"delete-failed:{e.Code}"); }
    }

    private async Task PasteAsync(ItemVm vm, bool plain)
    {
        nint target = _target;
        var summary = vm.Summary;
        Hide();
        try
        {
            bool ok = await Task.Run(() => PutOnClipboard(summary, plain));
            if (!ok)
            {
                DiagLog.Write("paste-clipboard-failed");
                return;
            }
            try { Vault.Touch(summary.Id); }
            catch (VaultException e) { DiagLog.Write($"touch-failed:{e.Code}"); }
            if (!await PasteService.PasteIntoAsync(target)) DiagLog.Write("paste-focus-failed");
        }
        catch (Exception e)
        {
            // Fire-and-forget caller: never lose a failure silently.
            DiagLog.Write("paste-error-" + e.GetType().Name);
        }
    }

    private static bool PutOnClipboard(ItemSummary s, bool plain)
    {
        try
        {
            var paste = App.Current.Paste;
            if (s.Kind == ItemKind.Image)
                return paste.SetClipboardImage(Vault.GetImage(s.Id, ImageFormat.Png), Vault.GetImage(s.Id, ImageFormat.Dib));
            var (kind, content) = Vault.GetContent(s.Id);
            if (kind is ItemKind.File or ItemKind.Video)
            {
                var paths = content.Split('\n');
                return paste.SetClipboard(plain ? new TextClip(string.Join("\r\n", paths)) : new FilesClip(paths));
            }
            return paste.SetClipboard(new TextClip(content));
        }
        catch (VaultException e)
        {
            DiagLog.Write($"paste-read-failed:{e.Code}");
            return false;
        }
    }

    // ---------- notes ----------

    private void OnNewNote(object sender, RoutedEventArgs e) => OpenEditor(null);
    private void OnSaveNote(object sender, RoutedEventArgs e) => SaveEditor();
    private void OnCancelNote(object sender, RoutedEventArgs e) => CloseEditor();

    private void OpenEditor(ItemVm? note)
    {
        _editingNote = note?.Id ?? 0;
        NoteTitle.Text = note?.Summary.Title ?? "";
        NoteBody.Text = "";
        if (note != null)
        {
            try { NoteBody.Text = Vault.GetContent(note.Id).Content; }
            catch (VaultException e) { DiagLog.Write($"note-read-failed:{e.Code}"); }
        }
        Editor.Visibility = Visibility.Visible;
        List.Visibility = Visibility.Collapsed;
        Empty.Visibility = Visibility.Collapsed;
        Search.IsEnabled = false;
        Tabs.IsEnabled = false;
        UpdateFooter();
        (note == null ? NoteTitle : NoteBody).Focus(FocusState.Programmatic);
    }

    private void SaveEditor()
    {
        if (string.IsNullOrWhiteSpace(NoteBody.Text) && string.IsNullOrWhiteSpace(NoteTitle.Text))
        {
            CloseEditor();
            return;
        }
        try
        {
            Vault.UpsertNote(_editingNote is > 0 ? _editingNote : null, NoteTitle.Text, NoteBody.Text);
        }
        catch (VaultException e)
        {
            DiagLog.Write($"note-save-failed:{e.Code}");
            return;
        }
        CloseEditor();
        Tabs.SelectedItem = Tabs.Items[Array.IndexOf(TabOrder, Tab.Notes)];
        Reload();
    }

    private void CloseEditor()
    {
        bool wasOpen = _editingNote != null;
        _editingNote = null;
        Editor.Visibility = Visibility.Collapsed;
        List.Visibility = Visibility.Visible;
        Search.IsEnabled = true;
        Tabs.IsEnabled = true;
        if (wasOpen)
        {
            UpdateEmptyState();
            UpdateFooter();
            Search.Focus(FocusState.Programmatic);
        }
    }
}
