using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Sox.App.Interop;
using Sox.App.Services;
using Sox.App.ViewModels;
using Sox.Core;
using Sox.Core.Hook.Ipc;
using Sox.Core.Wire;
using Windows.System;
using WinUIEx;

namespace Sox.App;

/// <summary>
/// The Listary-style panel that docks under a file dialog. It appears when the hook reports a dialog
/// became active, searches globally, and on pick tells the hook to navigate the dialog to the chosen
/// folder (a picked file resolves to its containing folder). It deliberately does NOT take focus on
/// show, so the user's normal typing in the dialog is undisturbed; clicking the box or pressing Ctrl+K
/// (routed by the hook as <see cref="IpcMessageId.FocusInlineSearch"/>) moves focus here.
/// </summary>
public sealed partial class InlineSearchWindow : WindowEx
{
    private const int MaxVisibleRows = 7;
    private const int MaxResults = 60;
    private const int RowHeightDip = 40;

    private readonly SearchHost _searchHost;
    private readonly HookIpcClient _hookIpc;
    private readonly ThemeService _themeService;
    private readonly System.Collections.ObjectModel.ObservableCollection<ResultItem> _results = [];
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _debounce;
    private readonly Dictionary<string, ResultItem> _resultCache = new(StringComparer.OrdinalIgnoreCase);

    private IntPtr _dialogHwnd;
    private string _folder = string.Empty;
    private CancellationTokenSource? _searchCts;
    private bool _suppressTextChanged;
    private bool _shown;
    // The dialog the panel has already taken the keyboard for. The hook re-reports a dialog constantly
    // (path polling) and re-shows the panel after every hide, so without this the panel re-ran Activate()
    // on that same dialog every time -- stealing the foreground back from the file dialog on a loop. Its
    // own controls (the file-type dropdown, 打开/取消) could then never be used: a popup closes the very
    // instant it loses focus, and every click on the dialog was spent just re-activating it.
    private IntPtr _focusedDialog;
    private EmptyListMode _emptyMode = EmptyListMode.OpenFolders;
    private readonly List<string> _openedFolders = [];
    private string? _suggestedFolder;
    private string _quickSwitchHotkey = "Ctrl+G";

    // What the empty-query list shows: the Quick Switch targets (other open Explorer folders), the
    // recently opened folders, or the user's pinned favorites.
    private enum EmptyListMode
    {
        OpenFolders,
        History,
        Favorites,
    }

    public InlineSearchWindow(SearchHost searchHost, HookIpcClient hookIpc, ThemeService themeService)
    {
        _searchHost = searchHost;
        _hookIpc = hookIpc;
        _themeService = themeService;
        InitializeComponent();

        // Mirror MainWindow's window setup exactly so the material, rounding and frame match the
        // spotlight. In particular, do NOT set WinUIEx's IsTitleBarVisible here: MainWindow leaves it at
        // its default and only collapses the title-bar height, and setting it false re-introduced a frame
        // strip along the top of this window. The panel is not topmost: it is made an OWNED window of the
        // file dialog (see ShowForDialog), which keeps it directly above that dialog without floating over
        // unrelated applications.
        ExtendsContentIntoTitleBar = true;
        AppWindow.Title = "Sox";

        try
        {
            AppWindow.TitleBar.PreferredHeightOption = Microsoft.UI.Windowing.TitleBarHeightOption.Collapsed;
        }
        catch (Exception ex)
        {
            Log.Error("Inline: title bar setup failed", ex);
        }

        // Transparent window backdrop so the card's rounded corners sit on nothing: without this the
        // window paints its own (square) background and the corners outside the card show as hard angles.
        SystemBackdrop = new WinUIEx.TransparentTintBackdrop { TintColor = Microsoft.UI.Colors.Transparent };
        StripWindowChrome();

        // Same material engine as the spotlight card, so the panel matches it. Stretch and theme are
        // applied on Loaded, exactly like MainWindow: SetCardStretch before the control is loaded does not
        // take effect. The ActualThemeChanged / ThemeChanged re-applies are what MainWindow relies on too:
        // setting RequestedTheme takes effect asynchronously, so the first ApplyBackdrop (right after
        // RequestedTheme is set) resolves the OLD theme, and only the follow-up call made from
        // ActualThemeChanged configures the acrylic/Mica controller with the correct light/dark theme.
        // Without them the panel kept a material tinted for the wrong theme -- most obvious in light mode.
        RootCard.Loaded += (_, _) =>
        {
            RootCard.SetCardStretch(true);
            ApplyTheme();
        };
        RootCard.ActualThemeChanged += (_, _) => ApplyTheme();
        _themeService.ThemeChanged += (_, _) => DispatcherQueue.TryEnqueue(ApplyTheme);

        _debounce = DispatcherQueue.CreateTimer();
        _debounce.Interval = TimeSpan.FromMilliseconds(30);
        _debounce.IsRepeating = false;
        _debounce.Tick += (_, _) => _ = RunSearchAsync();

        ResultList.ItemsSource = _results;
        SearchBox.KeyDown += SearchBox_KeyDown;

        _hookIpc.OnActiveWindowMoved += () => DispatcherQueue.TryEnqueue(Reposition);
        _hookIpc.OnExplorerDeactivated += () => DispatcherQueue.TryEnqueue(HidePanel);
        _hookIpc.OnFocusInlineSearchRequested += () => DispatcherQueue.TryEnqueue(FocusBox);
        _hookIpc.OnOpenedFoldersCaptured += folders => DispatcherQueue.TryEnqueue(() => OnOpenedFolders(folders));

        // The opened-folder list is a snapshot the hook only computes on request, so it goes stale as the
        // user opens/closes Explorer windows or navigates. Ask for a fresh snapshot whenever Explorer
        // activity is reported while the panel is up, so the list tracks what is actually open.
        _hookIpc.OnExplorerActivated += (_, _, _, _) => DispatcherQueue.TryEnqueue(RequestOpenedFoldersIfVisible);
        _hookIpc.OnPathCaptured += (_, _, _) => DispatcherQueue.TryEnqueue(RequestOpenedFoldersIfVisible);
    }

