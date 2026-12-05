using System.ComponentModel;
using System.Diagnostics;
using ClipVault.Core;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
/// layout pass, not a window creation. What it shows and does lives in <see cref="PopupViewModel"/>.
/// </summary>
public sealed partial class PopupWindow : Window
{
    private const int WidthDip = 400, HeightDip = 540;
    private const int DragBandDip = 12; // the empty padding above the search box
    private static readonly Tab[] TabOrder = [Tab.All, Tab.Text, Tab.Images, Tab.Videos, Tab.Files, Tab.Notes];

    private readonly nint _hwnd;
    private readonly DispatcherQueueTimer _trim;
    private nint _target;
    private bool _opening;
    private bool _visible;
    private bool _exiting;

    private static Vault Vault => App.Current.Vault;

    public PopupViewModel Vm { get; }

    public PopupWindow()
    {
        Vm = new PopupViewModel(Vault, new ThreadPoolWorker(), TimeProvider.System, () => App.Current.Settings.Paused,
            (summary, clock) => new ItemView(summary, clock));
        InitializeComponent();
        ThemeService.Dress(this, Root, new DesktopAcrylicBackdrop());
        NameTabs();
        _hwnd = WindowNative.GetWindowHandle(this);
        // Set here, not bound: the rows must be in place before the first activation.
        List.ItemsSource = Vm.Items;
        Vm.PropertyChanged += OnModelChanged;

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
            e.Cancel = true; // Alt+F4 hides, the tray exit command quits
            Hide();
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState == WindowActivationState.Deactivated && _visible) Hide();
        };

        _trim = DispatcherQueue.CreateTimer();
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

    public void OnCaptured()
    {
        if (_visible) _ = Vm.OnCapturedAsync();
    }

    // ---------- show / hide ----------

    public void ShowAtCursor()
    {
        if (_visible) Hide();
        else if (!_opening) _ = ShowAsync();
    }

    private async Task ShowAsync()
    {
        _opening = true;
        try
        {
            var sw = Stopwatch.StartNew();
            _trim.Stop();
            _target = PasteService.CaptureTarget();
            if (_target == _hwnd) _target = 0;

            Tabs.SelectedItem = Tabs.Items[0];
            await Vm.OpenAsync(); // shown with the first page already listed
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
        catch (Exception e)
        {
            // Fire-and-forget caller: never lose a failure silently.
            DiagLog.Write("popup-open-failed-" + e.GetType().Name);
        }
        finally
        {
            _opening = false;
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
        Vm.Close();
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
        // Opens to the side the language reads toward.
        int x = Math.Clamp(AppLanguage.IsRightToLeft ? p.X - w : p.X, area.X, area.X + area.Width - w);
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

    // ---------- list ----------

    /// <summary>Keeps the controls that are not bound in step with the model.</summary>
    private void OnModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PopupViewModel.Selected))
        {
            List.SelectedItem = Vm.Selected;
            if (Vm.Selected != null) List.ScrollIntoView(Vm.Selected);
        }
        else if (e.PropertyName == nameof(PopupViewModel.Tab))
        {
            Tabs.SelectedItem = Tabs.Items[Array.IndexOf(TabOrder, Vm.Tab)];
            NameTabs();
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        Vm.Selected = List.SelectedItem as ItemViewModel;

    /// <summary>Tabs are icons, with the name on the selected one only: the names do not fit side by side in
    /// every language. Set from code, since the window's bindings start only when it is first shown.</summary>
    private void NameTabs()
    {
        for (int i = 0; i < TabOrder.Length; i++)
        {
            var item = Tabs.Items[i];
            string name = TabName(TabOrder[i]);
            AutomationProperties.SetName(item, name);
            ToolTipService.SetToolTip(item, name);
            item.Text = TabOrder[i] == Vm.Tab ? name : "";
        }
    }

    private static string TabName(Tab tab) => tab switch
    {
        Tab.Text => Strings.TabText,
        Tab.Images => Strings.TabImages,
        Tab.Videos => Strings.TabVideos,
        Tab.Files => Strings.TabFiles,
        Tab.Notes => Strings.TabNotes,
        _ => Strings.TabAll,
    };

    private void OnTabChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        int i = sender.Items.IndexOf(sender.SelectedItem);
        if (i >= 0) Vm.Tab = TabOrder[i];
    }

    private void MaybeLoadMore(ScrollViewer sv)
    {
        if (sv.VerticalOffset >= sv.ScrollableHeight - sv.ViewportHeight) _ = Vm.LoadMoreAsync();
    }

    private ScrollViewer? FindScrollViewer()
    {
        if (VisualTreeHelper.GetChildrenCount(List) == 0) return null;
        DependencyObject d = VisualTreeHelper.GetChild(List, 0);
        while (d is not ScrollViewer && VisualTreeHelper.GetChildrenCount(d) > 0) d = VisualTreeHelper.GetChild(d, 0);
        return d as ScrollViewer;
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is ItemView row) _ = row.EnsureThumbnailAsync(Vault);
    }

    // ---------- keys and pointer ----------

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool ctrl = IsDown(VirtualKey.Control), shift = IsDown(VirtualKey.Shift);
        if (Vm.IsEditing)
        {
            if (e.Key == VirtualKey.Escape) { CancelNote(); e.Handled = true; }
            else if (ctrl && (e.Key == VirtualKey.Enter || e.Key == VirtualKey.S)) { _ = SaveNoteAsync(); e.Handled = true; }
            return;
        }
        // A focused button keeps Enter for itself.
        if (e.Key == VirtualKey.Enter && FocusManager.GetFocusedElement(Root.XamlRoot) is ButtonBase) return;
        var selected = Vm.Selected;
        switch (e.Key)
        {
            case VirtualKey.Escape:
                if (Vm.SearchText.Length > 0) Vm.SearchText = "";
                else Hide();
                break;
            case VirtualKey.Enter:
                _ = PasteSelectionAsync(plain: shift);
                break;
            case VirtualKey.Down: Vm.Move(1); break;
            case VirtualKey.Up: Vm.Move(-1); break;
            case VirtualKey.PageDown: Vm.Move(6); break;
            case VirtualKey.PageUp: Vm.Move(-6); break;
            case VirtualKey.Tab when ctrl:
                Vm.Tab = TabOrder[(Array.IndexOf(TabOrder, Vm.Tab) + (shift ? -1 : 1) + TabOrder.Length) % TabOrder.Length];
                break;
            case >= VirtualKey.Number1 and <= VirtualKey.Number6 when ctrl:
                Vm.Tab = TabOrder[e.Key - VirtualKey.Number1];
                break;
            case VirtualKey.P when ctrl && selected != null: _ = Vm.TogglePinAsync(selected); break;
            case VirtualKey.Delete when shift && selected != null: _ = Vm.DeleteAsync(selected); break;
            case VirtualKey.N when ctrl: _ = EditNoteAsync(null); break;
            case VirtualKey.E when ctrl && selected?.Kind == ItemKind.Note: _ = EditNoteAsync(selected); break;
            default: return;
        }
        e.Handled = true;
    }

    private static bool IsDown(VirtualKey k) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private static ItemViewModel? Row(object sender) => (sender as FrameworkElement)?.DataContext as ItemViewModel;

    private void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ItemViewModel item) _ = PasteAsync(item, plain: false);
    }

    private void OnRowEntered(object sender, PointerRoutedEventArgs e)
    {
        if (Row(sender) is { } item) item.IsHovered = true;
    }

    private void OnRowExited(object sender, PointerRoutedEventArgs e)
    {
        if (Row(sender) is { } item) item.IsHovered = false;
    }

    private void OnRowPin(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { } item) return;
        Search.Focus(FocusState.Programmatic); // the button goes away with the old row
        _ = Vm.TogglePinAsync(item);
    }

    private void OnRowDelete(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { } item) return;
        Search.Focus(FocusState.Programmatic);
        _ = Vm.DeleteAsync(item);
    }

    private void OnRowMore(object sender, RoutedEventArgs e)
    {
        if (Row(sender) is { } item) RowMenu(item).ShowAt((FrameworkElement)sender);
    }

    private void OnItemContextRequested(UIElement sender, ContextRequestedEventArgs args)
    {
        if (Row(sender) is not { } item) return;
        Vm.Selected = item;
        RowMenu(item).ShowAt(sender, new FlyoutShowOptions());
        args.Handled = true;
    }

    private MenuFlyout RowMenu(ItemViewModel item)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Entry(Strings.Paste, Strings.KeyEnter, "", () => _ = PasteAsync(item, false)));
        if (item.Kind != ItemKind.Image)
            menu.Items.Add(Entry(Strings.PastePlain, $"{Strings.KeyShift}+{Strings.KeyEnter}", "", () => _ = PasteAsync(item, true)));
        menu.Items.Add(Entry(item.PinLabel, "Ctrl+P", item.PinGlyph, () => _ = Vm.TogglePinAsync(item)));

        var expiry = new MenuFlyoutSubItem { Text = Strings.ExpiryMenu, Icon = new FontIcon { Glyph = "" } };
        foreach (var (text, choice) in new[]
        {
            (Strings.ExpiryHour, ExpiryChoice.Hour), (Strings.ExpiryDay, ExpiryChoice.Day),
            (Strings.ExpiryWeek, ExpiryChoice.Week), (Strings.ExpiryNever, ExpiryChoice.Never),
            (Strings.ExpiryDefault, ExpiryChoice.Default),
        })
            expiry.Items.Add(Entry(text, "", null, () => _ = Vm.SetExpiryAsync(item, choice)));
        menu.Items.Add(expiry);

        if (item.Kind == ItemKind.Note) menu.Items.Add(Entry(Strings.EditNote, "Ctrl+E", "", () => _ = EditNoteAsync(item)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Entry(Strings.Delete, $"{Strings.KeyShift}+{Strings.KeyDelete}", "", () => _ = Vm.DeleteAsync(item)));
        return menu;
    }

    private static MenuFlyoutItem Entry(string text, string keys, string? glyph, Action run)
    {
        var entry = new MenuFlyoutItem { Text = text, KeyboardAcceleratorTextOverride = keys };
        if (glyph != null) entry.Icon = new FontIcon { Glyph = glyph };
        entry.Click += (_, _) => run();
        return entry;
    }

    private void OnOpenSettings(object sender, RoutedEventArgs e)
    {
        Hide();
        App.Current.ShowSettings();
    }

    // ---------- paste ----------

    private async Task PasteSelectionAsync(bool plain)
    {
        Vm.SearchText = Search.Text; // in case the binding has not caught up with the last key
        if (await Vm.AcceptAsync() is { } item) await PasteAsync(item, plain);
    }

    private async Task PasteAsync(ItemViewModel item, bool plain)
    {
        if (!_visible) return; // a second request for the same popup
        nint target = _target;
        var summary = item.Summary;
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

    private void OnNewNote(object sender, RoutedEventArgs e) => _ = EditNoteAsync(null);
    private void OnSaveNote(object sender, RoutedEventArgs e) => _ = SaveNoteAsync();
    private void OnCancelNote(object sender, RoutedEventArgs e) => CancelNote();

    private async Task EditNoteAsync(ItemViewModel? note)
    {
        await Vm.EditNoteAsync(note);
        if (Vm.IsEditing) (note == null ? NoteTitle : NoteBody).Focus(FocusState.Programmatic);
    }

    private async Task SaveNoteAsync()
    {
        await Vm.SaveNoteAsync();
        if (!Vm.IsEditing) Search.Focus(FocusState.Programmatic);
    }

    private void CancelNote()
    {
        Vm.CancelNote();
        Search.Focus(FocusState.Programmatic);
    }
}
