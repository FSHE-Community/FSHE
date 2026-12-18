using System.Buffers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using FSHE.Models;
using FSHE.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.VisualBasic.FileIO;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace FSHE.Views;

/// <summary>
/// 文件列表页面：复选框多选项、三种视图、排序、文件操作（新建/复制/剪切/粘贴/重命名/回收站删除）。
/// </summary>
public sealed partial class FileExplorerPage : Page
{
    public ObservableCollection<FileSystemItem> Items { get; } = new();

    public event EventHandler<string>? NavigationRequested;
    public event EventHandler<int>? CountChanged;

    /// <summary>排序变化：key = Name/Date/Type/Size。</summary>
    public event EventHandler<(string Key, bool Ascending)>? SortChanged;

    /// <summary>视图变化：名称 = 详细信息/列表/大图标。</summary>
    public event EventHandler<string>? ViewChanged;

    /// <summary>预览目标变化（复选框勾选或点击项目）；null 表示无选中。</summary>
    public event EventHandler<FileSystemItem?>? PreviewItemChanged;

    /// <summary>请求在新标签页中打开（文件夹右键菜单）。</summary>
    public event EventHandler<string>? NewTabRequested;

    /// <summary>请求返回上级目录（Backspace / 双击空白）。</summary>
    public event EventHandler? GoUpRequested;

    /// <summary>当前目录的项目总数（供宿主在订阅事件前主动读取）。</summary>
    public int CurrentCount => _allItems.Count;

    /// <summary>当前可见项目的总大小（文件夹不计入），供底部状态栏显示。</summary>
    public string TotalSizeDisplay
    {
        get
        {
            long total = 0;
            foreach (var item in Items)
            {
                if (!item.IsDirectory) total += FileSize(item.FullPath);
            }
            return total > 0 ? FileSystemItem.FormatBytes(total) : string.Empty;
        }
    }

    /// <summary>当前视图的中文名称（与菜单文本一致）。</summary>
    public string CurrentViewName => _mode switch
    {
        ViewMode.List => "列表",
        ViewMode.Tiles => "大图标",
        _ => "详细信息",
    };

    private static List<string>? _clipboardPaths;
    private static bool _clipboardIsCut;
    private readonly SemaphoreSlim _pasteGate = new(1, 1);

    private readonly List<FileSystemItem> _allItems = new();
    private string _currentPath = string.Empty;
    private string _sortKey = "Name";
    private bool _sortAscending = true;
    private ViewMode _mode = ViewMode.Details;
    private readonly HashSet<string> _folderSizeRequested = new();
    private string _searchQuery = string.Empty;
    private string? _tagFilter;
    private bool _isRecycleBin;

    // 框选（左键在空白处拖拽出蓝色选框）
    private const double MarqueeDragThreshold = 4;
    private bool _marqueeArmed;
    private bool _marqueeDragging;
    private bool _marqueeAdditive;
    private bool _marqueeLogged;
    private uint _marqueePointerId;
    private Point _marqueeOrigin;
    private Point _marqueePointer;
    private Rect _marqueeBounds;
    private ScrollViewer? _marqueeScrollViewer;
    private DispatcherTimer? _marqueeScrollTimer;

    private enum ViewMode { Details, List, Tiles }

    public FileExplorerPage()
    {
        InitializeComponent();
        DetailsList.ItemsSource = Items;
        SimpleList.ItemsSource = Items;
        ItemsGrid.ItemsSource = Items;
        SetView(ViewMode.Details);

        // ListView / GridView 会把指针事件标记为已处理，必须用 handledEventsToo 才能收到
        ContentHost.AddHandler(PointerPressedEvent, new PointerEventHandler(ContentHost_PointerPressed), true);
        ContentHost.AddHandler(PointerMovedEvent, new PointerEventHandler(ContentHost_PointerMoved), true);
        ContentHost.AddHandler(PointerReleasedEvent, new PointerEventHandler(ContentHost_PointerReleased), true);
        ContentHost.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(ContentHost_PointerCaptureLost), true);
        ContentHost.AddHandler(DoubleTappedEvent, new DoubleTappedEventHandler(ContentHost_DoubleTapped), true);