    private void ApplyTheme()
    {
        var snapshot = _themeService.Current;
        RootCard.RequestedTheme = snapshot.Theme;
        var config = Materials.BackdropStyles.Get(snapshot.BackdropParameters.Style);
        RootCard.ApplyBackdrop(snapshot.BackdropParameters, config.ControllerKind, isImageMode: false, hasColorization: false);
    }

    // Remove the window's own frame and DWM rounding so the card's rounded corners are the only ones
    // drawn; otherwise the frame's arcs sit at a different radius and read as a second, offset corner.
    private void StripWindowChrome()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);

        var style = Interop.NativeMethods.GetWindowLong(hwnd, Interop.NativeMethods.GWL_STYLE);
        style &= ~(Interop.NativeMethods.WS_CAPTION
            | Interop.NativeMethods.WS_THICKFRAME
            | Interop.NativeMethods.WS_BORDER
            | Interop.NativeMethods.WS_DLGFRAME
            | Interop.NativeMethods.WS_SYSMENU
            | Interop.NativeMethods.WS_MINIMIZEBOX
            | Interop.NativeMethods.WS_MAXIMIZEBOX);
        Interop.NativeMethods.SetWindowLong(hwnd, Interop.NativeMethods.GWL_STYLE, style);

        var exStyle = Interop.NativeMethods.GetWindowLong(hwnd, Interop.NativeMethods.GWL_EXSTYLE);
        exStyle |= Interop.NativeMethods.WS_EX_TOOLWINDOW;
        exStyle &= ~Interop.NativeMethods.WS_EX_APPWINDOW;
        Interop.NativeMethods.SetWindowLong(hwnd, Interop.NativeMethods.GWL_EXSTYLE, exStyle);

        // SetWindowLong only records the new style; the frame is not recomputed until a SetWindowPos with
        // SWP_FRAMECHANGED, so without this the old square non-client frame stays painted (the leftover
        // border around the rounded card). MainWindow does the same in its own ShowWindow.
        Interop.NativeMethods.SetWindowPos(
            hwnd,
            IntPtr.Zero,
            0, 0, 0, 0,
            Interop.NativeMethods.SWP_NOMOVE | Interop.NativeMethods.SWP_NOSIZE | Interop.NativeMethods.SWP_NOZORDER | Interop.NativeMethods.SWP_FRAMECHANGED);

        // The card draws its own antialiased rounded corners (CardCornerRadius=8) and the window's square
        // frame falls exactly on the card, so tell DWM not to round (or border) the frame: a second set of
        // arcs at a different radius would read as an offset double corner.
        var corner = Interop.NativeMethods.DWMWCP_DONOTROUND;
        Interop.NativeMethods.DwmSetWindowAttribute(hwnd, Interop.NativeMethods.DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(int));
        var border = unchecked((int)Interop.NativeMethods.DWMWA_COLOR_NONE);
        Interop.NativeMethods.DwmSetWindowAttribute(hwnd, Interop.NativeMethods.DWMWA_BORDER_COLOR, ref border, sizeof(int));

        Interop.NativeMethods.RedrawWindow(
            hwnd,
            IntPtr.Zero,
            IntPtr.Zero,
            Interop.NativeMethods.RDW_INVALIDATE | Interop.NativeMethods.RDW_UPDATENOW | Interop.NativeMethods.RDW_ALLCHILDREN | Interop.NativeMethods.RDW_FRAME);
    }

    /// <summary>Shows the panel docked under <paramref name="dialogHwnd"/> and points it at
    /// <paramref name="folder"/>.</summary>
    public void ShowForDialog(IntPtr dialogHwnd, string folder)
    {
        var sameDialog = _dialogHwnd == dialogHwnd;
        var previousFolder = _folder;
        _dialogHwnd = dialogHwnd;
        if (!string.IsNullOrWhiteSpace(folder))
        {
            _folder = folder;
        }

        var folderChanged = !string.Equals(
            previousFolder.TrimEnd('\\'), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

        // The hook re-reports the same dialog (path polling, focus changes). Only the first report should
        // reset the box and take focus; a repeat must leave the user's typing and caret alone, or the
        // panel fights the keyboard on every poll. When the folder actually changed (the user navigated
        // the dialog, e.g. by picking a row here), refresh the open-folder list so it reflects the new
        // location instead of the one we just left.
        if (sameDialog && _shown)
        {
            UpdateToggleGlyphs();
            if (folderChanged)
            {
                RequestOpenedFolders();
                if (string.IsNullOrEmpty(SearchBox.Text))
                {
                    ShowOpenedFolders();
                }
            }

            Reposition();
            return;
        }

        // Make the panel an OWNED window of the file dialog: an owned window always floats directly above
        // its owner and follows it, which is the Listary behaviour. This replaces WS_EX_TOPMOST, which
        // made the panel hover over every unrelated application.
        var selfHwndForOwner = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Interop.NativeMethods.SetWindowLongPtr(selfHwndForOwner, Interop.NativeMethods.GWLP_HWNDPARENT, dialogHwnd);

        // Tell the hook the window is up, so its key handling keeps the dialog's own behaviour while the
        // panel only receives keys when clicked into.
        _hookIpc.SendMessage(new IpcMessage { Id = IpcMessageId.SetInlineWindowOnScreen, BoolVal = true });
        // Ask for the list of currently-open Explorer folders, shown while the box is empty so the user
        // can jump to any of them (Listary's Quick Switch list).
        RequestOpenedFolders();

        var selfHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var firstShow = !_shown;

        if (firstShow)
        {
            _shown = true;
            try
            {
                WinUIEx.WindowExtensions.Show(this);
            }
            catch (Exception ex)
            {
                Log.Error("Inline: Show() failed", ex);
            }
        }
        else
        {
            // Re-show WITHOUT activating. WinUIEx's Show maps with SW_SHOW, which ACTIVATES the window; on a
            // re-show after the panel had been hidden that yanked the foreground straight back off the file
            // dialog, so its dropdown closed the instant it opened and its buttons needed a click just to
            // re-activate the dialog. SWP_SHOWWINDOW maps the existing window again and SWP_NOACTIVATE keeps
            // the dialog the active window.
            NativeMethods.SetWindowPos(
                selfHwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE
                    | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE
                    | NativeMethods.SWP_SHOWWINDOW);
        }

        // WinUI's own Show does not always map the window on screen when it was never activated; drive
        // it through Win32 directly, and use SW_SHOWNOACTIVATE so the dialog keeps focus and the user's
        // typing is not interrupted.
        NativeMethods.ShowWindow(selfHwnd, NativeMethods.SW_SHOWNOACTIVATE);

        // Start with an empty query: show the open-folder list until the user types.
        _suppressTextChanged = true;
        SearchBox.Text = string.Empty;
        _suppressTextChanged = false;
        _emptyMode = EmptyListMode.OpenFolders;
        _quickSwitchHotkey = LoadQuickSwitchHotkey();
        UpdateToggleGlyphs();
        ShowOpenedFolders();
        Reposition();

        // Take the keyboard only the FIRST time this dialog summons the panel: taking it hands the
        // foreground to the panel so typing goes straight into the box (Listary behaviour), and the hook's
        // focus filter ignores this process's own windows so that does not count as the dialog losing
        // focus. A later re-show (the hook re-reporting the same dialog after the panel was hidden) must
        // NOT steal focus again -- see _focusedDialog.
        if (_focusedDialog != dialogHwnd)
        {
            _focusedDialog = dialogHwnd;
            FocusBox();
        }
    }

    private void OnOpenedFolders(IReadOnlyList<string> folders)
    {
        // The hook lists the most-recently-browsed folder first (the Quick Switch target). Remember it so
        // ShowOpenedFolders can label exactly that row, and only if it survives the current-folder filter.
        _suggestedFolder = folders.Count > 0 ? folders[0] : null;

        _openedFolders.Clear();
        foreach (var f in folders)
        {
            if (!string.IsNullOrWhiteSpace(f)
                && !string.Equals(f.TrimEnd('\\'), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                _openedFolders.Add(f);
            }
        }

        // Only refresh the visible list if the user has not started typing.
        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            ShowOpenedFolders();
            Reposition();
        }
    }

    // Ask the hook for a fresh opened-folder snapshot. The hook computes it on demand and never pushes it,
    // so this is how the list stays current.
    private void RequestOpenedFolders() =>
        _hookIpc.SendMessage(new IpcMessage { Id = IpcMessageId.RequestOpenedFolders });

    private static string LoadQuickSwitchHotkey()
    {
        try
        {
            var hotkey = Sox.Core.UserSettings.Load().Hotkeys.QuickSwitchHotkey;
            return string.IsNullOrWhiteSpace(hotkey) ? "Ctrl+G" : hotkey;
        }
        catch
        {
            return "Ctrl+G";
        }
    }

    private void RequestOpenedFoldersIfVisible()
    {
        if (_shown)
        {
            RequestOpenedFolders();
        }
    }

    // The empty-query list: Quick Switch targets (other open Explorer folders), recently opened folders,
    // or pinned favorites, depending on which toggle the user last chose.
    private void ShowOpenedFolders()
    {
        _results.Clear();

        var folders = _emptyMode switch
        {
            EmptyListMode.History => LoadRecentFolderHistory(),
            EmptyListMode.Favorites => LoadFavoriteFolders(),
            _ => _openedFolders,
        };

        foreach (var folder in folders)
        {
            var name = Path.GetFileName(folder.TrimEnd('\\'));
            if (string.IsNullOrEmpty(name))
            {
                name = folder;
            }

            var result = new SearchResult { Name = name, Path = folder, IsDir = true };
            var item = new ResultItem(result, string.Empty);
            item.RequestIcon(DispatcherQueue, 48);
            _results.Add(item);
        }

        // In the open-folders view the hook puts the folder the user most recently browsed outside this
        // dialog first -- the same destination Quick Switch jumps to. Label it as a suggestion and show
        // its shortcut on the right, matching the suggestion cue Listary uses.
        if (_emptyMode == EmptyListMode.OpenFolders && _results.Count > 0
            && !string.IsNullOrWhiteSpace(_suggestedFolder)
            && string.Equals(_results[0].Path.TrimEnd('\\'), _suggestedFolder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            _results[0].SetSubtitleOverride("最近浏览");
            _results[0].ShortcutText = string.IsNullOrWhiteSpace(_quickSwitchHotkey) ? "Ctrl+G" : _quickSwitchHotkey;
        }

        ResultList.SelectedIndex = _results.Count > 0 ? 0 : -1;
        UpdateResultsVisibility();
    }

    // Recently opened folders, most-recent first, excluding the dialog's own current folder. Files are
    // left out: picking a row navigates the dialog to a folder, so only folder targets are useful.
    private List<string> LoadRecentFolderHistory()
    {
        var folders = new List<string>();
        try
        {
            foreach (var entry in Sox.Core.SearchHistoryStore.GetEntries())
            {
                if (entry.Kind != Sox.PluginSdk.Services.HistoryEntryKind.Folder
                    || string.IsNullOrWhiteSpace(entry.Path))
                {
                    continue;
                }

                if (string.Equals(entry.Path.TrimEnd('\\'), _folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!folders.Contains(entry.Path, StringComparer.OrdinalIgnoreCase))
                {
                    folders.Add(entry.Path);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Inline: loading recent folders failed", ex);
        }

        return folders;
    }

    private List<string> LoadFavoriteFolders()
    {
        try
        {
            return Sox.Core.UserSettings.Load().Favorites
                .Where(f => !string.IsNullOrWhiteSpace(f.Path))
                .Select(f => f.Path)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            Log.Error("Inline: loading favorites failed", ex);
            return [];
        }
    }

    // With no rows (no opened folder to jump to) the panel is just the search box: collapse the divider
    // and the list so no empty band is left behind.
    private void UpdateResultsVisibility()
    {
        var hasResults = _results.Count > 0;
        ResultsDivider.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
        ResultList.Visibility = hasResults ? Visibility.Visible : Visibility.Collapsed;
    }

    // Reorders the root StackPanel so the results sit either below the search box (normal) or above it
    // (when the dialog is near the bottom of the screen). The divider always stays between the two.
    private void SetListAbove(bool listAbove)
    {
        var want = listAbove
            ? new UIElement[] { ResultList, ResultsDivider, SearchRow }
            : new UIElement[] { SearchRow, ResultsDivider, ResultList };

        for (var i = 0; i < want.Length; i++)
        {
            var child = want[i];
            var current = RootContent.Children.IndexOf(child);
            if (current != i)
            {
                RootContent.Children.RemoveAt(current);
                RootContent.Children.Insert(i, child);
            }
        }
    }

    // The star shows the pinned favorites in the empty-query list; clicking it again returns to the
    // open-folder list. Pinning/removing the dialog's current folder lives in the tools menu.
    private void FavoriteButton_Click(object sender, RoutedEventArgs e)
    {
        _emptyMode = _emptyMode == EmptyListMode.Favorites ? EmptyListMode.OpenFolders : EmptyListMode.Favorites;
        UpdateToggleGlyphs();

        // Only re-render when the box is empty; a live query keeps showing its search results.
        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            ShowOpenedFolders();
            Reposition();
        }
    }

    // Toggle the empty-query list between the open Explorer folders and the recently opened folders.
    private void HistoryButton_Click(object sender, RoutedEventArgs e)
    {
        _emptyMode = _emptyMode == EmptyListMode.History ? EmptyListMode.OpenFolders : EmptyListMode.History;
        UpdateToggleGlyphs();

        if (string.IsNullOrEmpty(SearchBox.Text))
        {
            ShowOpenedFolders();
            Reposition();
        }
    }

    private void UpdateToggleGlyphs()
    {
        FavoriteGlyph.Foreground = GlyphBrush(_emptyMode == EmptyListMode.Favorites);
        HistoryGlyph.Foreground = GlyphBrush(_emptyMode == EmptyListMode.History);
        ToggleFavoriteMenuItem.Text = IsCurrentFolderFavorite() ? "取消收藏当前文件夹" : "收藏当前文件夹";
    }

    private static Microsoft.UI.Xaml.Media.Brush GlyphBrush(bool active) =>
        (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
            active ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush"];

    private bool IsCurrentFolderFavorite()
    {
        if (string.IsNullOrWhiteSpace(_folder))
        {
            return false;
        }

        try
        {
            var normalized = _folder.TrimEnd('\\');
            return Sox.Core.UserSettings.Load().Favorites.Any(f =>
                string.Equals(f.Path.TrimEnd('\\'), normalized, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return false;
        }
    }

    // Pin or unpin the dialog's CURRENT folder to Favorites.
    private void ToggleFavoriteCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_folder))
        {
            return;
        }

        try
        {
            var settings = Sox.Core.UserSettings.Load();
            var normalized = _folder.TrimEnd('\\');
            var existing = settings.Favorites.FirstOrDefault(f =>
                string.Equals(f.Path.TrimEnd('\\'), normalized, StringComparison.OrdinalIgnoreCase));

            if (existing is not null)
            {
                settings.Favorites.Remove(existing);
            }
            else
            {
                var name = Path.GetFileName(normalized);
                settings.Favorites.Add(new Sox.Core.FavoriteItemSetting
                {
                    Name = string.IsNullOrEmpty(name) ? normalized : name,
                    Path = _folder,
                });
            }

            settings.Save();
            UpdateToggleGlyphs();

            // If the favorites list is on screen, reflect the change immediately.
            if (_emptyMode == EmptyListMode.Favorites && string.IsNullOrEmpty(SearchBox.Text))
            {
                ShowOpenedFolders();
                Reposition();
            }
        }
        catch (Exception ex)
        {
            Log.Error("Inline: toggling favorite failed", ex);
        }
    }

    private void OpenCurrentFolder_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_folder))
        {
            Sox.PluginSdk.Helpers.ShellOpenHelper.TryOpenFolder(_folder);
        }
    }

    private void CopyCurrentPath_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_folder))
        {
            return;
        }

        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
        package.SetText(_folder);
        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
    }

    public void HidePanel()
    {
        if (!_shown)
        {
            return;
        }

        _searchCts?.Cancel();
        _hookIpc.SendMessage(new IpcMessage { Id = IpcMessageId.SetInlineWindowOnScreen, BoolVal = false });
        this.Hide();

        // Drop the owner relationship: the panel is reused across dialogs, and leaving it owned by a
        // dialog that has since closed would make Windows destroy or mis-stack it.
        var selfHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Interop.NativeMethods.SetWindowLongPtr(selfHwnd, Interop.NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);

        // The window object is kept for reuse, but the next dialog activation must be treated as a fresh
        // show (reset the box, re-focus) -- otherwise the sameDialog guard below would swallow it and the
        // panel would never come back after the user switched away and returned.
        _shown = false;
        _dialogHwnd = IntPtr.Zero;
        // Force the next show to issue a real SetWindowPos even if it lands on the same geometry.
        _lastPosition = null;
    }

    public void FocusBox()
    {
        if (!_shown)
        {
            return;
        }

        Activate();
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    // Dock under the dialog's bottom edge, matching its width and horizontal position, clamped to the
    // monitor's work area. The dialog rect is in physical pixels, so the DIP size is scaled to match.
    private void Reposition()
    {
        if (_dialogHwnd == IntPtr.Zero || !NativeMethods.IsWindow(_dialogHwnd))
        {
            return;
        }

        if (!NativeMethods.GetWindowRect(_dialogHwnd, out var rect))
        {
            return;
        }

        // GetWindowRect includes the invisible resize/shadow border, so docking at its bottom leaves a
        // visible gap above the panel. DWM's extended frame bounds are the dialog's actual visible edge;
        // fall back to the window rect if DWM has nothing to say.
        if (NativeMethods.DwmGetWindowAttributeRect(
                _dialogHwnd,
                NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var frame,
                System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.RECT>()) == 0)
        {
            rect = frame;
        }

        var dpi = NativeMethods.GetDpiForWindow(_dialogHwnd);
        var scale = dpi <= 0 ? 1.0 : dpi / 96.0;

        // Window IS the card, with no shadow margin: the panel sits on top of the file dialog, and a
        // transparent margin around the card would still hit-test, swallowing clicks on the dialog's own
        // edge controls. The card is narrower than the dialog (Listary's panel is a compact strip, not a
        // full-width bar) and centred under it, flush with its bottom edge.
        var dialogWidthPx = rect.Right - rect.Left;
        var widthPx = (int)Math.Round(dialogWidthPx * 0.55);
        if (widthPx < 320)
        {
            widthPx = 320;
        }

        if (widthPx > dialogWidthPx)
        {
            widthPx = dialogWidthPx;
        }

        var heightPx = EstimateHeightPx(scale);
        var x = rect.Left + (dialogWidthPx - widthPx) / 2;
        var y = rect.Bottom;

        var monitor = NativeMethods.MonitorFromWindow(_dialogHwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (monitor != IntPtr.Zero && NativeMethods.GetMonitorInfo(monitor, ref info))
        {
            var work = info.rcWork;

            // Keep the SEARCH ROW anchored just under the dialog and let the results grow away from it.
            // When the panel does not fit below the dialog, flip the list ABOVE the box instead of
            // sliding the whole panel up -- moving the panel is what used to drag the input box into the
            // middle of the dialog. Flipped, the box still sits flush with the dialog's bottom edge.
            var fitsBelow = y + heightPx <= work.Bottom;
            SetListAbove(!fitsBelow);
            if (!fitsBelow)
            {
                y = rect.Bottom - heightPx;
            }

            if (y < work.Top)
            {
                y = work.Top;
            }

            if (x + widthPx > work.Right)
            {
                x = work.Right - widthPx;
            }

            if (x < work.Left)
            {
                x = work.Left;
            }
        }
        else
        {
            SetListAbove(false);
        }

        // Position with raw physical pixels via SetWindowPos rather than MoveAndResize: MoveAndResize
        // takes DIPs and multiplies by this window's CURRENT DPI, which is still the old monitor's until
        // the move completes. When the dialog and this panel sit on monitors with different scaling, that
        // stale factor made the size and offset wrong. Physical pixels computed from the DIALOG's DPI are
        // correct on the target monitor; WinUI re-scales the content once the window lands there.
        //
        // Skip the call when nothing actually changed. A jump rebuilds the list and the hook reports the
        // dialog moving several times in a row, so Reposition runs repeatedly with the same geometry;
        // issuing SetWindowPos each time made the panel visibly flicker. Only a real change moves it.
        var target = (x, y, widthPx, heightPx);
        if (target == _lastPosition)
        {
            return;
        }

        _lastPosition = target;

        var selfHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        NativeMethods.SetWindowPos(
            selfHwnd,
            IntPtr.Zero,
            x,
            y,
            widthPx,
            heightPx,
            NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    private (int X, int Y, int W, int H)? _lastPosition;

    private int EstimateHeightPx(double scale)
    {
        // Card border top+bottom.
        const int cardBorder = 2;
        // Search row only; with no rows the panel is just the search box, so the divider and list padding
        // must not be counted or they leave a blank band under the box.
        var dip = 34 + cardBorder;
        if (_results.Count > 0)
        {
            // The list is capped at MaxVisibleRows tall and scrolls beyond that, so the panel never grows
            // taller than seven rows however many results came back.
            var rows = Math.Min(_results.Count, MaxVisibleRows);
            // Divider (1) + list padding (2,3 => 6).
            dip += 1 + 6 + rows * RowHeightDip;
        }

        return (int)Math.Round(dip * scale);
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged)
        {
            return;
        }

        _debounce.Stop();
        _debounce.Start();
    }

    private void SearchBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Down:
                MoveSelection(1);
                e.Handled = true;
                break;
            case VirtualKey.Up:
                MoveSelection(-1);
                e.Handled = true;
                break;
            case VirtualKey.Enter:
                if (ResultList.SelectedItem is ResultItem selected)
                {
                    Navigate(selected);
                }
                e.Handled = true;
                break;
            case VirtualKey.Escape:
                HidePanel();
                e.Handled = true;
                break;
        }
    }

    private void MoveSelection(int delta)
    {
        if (_results.Count == 0)
        {
            return;
        }

        var index = ResultList.SelectedIndex;
        index = Math.Clamp(index < 0 ? 0 : index + delta, 0, _results.Count - 1);
        ResultList.SelectedIndex = index;

        // Setting SelectedIndex does not bring the row on screen: past MaxVisibleRows the list scrolls
        // internally (VerticalScrollMode is Enabled here, unlike the spotlight's self-managed window), so
        // keyboard navigation down past the visible page left the selection moving off the bottom with
        // the view stuck at the top. ScrollIntoView follows it, and works under virtualization where
        // ContainerFromIndex would return null for a not-yet-realized row.
        ResultList.ScrollIntoView(_results[index]);
    }

    private async Task RunSearchAsync()
    {
        var query = SearchBox.Text.Trim();
        _searchCts?.Cancel();
        _searchCts?.Dispose();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;
        var generation = token;

        // Same lifecycle as the spotlight: the cache dedupes the repeated throttled snapshots of ONE
        // search, then is cleared for the next query so each row's highlight uses the current term.
        _resultCache.Clear();

        if (string.IsNullOrEmpty(query))
        {
            // Empty query: back to the open-folder list.
            ShowOpenedFolders();
            Reposition();
            return;
        }

        try
        {
            // Run the search off the UI thread, exactly like the spotlight: SearchStreamingAsync reads
            // settings and the history store synchronously before its first await, and on the UI thread
            // those disk reads blocked every keystroke. The callback marshals back via the dispatcher.
            await Task.Run(() => _searchHost.SearchStreamingAsync(
                query,
                list => DispatcherQueue.TryEnqueue(() => ApplyResults(query, list, generation)),
                maxResults: MaxResults,
                throttleMs: 25));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.Error("Inline search failed", ex);
        }
    }

    private void ApplyResults(string query, IReadOnlyList<SearchResult> list, CancellationToken generation)
    {
        // A superseded search can still deliver a snapshot after the next one started (the throttle flush
        // is queued on the dispatcher). Comparing the text alone misses the A -> B -> A case, so also drop
        // anything whose token has already been cancelled.
        if (generation.IsCancellationRequested
            || !string.Equals(query, SearchBox.Text.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        _results.Clear();
        foreach (var result in list.Take(MaxResults))
        {
            // Reuse the item across keystrokes (same cache pattern as the spotlight): a fresh ResultItem
            // per update re-requested every row's shell icon through COM on each keystroke, which is what
            // made the panel feel far slower than the spotlight.
            if (!_resultCache.TryGetValue(result.Path, out var item))
            {
                item = new ResultItem(result, query);
                _resultCache[result.Path] = item;
            }

            item.RequestIcon(DispatcherQueue, 48);
            _results.Add(item);
        }

        if (_results.Count > 0 && ResultList.SelectedIndex < 0)
        {
            ResultList.SelectedIndex = 0;
        }

        UpdateResultsVisibility();

        Reposition();
    }

    private void ResultList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is ResultItem item)
        {
            Navigate(item);
        }
    }

    // Same drag-out-to-Explorer support as the spotlight (shared helper -- see ResultDragDrop).
    private void ResultList_DragItemsStarting(object sender, DragItemsStartingEventArgs e) =>
        ResultDragDrop.OnDragItemsStarting(e);

    private void Navigate(ResultItem item)
    {
        var target = item.IsDir ? item.Path : Path.GetDirectoryName(item.Path);
        if (string.IsNullOrEmpty(target) || _dialogHwnd == IntPtr.Zero)
        {
            return;
        }

        // Read the query on the UI thread, before the hand-off below: the history write at the end runs on
        // a pool thread, and touching SearchBox.Text from there throws (a XAML object marshalled to another
        // thread), which was silently dropping every inline jump from the history.
        var searchText = SearchBox.Text;

        // Hand the keyboard back to the dialog before the hook navigates it. The hook is an ELEVATED
        // process, so its own SetForegroundWindow is refused unless this (foreground) process grants it
        // first -- without the grant the adapter writes the path into the dialog's name box but the
        // committing Enter lands while the dialog is not the real foreground window, so the path just sits
        // there and the user has to click the dialog (repeatedly) until it happens to activate. The grant
        // plus RestoreDialogFocus (caret back into the dialog's own field) is the same two-step hand-off
        // Lertaro's inline navigator uses. See InlineSearchWindow/Helpers/InlineSearchNavigator.
        if (_hookIpc.ServiceProcessId != 0)
        {
            Interop.NativeMethods.AllowSetForegroundWindow(_hookIpc.ServiceProcessId);
        }
        Interop.ForegroundHelper.ForceForeground(_dialogHwnd);
        _hookIpc.SendMessage(new IpcMessage
        {
            Id = IpcMessageId.RestoreDialogFocus,
            Hwnd = _dialogHwnd.ToInt64(),
        });

        _hookIpc.SendMessage(new IpcMessage
        {
            Id = IpcMessageId.NavigateDialog,
            Hwnd = _dialogHwnd.ToInt64(),
            StringVal1 = target,
        });

        Task.Run(() => Sox.Core.SearchHistoryStore.Record(
            searchText,
            item.Path,
            item.IsDir ? Sox.PluginSdk.Services.HistoryEntryKind.Folder : Sox.PluginSdk.Services.HistoryEntryKind.File));

        // Keep the panel on screen and reset it to the empty-query state instead of hiding it. Hiding
        // here made the dialog's resulting PathCaptured re-show it a moment later, which read as a
        // flicker on every jump. The hook's re-report of the same dialog refreshes the list in place.
        _searchCts?.Cancel();
        _suppressTextChanged = true;
        SearchBox.Text = string.Empty;
        _suppressTextChanged = false;
        _emptyMode = EmptyListMode.OpenFolders;
        UpdateToggleGlyphs();
        ShowOpenedFolders();
        Reposition();
    }
}