        DetailsList.RightTapped += ItemList_RightTapped;
        SimpleList.RightTapped += ItemList_RightTapped;
        ItemsGrid.RightTapped += ItemList_RightTapped;
        RegisterListAccelerators();
    }

    /// <summary>把常用快捷键限定在文件列表区域内，避免与地址栏/搜索框冲突。</summary>
    private void RegisterListAccelerators()
    {
        AddListAccelerator(VirtualKey.A, SelectAllVisible);
        AddListAccelerator(VirtualKey.C, CopySelected);
        AddListAccelerator(VirtualKey.X, CutSelected);
        AddListAccelerator(VirtualKey.V, () => _ = PasteAsync());
    }

    private void AddListAccelerator(VirtualKey key, Action action)
    {
        var accelerator = new KeyboardAccelerator { Key = key, Modifiers = VirtualKeyModifiers.Control };
        accelerator.Invoked += (_, e) =>
        {
            action();
            e.Handled = true;
        };
        ContentHost.KeyboardAccelerators.Add(accelerator);
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        if (e.Parameter is string path)
        {
            _currentPath = path;
            LoadDirectory(path);
        }
    }

    // ================== 加载 ==================

    private void LoadNetworkView()
    {
        // 1. 本地盘 (C/D/E...)
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (!drive.IsReady) continue;
                var label = string.IsNullOrEmpty(drive.VolumeLabel) ? drive.Name.TrimEnd('\\') : drive.VolumeLabel;
                Items.Add(new FileSystemItem
                {
                    Name = label,
                    FullPath = drive.Name,
                    IsDirectory = true,
                    DateModified = "",
                    SizeDisplay = drive.TotalSize > 0 ? FileSystemItem.FormatBytes(drive.TotalSize) : "",
                    TypeDisplay = drive.DriveType switch
                    {
                        DriveType.Fixed => "本地磁盘",
                        DriveType.Removable => "可移动磁盘",
                        DriveType.CDRom => "光盘",
                        DriveType.Network => "网络映射盘",
                        _ => "驱动器",
                    },
                    IconSource = ShellIconHelper.GetFolderIcon(),
                });
            }
        }
        catch { }

        // 2. 已连接网卡
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                var ip = ni.GetIPProperties().UnicastAddresses.FirstOrDefault()?.Address.ToString() ?? "";
                Items.Add(new FileSystemItem
                {
                    Name = ni.Name,
                    FullPath = $"::NIC::{ni.Id}",
                    IsDirectory = false,
                    DateModified = "",
                    SizeDisplay = ip,
                    TypeDisplay = ni.NetworkInterfaceType.ToString(),
                    IconSource = ShellIconHelper.GetFolderIcon(),
                });
            }
        }
        catch { }

        _allItems.AddRange(Items);
        CountChanged?.Invoke(this, Items.Count);
        _currentPath = "::NETWORK";
        FocusActiveView();
    }

    private int _loadVersion;

    private async void LoadRecycleBin()
    {
        var version = _loadVersion;
        // 回收站可能有上千条目，COM 枚举放后台线程，避免阻塞 UI
        var entries = await Task.Run(RecycleBinHelper.Enumerate);
        if (version != _loadVersion) return; // 加载期间已导航到别处

        foreach (var entry in entries)
        {
            try
            {
                var item = FileSystemItem.FromRecycleEntry(entry);
                item.PropertyChanged += Item_PropertyChanged;
                _allItems.Add(item);
            }
            catch { /* 跳过无法转换的条目 */ }
        }

        ApplySort();
        foreach (var item in _allItems) Items.Add(item);

        SelectAllBox.IsChecked = false;
        UpdateEmptyState(string.Empty);
        RaiseCount();
        _currentPath = "::RECYCLE";
        PreviewItemChanged?.Invoke(this, null);
        FocusActiveView();
    }

    private void LoadDirectory(string path)
    {
        _loadVersion++;
        Items.Clear();
        _allItems.Clear();
        _folderSizeRequested.Clear();
        _searchQuery = string.Empty;
        _tagFilter = null;
        _isRecycleBin = path == "::RECYCLE";
        RecycleToolBar.Visibility = _isRecycleBin ? Visibility.Visible : Visibility.Collapsed;
        DateHeaderText.Text = _isRecycleBin ? "删除日期" : "修改日期";
        EmptyStateTitle.Text = _isRecycleBin ? "回收站是空的" : "此文件夹是空的";

        // 虚拟路径：::NETWORK → 渲染已连接网络 + 映射盘 + 本地盘符
        if (path == "::NETWORK") { LoadNetworkView(); return; }
        // 虚拟路径：::RECYCLE → Shell 回收站内容
        if (path == "::RECYCLE") { LoadRecycleBin(); return; }

        try
        {
            foreach (var dir in Directory.GetDirectories(path))
            {
                try
                {
                    if (!AppSettings.ShowHiddenItems && IsHidden(dir)) continue;
                    var item = FileSystemItem.FromDirectory(dir);
                    item.FileTag = TagStore.Get(item.FullPath);
                    item.PropertyChanged += Item_PropertyChanged;
                    _allItems.Add(item);
                }
                catch { /* 无权限 */ }
            }
            foreach (var file in Directory.GetFiles(path))
            {
                try
                {
                    if (!AppSettings.ShowHiddenItems && IsHidden(file)) continue;
                    var item = FileSystemItem.FromFile(file);
                    item.FileTag = TagStore.Get(item.FullPath);
                    item.PropertyChanged += Item_PropertyChanged;
                    _allItems.Add(item);
                }
                catch { /* 无权限 */ }
            }

            ApplySort();
            foreach (var item in _allItems) Items.Add(item);
        }
        catch { /* 目录无法访问时保持空列表 */ }

        SelectAllBox.IsChecked = false;
        UpdateEmptyState(string.Empty);
        RaiseCount();
        PreviewItemChanged?.Invoke(this, null);
        FocusActiveView();
    }

    /// <summary>导航完成后把键盘焦点交给当前视图，保证 Enter/Backspace 等快捷键可用。</summary>
    private void FocusActiveView()
    {
        Control view = _mode switch
        {
            ViewMode.List => SimpleList,
            ViewMode.Tiles => ItemsGrid,
            _ => DetailsList,
        };
        if (view.Visibility == Visibility.Visible)
            view.Focus(FocusState.Programmatic);
    }

    private static bool IsHidden(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.Hidden) != 0; }
        catch { return false; }
    }

    private void Item_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FileSystemItem.IsSelected))
            PreviewItemChanged?.Invoke(this, GetSelected().FirstOrDefault());
    }

    public void Refresh() => LoadDirectory(_currentPath);

    private void RaiseCount() => CountChanged?.Invoke(this, _allItems.Count);

    public void ApplySearch(string query)
    {
        _searchQuery = query ?? string.Empty;
        ReapplyFilter();
    }

    /// <summary>按标签过滤当前列表（null/空 = 显示全部）；与搜索条件叠加。</summary>
    public void ApplyTagFilter(string? tag)
    {
        _tagFilter = string.IsNullOrWhiteSpace(tag) ? null : tag;
        ReapplyFilter();
    }

    private void ReapplyFilter()
    {
        Items.Clear();
        foreach (var item in _allItems)
        {
            if (_tagFilter != null && item.FileTag != _tagFilter)
            {
                if (item.IsSelected) item.IsSelected = false;
                continue;
            }
            if (!string.IsNullOrWhiteSpace(_searchQuery) &&
                !item.Name.Contains(_searchQuery, StringComparison.OrdinalIgnoreCase))
            {
                if (item.IsSelected) item.IsSelected = false;
                continue;
            }
            Items.Add(item);
        }
        UpdateEmptyState(_searchQuery);
        CountChanged?.Invoke(this, Items.Count);
        PreviewItemChanged?.Invoke(this, GetSelected().FirstOrDefault());
    }

    private void UpdateEmptyState(string query)
    {
        EmptyState.Visibility = Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyStateHint.Text = string.IsNullOrWhiteSpace(query) ? string.Empty : "没有与搜索匹配的项目";
    }

    // ================== 排序 / 视图 ==================

    public void SetSort(string key, bool ascending)
    {
        _sortKey = key;
        _sortAscending = ascending;
        ApplySort();
        ReapplyFilter();
        UpdateSortHeaders();
        SortChanged?.Invoke(this, (key, ascending));
    }

    /// <summary>表头点击：同列再次点击切换升降序，新列默认升序。</summary>
    private void SortHeader_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string key }) return;
        SetSort(key, key == _sortKey ? !_sortAscending : true);
    }

    private void UpdateSortHeaders()
    {
        TextBlock glyph = _sortKey switch
        {
            "Date" => DateSortGlyph,
            "Type" => TypeSortGlyph,
            "Size" => SizeSortGlyph,
            _ => NameSortGlyph,
        };
        foreach (var g in new[] { NameSortGlyph, DateSortGlyph, TypeSortGlyph, SizeSortGlyph })
            g.Visibility = Visibility.Collapsed;
        glyph.Text = _sortAscending ? "\u25B2" : "\u25BC";
        glyph.Visibility = Visibility.Visible;
    }

    private void ApplySort()
    {
        var dir = _sortAscending ? 1 : -1;
        _allItems.Sort((a, b) =>
        {
            if (a.IsDirectory != b.IsDirectory) return a.IsDirectory ? -1 : 1;

            int c;
            switch (_sortKey)
            {
                case "Date":
                    c = LastWriteTime(a.FullPath).CompareTo(LastWriteTime(b.FullPath));
                    break;
                case "Type":
                    c = string.Compare(a.TypeDisplay, b.TypeDisplay, StringComparison.OrdinalIgnoreCase);
                    break;
                case "Size":
                    c = FileSize(a.FullPath).CompareTo(FileSize(b.FullPath));
                    break;
                default:
                    c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
                    break;
            }
            return c * dir;
        });
    }

    private static DateTime LastWriteTime(string path)
    {
        try
        {
            return Directory.Exists(path) ? new DirectoryInfo(path).LastWriteTime : new FileInfo(path).LastWriteTime;
        }
        catch { return default; }
    }

    private static long FileSize(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch { return 0; }
    }

    public void SetView(string displayName)
    {
        var mode = displayName switch
        {
            "列表" => ViewMode.List,
            "大图标" => ViewMode.Tiles,
            _ => ViewMode.Details,
        };
        SetView(mode);
    }

    /// <summary>详细信息 → 列表 → 大图标 → 详细信息 循环切换。</summary>
    public void CycleView()
    {
        var next = _mode switch
        {
            ViewMode.Details => ViewMode.List,
            ViewMode.List => ViewMode.Tiles,
            _ => ViewMode.Details,
        };
        SetView(next);
    }

    private void SetView(ViewMode mode)
    {
        _mode = mode;
        DetailsList.Visibility = mode == ViewMode.Details ? Visibility.Visible : Visibility.Collapsed;
        SimpleList.Visibility = mode == ViewMode.List ? Visibility.Visible : Visibility.Collapsed;
        ItemsGrid.Visibility = mode == ViewMode.Tiles ? Visibility.Visible : Visibility.Collapsed;
        ViewChanged?.Invoke(this, CurrentViewName);
    }

    // ================== 标签 ==================

    /// <summary>给所有勾选项目打标签（tag 为 null/空 = 清除），并立即持久化。</summary>
    public void SetTagForSelected(string? tag)
    {
        if (_isRecycleBin) return;
        var selected = GetSelected();
        if (selected.Count == 0) return;
        foreach (var item in selected)
        {
            TagStore.Set(item.FullPath, tag);
            item.FileTag = string.IsNullOrWhiteSpace(tag) ? string.Empty : tag;
        }
        TagStore.Save();
    }

    /// <summary>点击文件夹大小列的 "View size"：后台递归计算并回填大小。</summary>
    private async void FolderSize_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not HyperlinkButton { DataContext: FileSystemItem item } || !item.IsDirectory) return;
        if (!_folderSizeRequested.Add(item.FullPath)) return;
        item.SizeDisplay = "…";
        try
        {
            var result = await Task.Run(() => FileSystemItem.CalcFolderSize(item.FullPath));
            item.SizeDisplay = FileSystemItem.FormatBytes(result.Size);
        }
        catch
        {
            item.SizeDisplay = "View size";
            _folderSizeRequested.Remove(item.FullPath);
        }
    }

    // ================== 选中 / 打开 ==================

    public List<FileSystemItem> GetSelected() => _allItems.Where(i => i.IsSelected).ToList();

    private void SelectAllBox_Changed(object sender, RoutedEventArgs e)
    {
        var check = SelectAllBox.IsChecked == true;
        CurrentList.SelectedItems.Clear();
        foreach (var item in Items)
        {
            item.IsSelected = check;
            if (check) CurrentList.SelectedItems.Add(item);
        }
    }

    /// <summary>全选当前可见（已过滤）的项目，不会选中被搜索/标签过滤掉的项目。</summary>
    public void SelectAllVisible()
    {
        SelectAllBox.IsChecked = true;
        SelectAllBox_Changed(SelectAllBox, new RoutedEventArgs());
    }

    // === 交互：单击选中，双击打开 ===

    private void ItemList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is ListView lv)
        {
            foreach (var old in e.RemovedItems.OfType<FileSystemItem>()) old.IsSelected = false;
            foreach (var added in e.AddedItems.OfType<FileSystemItem>()) added.IsSelected = true;
            if (lv.SelectedItem is FileSystemItem sel) PreviewItemChanged?.Invoke(this, sel);
            else PreviewItemChanged?.Invoke(this, null);
        }
        else if (sender is GridView gv)
        {
            foreach (var old in e.RemovedItems.OfType<FileSystemItem>()) old.IsSelected = false;
            foreach (var added in e.AddedItems.OfType<FileSystemItem>()) added.IsSelected = true;
            if (gv.SelectedItem is FileSystemItem sel) PreviewItemChanged?.Invoke(this, sel);
            else PreviewItemChanged?.Invoke(this, null);
        }
    }

    // ================== 右键菜单 ==================

    private void ItemList_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not ListViewBase list) return;
        var item = FindItem(e.OriginalSource);

        if (item == null)
        {
            ShowBackgroundMenu(list, e.GetPosition(list));
            e.Handled = true;
            return;
        }

        if (!item.IsSelected)
        {
            list.SelectedItems.Clear();
            foreach (var i in _allItems) i.IsSelected = false;
            item.IsSelected = true;
            list.SelectedItems.Add(item);
        }

        PreviewItemChanged?.Invoke(this, item);
        ShowItemMenu(list, item, e.GetPosition(list));
        e.Handled = true;
    }

    private bool CanModifyFiles => !_isRecycleBin && !_currentPath.StartsWith("::", StringComparison.Ordinal);

    private void ShowItemMenu(FrameworkElement target, FileSystemItem item, Point position)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(CreateMenuItem("打开", "\uE8E5", () => OpenItem(item)));

        if (item.IsDirectory && CanModifyFiles)
            menu.Items.Add(CreateMenuItem("在新标签页中打开", "\uE8A7", () => NewTabRequested?.Invoke(this, item.FullPath)));

        if (!item.IsDirectory && CanModifyFiles)
            menu.Items.Add(CreateMenuItem("打开方式…", "\uE8E5", () => OpenWith(item.FullPath)));

        menu.Items.Add(new MenuFlyoutSeparator());

        if (CanModifyFiles)
        {
            menu.Items.Add(CreateMenuItem("复制", "\uE8C8", CopySelected));
            menu.Items.Add(CreateMenuItem("剪切", "\uE8C6", CutSelected));
            menu.Items.Add(CreateMenuItem("粘贴", "\uE77F", () => _ = PasteAsync()));
            menu.Items.Add(new MenuFlyoutSeparator());
            menu.Items.Add(CreateMenuItem("重命名", "\uE8AC", () => _ = RenameSelectedAsync()));
        }

        menu.Items.Add(CreateMenuItem("删除", "\uE74D", () => _ = DeleteSelectedAsync()));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(CreateMenuItem("复制路径", "\uE71B", CopySelectedPaths));

        if (CanModifyFiles)
            menu.Items.Add(BuildTagMenu());

        menu.Items.Add(CreateMenuItem("属性", "\uE946", () => _ = ShowPropertiesAsync(item)));
        menu.ShowAt(target, position);
    }

    private void ShowBackgroundMenu(FrameworkElement target, Point position)
    {
        var menu = new MenuFlyout();

        if (CanModifyFiles)
        {
            menu.Items.Add(CreateMenuItem("新建文件夹", "\uE8F4", () => _ = NewFolderAsync()));
            menu.Items.Add(CreateMenuItem("新建文本文档", "\uE8A5", () => _ = NewFileAsync()));
            menu.Items.Add(CreateMenuItem("粘贴", "\uE77F", () => _ = PasteAsync()));
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(CreateMenuItem("全选", "\uE8B3", SelectAllVisible));
        menu.Items.Add(CreateMenuItem("刷新", "\uE72C", Refresh));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(CreateMenuItem("属性", "\uE946", () => _ = ShowPropertiesAsync(_currentPath)));
        menu.ShowAt(target, position);
    }

    private static MenuFlyoutItem CreateMenuItem(string text, string glyph, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        item.Click += (_, __) => action();
        return item;
    }

    private MenuFlyoutSubItem BuildTagMenu()
    {
        var sub = new MenuFlyoutSubItem { Text = "标签", Icon = new FontIcon { Glyph = "\uE8EC" } };
        foreach (var (name, colorHex) in TagStore.AllTags())
        {
            var item = new MenuFlyoutItem { Text = name };
            item.Icon = new FontIcon
            {
                Glyph = "\uE8EC",
                Foreground = new SolidColorBrush(ParseHexColor(colorHex)),
            };
            item.Click += (_, __) => SetTagForSelected(name);
            sub.Items.Add(item);
        }
        sub.Items.Add(new MenuFlyoutSeparator());
        var clear = new MenuFlyoutItem { Text = "清除标签" };
        clear.Click += (_, __) => SetTagForSelected(null);
        sub.Items.Add(clear);
        return sub;
    }

    private static Windows.UI.Color ParseHexColor(string hex)
        => Microsoft.UI.ColorHelper.FromArgb(
            255,
            byte.Parse(hex.Substring(1, 2), NumberStyles.HexNumber),
            byte.Parse(hex.Substring(3, 2), NumberStyles.HexNumber),
            byte.Parse(hex.Substring(5, 2), NumberStyles.HexNumber));

    private void CopySelectedPaths()
    {
        var selected = GetSelected();
        var text = selected.Count > 0
            ? string.Join(Environment.NewLine, selected.Select(i => i.FullPath))
            : _currentPath;
        SetClipboardText(text);
    }

    private static void SetClipboardText(string text)
    {
        try
        {
            var package = new DataPackage();
            package.SetText(text);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch { /* 剪贴板被占用时忽略 */ }
    }

    private static void OpenWith(string path)
    {
        try
        {
            var info = new ProcessStartInfo("rundll32.exe") { UseShellExecute = true };
            info.ArgumentList.Add("shell32.dll,OpenAs_RunDLL");
            info.ArgumentList.Add(path);
            Process.Start(info);
        }
        catch { /* 打开方式不可用时忽略 */ }
    }

    private void ContentHost_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FindItem(e.OriginalSource) != null) return;
        if (IsInsideScrollBar(e.OriginalSource as DependencyObject)) return;
        GoUpRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>从命中元素向上查找所属的文件项（ListView 内部的 presenter 自身往往没有 DataContext）。</summary>
    private static FileSystemItem? FindItem(object? source)
    {
        var node = source as DependencyObject;
        while (node != null)
        {
            if (node is FrameworkElement { DataContext: FileSystemItem item }) return item;
            node = VisualTreeHelper.GetParent(node);
        }
        return null;
    }

    private static bool IsInsideScrollBar(DependencyObject? node)
    {
        while (node != null)
        {
            if (node is ScrollBar) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    // ================== 属性对话框 ==================

    private async Task ShowPropertiesAsync(FileSystemItem item) => await ShowPropertiesAsync(item.FullPath);

    private async Task ShowPropertiesAsync(string path)
    {
        var isDirectory = Directory.Exists(path);
        var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = path;
        var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar)) ?? path;

        var panel = new StackPanel { Spacing = 8, MinWidth = 460 };

        void AddRow(string label, string value)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var caption = new TextBlock
            {
                Text = label,
                Opacity = 0.6,
                VerticalAlignment = VerticalAlignment.Top,
            };
            var content = new TextBlock
            {
                Text = value,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetColumn(caption, 0);
            Grid.SetColumn(content, 1);
            row.Children.Add(caption);
            row.Children.Add(content);
            panel.Children.Add(row);
        }

        AddRow("名称", name);
        AddRow("位置", parent);
        AddRow("类型", isDirectory ? "文件夹" : DescribeType(path));

        var sizeBlock = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var sizeRow = new Grid { ColumnSpacing = 12 };
        sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(88) });
        sizeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var sizeCaption = new TextBlock { Text = "大小", Opacity = 0.6 };
        Grid.SetColumn(sizeCaption, 0);
        Grid.SetColumn(sizeBlock, 1);
        sizeRow.Children.Add(sizeCaption);
        sizeRow.Children.Add(sizeBlock);
        panel.Children.Add(sizeRow);

        AddRow("创建时间", GetTime(path, created: true));
        AddRow("修改时间", GetTime(path, created: false));
        AddRow("属性", GetAttributes(path));

        TextBlock? md5 = null, sha1 = null, sha256 = null;
        if (!isDirectory)
        {
            panel.Children.Add(new MenuFlyoutSeparator());
            md5 = AddHashRow(panel, "MD5");
            sha1 = AddHashRow(panel, "SHA-1");
            sha256 = AddHashRow(panel, "SHA-256");
        }

        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "属性",
            Content = new ScrollViewer { Content = panel, MaxHeight = 560 },
            CloseButtonText = "关闭",
        };

        var show = dialog.ShowAsync();

        if (isDirectory)
        {
            var root = path;
            _ = Task.Run(() => FileSystemItem.CalcFolderSize(root)).ContinueWith(t =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    sizeBlock.Text = t.IsFaulted
                        ? "无法计算"
                        : $"{FileSystemItem.FormatBytes(t.Result.Size)}（{t.Result.Files} 个文件）";
                });
            });
        }
        else
        {
            sizeBlock.Text = FileSystemItem.FormatBytes(FileSize(path));
            if (md5 != null && sha1 != null && sha256 != null)
                _ = ComputeHashesAsync(path, md5, sha1, sha256);
        }

        await show;
    }

    private static TextBlock AddHashRow(StackPanel panel, string label)
    {
        var caption = new TextBlock { Text = label, Opacity = 0.6, Margin = new Thickness(0, 4, 0, 0) };
        var value = new TextBlock
        {
            Text = "计算中…",
            IsTextSelectionEnabled = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 12,
        };
        panel.Children.Add(caption);
        panel.Children.Add(value);
        return value;
    }

    private static async Task ComputeHashesAsync(string path, TextBlock md5, TextBlock sha1, TextBlock sha256)
    {
        try
        {
            var (m, s1, s256) = await ComputeHashesCoreAsync(path);
            md5.Text = m;
            sha1.Text = s1;
            sha256.Text = s256;
        }
        catch
        {
            md5.Text = "读取失败";
            sha1.Text = "读取失败";
            sha256.Text = "读取失败";
        }
    }

    /// <summary>单次顺序异步读取同时算出三种哈希，1 MiB 缓冲 + 池化，避免占用线程池线程。</summary>
    private static async Task<(string Md5, string Sha1, string Sha256)> ComputeHashesCoreAsync(string path)
    {
        using var md5Hash = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        const int bufferSize = 1024 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent(bufferSize);
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(0, bufferSize))) > 0)
            {
                md5Hash.AppendData(buffer, 0, read);
                sha1Hash.AppendData(buffer, 0, read);
                sha256Hash.AppendData(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return (Convert.ToHexString(md5Hash.GetHashAndReset()),
                Convert.ToHexString(sha1Hash.GetHashAndReset()),
                Convert.ToHexString(sha256Hash.GetHashAndReset()));
    }

    private static string DescribeType(string path)
    {
        var ext = Path.GetExtension(path);
        return string.IsNullOrEmpty(ext) ? "文件" : $"{ext.TrimStart('.').ToUpperInvariant()} 文件";
    }

    private static string GetTime(string path, bool created)
    {
        try
        {
            return created
                ? (Directory.Exists(path) ? Directory.GetCreationTime(path) : File.GetCreationTime(path)).ToString("yyyy-MM-dd HH:mm:ss")
                : (Directory.Exists(path) ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path)).ToString("yyyy-MM-dd HH:mm:ss");
        }
        catch { return "未知"; }
    }

    private static string GetAttributes(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            var parts = new List<string>();
            if (attributes.HasFlag(FileAttributes.Directory)) parts.Add("目录");
            if (attributes.HasFlag(FileAttributes.ReadOnly)) parts.Add("只读");
            if (attributes.HasFlag(FileAttributes.Hidden)) parts.Add("隐藏");
            if (attributes.HasFlag(FileAttributes.System)) parts.Add("系统");
            if (attributes.HasFlag(FileAttributes.Archive)) parts.Add("存档");
            if (attributes.HasFlag(FileAttributes.Temporary)) parts.Add("临时");
            return parts.Count > 0 ? string.Join("、", parts) : "普通";
        }
        catch { return "未知"; }
    }

    // ================== 框选（Lasso / Marquee） ==================

    private ListViewBase CurrentList => _mode switch
    {
        ViewMode.List => SimpleList,
        ViewMode.Tiles => ItemsGrid,
        _ => DetailsList,
    };

    private void ContentHost_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueeArmed) return;

        var point = e.GetCurrentPoint(ContentHost);
        // 只处理鼠标左键；触摸/触控笔交给 ScrollViewer 自己滚动
        if (point.PointerDeviceType != PointerDeviceType.Mouse ||
            !point.Properties.IsLeftButtonPressed) return;

        // 从列表项、滚动条、按钮上按下时，交给控件自身处理
        if (IsInteractiveElement(e.OriginalSource as DependencyObject)) return;

        _marqueeArmed = true;
        _marqueeDragging = false;
        _marqueeAdditive = (e.KeyModifiers & VirtualKeyModifiers.Control) != 0;
        _marqueePointerId = e.Pointer.PointerId;
        _marqueeOrigin = point.Position;
        _marqueePointer = point.Position;
        ContentHost.CapturePointer(e.Pointer);
    }

    private void ContentHost_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_marqueeArmed || e.Pointer.PointerId != _marqueePointerId) return;

        var position = e.GetCurrentPoint(ContentHost).Position;
        if (!_marqueeDragging)
        {
            if (Math.Abs(position.X - _marqueeOrigin.X) < MarqueeDragThreshold &&
                Math.Abs(position.Y - _marqueeOrigin.Y) < MarqueeDragThreshold) return;

            _marqueeDragging = true;
            _marqueeLogged = false;
            MarqueeCanvas.Visibility = Visibility.Visible;
            // 未按 Ctrl 时，拖拽一开始就清空原有选择，和资源管理器一致
            if (!_marqueeAdditive) CurrentList.SelectedItems.Clear();
            StartMarqueeAutoScroll();
        }

        UpdateMarquee(position);
    }

    private void ContentHost_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_marqueeArmed || e.Pointer.PointerId != _marqueePointerId) return;

        var dragged = _marqueeDragging;
        EndMarquee();
        ContentHost.ReleasePointerCapture(e.Pointer);

        if (dragged)
        {
            LogMarquee($"done view={_mode} selected={CurrentList.SelectedItems.Count} " +
                       $"modelSelected={_allItems.Count(i => i.IsSelected)}");
        }

        // 空白处单击（没有拖出选框）：清空选择
        if (!dragged && CurrentList.SelectedItems.Count > 0)
        {
            CurrentList.SelectedItems.Clear();
            PreviewItemChanged?.Invoke(this, null);
        }
    }

    private void ContentHost_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_marqueeArmed) EndMarquee();
    }

    private void UpdateMarquee(Point pointer)
    {
        _marqueePointer = pointer;

        // 限制在内容区内，避免选框画到命令栏上
        var x1 = Math.Clamp(_marqueeOrigin.X, 0, ContentHost.ActualWidth);
        var y1 = Math.Clamp(_marqueeOrigin.Y, 0, ContentHost.ActualHeight);
        var x2 = Math.Clamp(pointer.X, 0, ContentHost.ActualWidth);
        var y2 = Math.Clamp(pointer.Y, 0, ContentHost.ActualHeight);

        _marqueeBounds = new Rect(
            Math.Min(x1, x2),
            Math.Min(y1, y2),
            Math.Abs(x1 - x2),
            Math.Abs(y1 - y2));

        Canvas.SetLeft(MarqueeRect, _marqueeBounds.X);
        Canvas.SetTop(MarqueeRect, _marqueeBounds.Y);
        MarqueeRect.Width = _marqueeBounds.Width;
        MarqueeRect.Height = _marqueeBounds.Height;

        ApplyMarqueeSelection();
    }

    /// <summary>把与选框相交的已实现容器加入选择（按住 Ctrl 时保留原有选择）。</summary>
    private void ApplyMarqueeSelection()
    {
        if (!_marqueeDragging) return;

        var list = CurrentList;
        var hitCount = 0;
        var containerCount = 0;

        foreach (var container in EnumerateItemContainers(list))
        {
            containerCount++;
            var item = ResolveItem(list, container);
            if (item is null) continue;

            var bounds = container
                .TransformToVisual(ContentHost)
                .TransformBounds(new Rect(0, 0, container.ActualWidth, container.ActualHeight));

            var isSelected = list.SelectedItems.Contains(item);
            if (Intersects(_marqueeBounds, bounds))
            {
                hitCount++;
                if (!isSelected)
                {
                    list.SelectedItems.Add(item);
                    item.IsSelected = true;
                }
            }
            else if (!_marqueeAdditive && isSelected)
            {
                list.SelectedItems.Remove(item);
                item.IsSelected = false;
            }
        }

        // 诊断日志：每次拖拽只写一行，便于排查框选命中问题
        if (!_marqueeLogged)
        {
            _marqueeLogged = true;
            LogMarquee($"view={_mode} containers={containerCount} hits={hitCount} " +
                       $"rect={_marqueeBounds.X:F0},{_marqueeBounds.Y:F0} {_marqueeBounds.Width:F0}x{_marqueeBounds.Height:F0}");
        }
    }

    /// <summary>递归找出列表里已实现的每一项容器（ListViewItem / GridViewItem）。</summary>
    private static IEnumerable<FrameworkElement> EnumerateItemContainers(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ListViewItem or GridViewItem)
            {
                yield return (FrameworkElement)child;
                continue;
            }

            foreach (var nested in EnumerateItemContainers(child))
                yield return nested;
        }
    }

    private static FileSystemItem? ResolveItem(ListViewBase list, FrameworkElement container)
    {
        if (container.DataContext is FileSystemItem direct) return direct;
        try { return list.ItemFromContainer(container) as FileSystemItem; }
        catch { return null; }
    }

    private static void LogMarquee(string message)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(Path.GetTempPath(), "fshe-marquee.log"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
        }
        catch { /* 日志失败不影响功能 */ }
    }

    private static bool Intersects(Rect a, Rect b)
        => a.X < b.X + b.Width && b.X < a.X + a.Width &&
           a.Y < b.Y + b.Height && b.Y < a.Y + a.Height;

    private void StartMarqueeAutoScroll()
    {
        _marqueeScrollViewer = FindScrollViewer(CurrentList);
        if (_marqueeScrollViewer is null) return;

        _marqueeScrollTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _marqueeScrollTimer.Tick -= MarqueeAutoScroll_Tick;
        _marqueeScrollTimer.Tick += MarqueeAutoScroll_Tick;
        _marqueeScrollTimer.Start();
    }

    private void StopMarqueeAutoScroll()
    {
        _marqueeScrollTimer?.Stop();
        _marqueeScrollViewer = null;
    }

    /// <summary>拖到内容区上下边缘附近时自动滚动，边滚边重新计算命中。</summary>
    private void MarqueeAutoScroll_Tick(object? sender, object e)
    {
        var viewer = _marqueeScrollViewer;
        if (!_marqueeDragging || viewer is null) return;

        const double edge = 36;
        const double maxStep = 26;
        var y = _marqueePointer.Y;
        double delta = 0;
        if (y < edge)
            delta = -maxStep * Math.Clamp((edge - y) / edge, 0, 1);
        else if (y > viewer.ViewportHeight - edge)
            delta = maxStep * Math.Clamp((y - (viewer.ViewportHeight - edge)) / edge, 0, 1);

        if (Math.Abs(delta) < 0.5) return;

        var target = Math.Clamp(viewer.VerticalOffset + delta, 0, viewer.ScrollableHeight);
        if (Math.Abs(target - viewer.VerticalOffset) < 0.5) return;

        viewer.ChangeView(null, target, null, true);
        ApplyMarqueeSelection();
    }

    private void EndMarquee()
    {
        _marqueeArmed = false;
        _marqueeDragging = false;
        StopMarqueeAutoScroll();
        MarqueeCanvas.Visibility = Visibility.Collapsed;
        MarqueeRect.Width = 0;
        MarqueeRect.Height = 0;
    }

    /// <summary>判断按下点是否落在列表项、滚动条或命令控件上（这些位置不启动框选）。</summary>
    private static bool IsInteractiveElement(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ListViewItem or GridViewItem or ScrollBar or Thumb
                or Button or CheckBox or HyperlinkButton or TextBox) return true;
        }
        return false;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer) return viewer;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null) return found;
        }
        return null;
    }

    private void ItemContainer_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (sender is ListView lv && lv.SelectedItem is FileSystemItem item) OpenItem(item);
        else if (sender is GridView gv && gv.SelectedItem is FileSystemItem itemG) OpenItem(itemG);
        else if (e.OriginalSource is FrameworkElement fe && fe.DataContext is FileSystemItem item2) OpenItem(item2);
    }

    private void OpenItem(FileSystemItem item)
    {
        PreviewItemChanged?.Invoke(this, item);
        // 回收站条目（文件或文件夹）都用 $R 物理路径交给 Shell 打开，不做应用内导航
        if (_isRecycleBin) { OpenPath(item.FullPath); return; }
        if (item.IsDirectory) NavigationRequested?.Invoke(this, item.FullPath);
        else OpenPath(item.FullPath);
    }

    public void OpenSelection()
    {
        var selected = GetSelected();
        if (selected.Count > 0)
        {
            foreach (var item in selected)
            {
                if (item.IsDirectory) NavigationRequested?.Invoke(this, item.FullPath);
                else OpenPath(item.FullPath);
            }
        }
    }

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { /* 无关联程序 */ }
    }

    private void ItemsControl_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Enter:
                OpenSelection();
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Back:
                GoUpRequested?.Invoke(this, EventArgs.Empty);
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.Delete:
                _ = DeleteSelectedAsync();
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.F2:
                _ = RenameSelectedAsync();
                e.Handled = true;
                break;
            case Windows.System.VirtualKey.F5:
                Refresh();
                e.Handled = true;
                break;
        }
    }

    // ================== 文件操作 ==================

    public async Task NewFolderAsync()
    {
        if (_isRecycleBin) return;
        var name = await PromptAsync("新建文件夹", "输入文件夹名称：", "新建文件夹");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            var path = GetUniquePath(Path.Combine(_currentPath, name.Trim()), isDirectory: true);
            Directory.CreateDirectory(path);
            Refresh();
        }
        catch { /* 忽略创建失败 */ }
    }

    public async Task NewFileAsync()
    {
        if (_isRecycleBin) return;
        var name = await PromptAsync("新建文件", "输入文件名称：", "新建文本文档.txt");
        if (string.IsNullOrWhiteSpace(name)) return;
        try
        {
            var path = GetUniquePath(Path.Combine(_currentPath, name.Trim()), isDirectory: false);
            File.Create(path).Dispose();
            Refresh();
        }
        catch { /* 忽略创建失败 */ }
    }

    private static string GetUniquePath(string path, bool isDirectory)
    {
        if (isDirectory ? !Directory.Exists(path) : !File.Exists(path)) return path;
        var dir = Path.GetDirectoryName(path)!;
        var nameNoExt = isDirectory ? path : Path.GetFileNameWithoutExtension(path);
        var ext = isDirectory ? string.Empty : Path.GetExtension(path);
        for (var i = 2; ; i++)
        {
            var candidate = isDirectory
                ? Path.Combine(dir, $"{nameNoExt} ({i})")
                : Path.Combine(dir, $"{nameNoExt} ({i}){ext}");
            if (isDirectory ? !Directory.Exists(candidate) : !File.Exists(candidate)) return candidate;
        }
    }

    public void CutSelected()
    {
        var selected = GetSelected();
        if (selected.Count == 0) return;
        _clipboardPaths = selected.Select(i => i.FullPath).ToList();
        _clipboardIsCut = true;
        _ = SetSystemClipboardAsync(_clipboardPaths, cut: true);
    }

    public void CopySelected()
    {
        var selected = GetSelected();
        if (selected.Count == 0) return;
        _clipboardPaths = selected.Select(i => i.FullPath).ToList();
        _clipboardIsCut = false;
        _ = SetSystemClipboardAsync(_clipboardPaths, cut: false);
    }

    /// <summary>把文件列表写入 Windows 剪贴板，实现与资源管理器/其他应用的复制粘贴互通。</summary>
    private static async Task SetSystemClipboardAsync(IReadOnlyList<string> paths, bool cut)
    {
        try
        {
            var package = new DataPackage
            {
                RequestedOperation = cut ? DataPackageOperation.Move : DataPackageOperation.Copy,
            };
            var items = new List<Windows.Storage.IStorageItem>();
            foreach (var path in paths)
            {
                try
                {
                    if (Directory.Exists(path)) items.Add(await Windows.Storage.StorageFolder.GetFolderFromPathAsync(path));
                    else if (File.Exists(path)) items.Add(await Windows.Storage.StorageFile.GetFileFromPathAsync(path));
                }
                catch { /* 单个项目无法包装时跳过 */ }
            }
            if (items.Count > 0) package.SetStorageItems(items);
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch { /* 剪贴板被其他应用占用时忽略 */ }
    }

    /// <summary>优先读取 Windows 剪贴板中的文件，其次回退到应用内剪贴板。</summary>
    private static async Task<(List<string> Paths, bool IsCut)> ReadClipboardAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            if (content.Contains(StandardDataFormats.StorageItems))
            {
                var items = await content.GetStorageItemsAsync();
                var paths = items.Select(i => i.Path)
                    .Where(p => !string.IsNullOrEmpty(p))
                    .ToList();
                if (paths.Count > 0)
                    return (paths, content.RequestedOperation == DataPackageOperation.Move);
            }
        }
        catch { /* 回退到应用内剪贴板 */ }

        return (_clipboardPaths?.ToList() ?? new List<string>(), _clipboardIsCut);
    }

    public async Task PasteAsync()
    {
        if (_isRecycleBin || _currentPath.StartsWith("::", StringComparison.Ordinal)) return;

        var (sources, isCut) = await ReadClipboardAsync();
        if (sources.Count == 0) return;

        // 同一时间只跑一个粘贴任务，避免连续 Ctrl+V 并发写同一目标
        await _pasteGate.WaitAsync();
        try
        {
            // 整个粘贴（含目录扫描与 I/O）放到后台线程，UI 线程只负责等待与最后刷新
            var results = await Task.Run(() =>
                FileOperationService.PasteAsync(sources, _currentPath, move: isCut));

            // 剪切：所有项都成功后才清空应用内“待移动”状态；失败的项保留，方便重试
            if (isCut && results.All(r => r.Succeeded))
            {
                _clipboardPaths = null;
                _clipboardIsCut = false;
            }
        }
        catch (OperationCanceledException)
        {
            // 取消后保留剪贴板状态，刷新目标目录展示已完成的拷贝
        }
        finally
        {
            _pasteGate.Release();
        }

        Refresh();
    }

    public async Task DeleteSelectedAsync()
    {
        var selected = GetSelected();
        if (selected.Count == 0) return;

        // 回收站里删除 = 永久删除（走 Shell 动词，由系统连带 $I 元数据一起清掉）
        if (_isRecycleBin)
        {
            var paths = selected.Select(i => i.FullPath).ToList();
            await Task.Run(() => RecycleBinHelper.InvokeVerb(paths, "delete", "删除"));
            Refresh();
            return;
        }

        foreach (var item in selected)
        {
            try
            {
                if (item.IsDirectory)
                    FileSystem.DeleteDirectory(item.FullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                else
                    FileSystem.DeleteFile(item.FullPath, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            }
            catch { /* 跳过删除失败 */ }
        }
        Refresh();
        await Task.CompletedTask;
    }

    public async Task RenameSelectedAsync()
    {
        if (_isRecycleBin) return;
        var selected = GetSelected();
        if (selected.Count != 1) return;
        var item = selected[0];
        var newName = await PromptAsync("重命名", "输入新名称：", item.Name);
        if (string.IsNullOrWhiteSpace(newName) || newName == item.Name) return;
        try
        {
            var dest = Path.Combine(_currentPath, newName.Trim());
            if (item.IsDirectory) Directory.Move(item.FullPath, dest);
            else File.Move(item.FullPath, dest);
            Refresh();
        }
        catch { /* 忽略重命名失败 */ }
    }

    // ================== 回收站操作 ==================

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = GetSelected();
        if (selected.Count == 0) return;
        var paths = selected.Select(i => i.FullPath).ToList();
        await Task.Run(() => RecycleBinHelper.InvokeVerb(paths, "restore", "还原"));
        Refresh();
    }

    private async void EmptyBinButton_Click(object sender, RoutedEventArgs e)
    {
        if (_allItems.Count == 0) return;
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "清空回收站",
            Content = "确定要永久删除回收站中的所有项目吗？此操作无法撤销。",
            PrimaryButtonText = "清空回收站",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        await Task.Run(() => RecycleBinHelper.Empty());
        Refresh();
    }

    private async Task<string?> PromptAsync(string title, string message, string defaultValue)
    {
        var box = new TextBox
        {
            Text = defaultValue,
            SelectionStart = 0,
            SelectionLength = defaultValue.Length,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = title,
            Content = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = message }, box } },
            PrimaryButtonText = "确定",
            CloseButtonText = "取消",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? box.Text : null;
    }
}
