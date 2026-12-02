using EdgeRebuild.Core;
using EdgeRebuild.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Automation;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Media.Animation;
using Windows.UI.Xaml.Media.Imaging;

namespace EdgeRebuild.Controls
{
    public sealed partial class HistoryTemplateSelector : DataTemplateSelector
    {
        public DataTemplate HeaderTemplate { get; set; } = null!;
        public DataTemplate ItemTemplate { get; set; } = null!;

        protected override DataTemplate SelectTemplateCore(object item)
            => item is HistoryGroup ? HeaderTemplate : ItemTemplate;
    }

    /// <summary>Hub 收藏夹列表行：文件夹或书签二选一。</summary>
    public sealed class FavoriteRow
    {
        // 行对象按“文件夹或书签二选一”构建：未设置的一项保持 null，使用方先判 IsFolder。
        public FavoriteFolder Folder { get; set; } = null!;
        public FavoriteItem Item { get; set; } = null!;
        public int Depth { get; set; }
        public bool IsExpanded { get; set; }
        public int ChildCount { get; set; }
        public string SearchPath { get; set; } = "";

        public bool IsFolder => Folder != null;
    }

    /// <summary>历史分组键(参考规范 §7.7:past-hour/today/yesterday/date-YYYY-M-D/earlier)。</summary>
    public sealed class HistoryGroup
    {
        public string Key { get; set; } = "";
        public string HeaderText { get; set; } = "";
        public List<HistoryItem> Items { get; } = new List<HistoryItem>();
        public bool IsExpanded { get; set; }

        public string CountText => Items.Count > 0 ? $"{Items.Count} 项" : "";
    }

    public sealed partial class HubPane : UserControl
    {
        public event Action<string>? NavigateRequested;

        /// <summary>“打开全部”：由宿主在当前窗口批量创建标签页。</summary>
        public event Action<IList<string>>? OpenAllRequested;

        /// <summary>“在新窗口打开全部”：由宿主创建新窗口并批量建标签。</summary>
        public event Action<IList<string>>? OpenAllInNewWindowRequested;

        /// <summary>空状态里的“开始浏览”：由宿主关闭 Hub 并把焦点交回地址栏。</summary>
        public event Action? CloseRequested;

        /// InPrivate 模式：历史面板内显示“不记录历史”提示，不加载列表
        public bool SuppressHistory { get; set; }

        public SolidColorBrush ForegroundBrush { get; set; } = new SolidColorBrush(Colors.Black);
        public SolidColorBrush MutedForegroundBrush { get; set; } = new SolidColorBrush(Colors.DimGray);

        private readonly Dictionary<DownloadItem, Grid> _downloadContainers = new Dictionary<DownloadItem, Grid>();
        private readonly SolidColorBrush _favoriteGoldBrush = new SolidColorBrush(Colors.Gold);

        // 搜索过滤
        private string _historySearchFilter = "";
        private string _favoritesSearchFilter = "";

        // 收藏夹文件夹展开状态（默认全部折叠）
        private readonly HashSet<int> _expandedFavoriteFolders = new HashSet<int>();

        // 窄窗响应式：导航栏收成图标、收藏夹顶部按钮收进“更多”
        private bool _compactNav;
        private bool _favoritesOverflow;

        // 历史分组展开状态(参考规范:默认仅展开 past-hour)
        private readonly HashSet<string> _expandedHistoryGroups = new HashSet<string> { "past-hour" };

        // 历史项 → 组 映射,供虚拟化容器回收后恢复折叠状态
        private readonly Dictionary<HistoryItem, HistoryGroup> _historyGroupByItem = new Dictionary<HistoryItem, HistoryGroup>();

        private readonly UISettings _uiSettings = new UISettings();
        private bool _suppressSectionAnimation = true;   // 启动时隐藏面板首次选中不播动画
        private string _currentSectionTag = "Favorites"; // 当前可见分区，供打开 Hub 时按需刷新
        private string? _appliedSectionTag;              // 已实际切换到的分区，用于去重 ItemInvoked/SelectionChanged

        public HubPane()
        {
            this.InitializeComponent();
            this.Loaded += OnHubPaneLoaded;
        }

        private void OnHubPaneLoaded(object sender, RoutedEventArgs e)
        {
            // Hub 是隐藏面板，启动时不应预读全部数据源。收藏夹是默认分区，交给
            // SelectionChanged 建好；历史/稍后读/下载/集锦首次选中时再加载。
            if (HubNavView.SelectedItem == null)
                HubNavView.SelectedItem = HubNavView.MenuItems[0];   // 触发 SelectionChanged
            // 17763 的 NavigationView 在部分路径下只更新选中态、不触发 SelectionChanged，
            // 这里直接兜底填充一次，避免 Hub 停在旧分区或空白内容。
            ShowSection(_currentSectionTag);
            _suppressSectionAnimation = false;
            ApplyResponsiveLayout(ActualWidth);
        }

        private void HubPane_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width > 0)
                ApplyResponsiveLayout(e.NewSize.Width);
        }

        /// <summary>
        /// 窄窗降级：&lt;480px 导航栏改图标模式；&lt;540px 收藏夹“导入/导出/管理”
        /// 收进“更多”菜单，搜索框占满剩余宽度。
        /// UWP 窗口最小内容宽度约 500px，面板最多缩到约 476px；阈值按实际可达宽度取，
        /// 否则 440-480px 的窗口在系统层面就到不了，降级永远不会触发。
        /// </summary>
        private void ApplyResponsiveLayout(double width)
        {
            bool compactNav = width < 480;
            if (compactNav != _compactNav)
            {
                _compactNav = compactNav;
                HubNavView.PaneDisplayMode = compactNav
                    ? NavigationViewPaneDisplayMode.LeftCompact
                    : NavigationViewPaneDisplayMode.Left;
            }

            bool overflow = width < 540;
            if (overflow == _favoritesOverflow) return;
            _favoritesOverflow = overflow;

            NewFolderFavBtn.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
            ImportFavBtn.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
            ExportFavBtn.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
            ToggleManageBtn.Visibility = overflow ? Visibility.Collapsed : Visibility.Visible;
            FavoritesOverflowBtn.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        }

        public void ApplySkinColors(SolidColorBrush foreground, SolidColorBrush muted, bool isDark)
        {
            ForegroundBrush = foreground;
            MutedForegroundBrush = muted;

            NewFolderFavBtn.Foreground = foreground;
            ImportFavBtn.Foreground = foreground;
            ExportFavBtn.Foreground = foreground;
            ToggleManageBtn.Foreground = foreground;
            FavoritesOverflowBtn.Foreground = foreground;
            ClearHistoryBtn.Foreground = foreground;
            FavoritesSearchBox.Foreground = foreground;
            HistorySearchBox.Foreground = foreground;
            NewCollectionGroupBtn.Foreground = foreground;
            ExportCollectionBtn.Foreground = foreground;
            CollectionBackBtn.Foreground = foreground;

            Style itemStyle = isDark
                ? (Style)Resources["HubListViewItemStyleDark"]
                : (Style)Resources["HubListViewItemStyleLight"];

            if (FavListView != null) FavListView.ItemContainerStyle = itemStyle;
            if (HistoryListView != null) HistoryListView.ItemContainerStyle = itemStyle;

            FavoritesEmptyState?.ApplyTheme(foreground, muted);
            HistoryEmptyState?.ApplyTheme(foreground, muted);
            ReadingEmptyState?.ApplyTheme(foreground, muted);
            DownloadsEmptyState?.ApplyTheme(foreground, muted);
            CollectionsEmptyState?.ApplyTheme(foreground, muted);
        }

        public void RefreshAll()
        {
            RefreshFavorites();
            RefreshHistory();
            RefreshReadingList();
            LoadDownloads();
        }

        /// <summary>
        /// 打开 Hub 时只刷新当前可见分区，避免把未显示的历史/稍后读/下载一起重读。
        /// 分区选择在关闭面板后会保留，所以不能固定只刷收藏夹。
        /// </summary>
        public void RefreshCurrentSection()
        {
            switch (_currentSectionTag)
            {
                case "History":
                    if (!SuppressHistory) RefreshHistory();
                    break;
                case "ReadingList":
                    RefreshReadingList();
                    break;
                case "Downloads":
                    LoadDownloads();
                    break;
                case "Collections":
                    RefreshCollections();
                    break;
                default:
                    RefreshFavorites();
                    break;
            }
        }

        // ---- 收藏夹搜索 ----
        private void FavoritesSearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _favoritesSearchFilter = FavoritesSearchBox.Text?.Trim() ?? "";
            RefreshFavorites();
        }

        public void RefreshFavorites()
        {
            if (FavListView == null) return;
            // 列表项即将整体重建，旧选择集必须失效。若仍处于管理模式，
            // 先退出并清空选择，避免 Items 与 SelectedItems 短暂不一致。
            if (FavListView.SelectionMode != ListViewSelectionMode.None)
                ToggleManageBtn_Click(null, null);
            FavListView.Items.Clear();

            if (!string.IsNullOrEmpty(_favoritesSearchFilter))
            {
                // 搜索时平铺结果，并显示所属文件夹路径
                var matches = FavoritesManager.Instance.Favorites.Where(f =>
                        f.Title?.Contains(_favoritesSearchFilter, StringComparison.OrdinalIgnoreCase) == true ||
                        f.Url?.Contains(_favoritesSearchFilter, StringComparison.OrdinalIgnoreCase) == true)
                    .OrderBy(f => f.Title);
                foreach (var fav in matches)
                {
                    string path = FavoritesManager.Instance.GetFolderPath(fav.FolderId);
                    FavListView.Items.Add(new FavoriteRow
                    {
                        Item = fav,
                        SearchPath = string.IsNullOrEmpty(path) ? "收藏夹" : "收藏夹 / " + path
                    });
                }
            }
            else
            {
                AddFavoriteFolderRows(null, 0);
            }

            bool empty = FavListView.Items.Count == 0;
            FavListView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            FavoritesEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (empty)
            {
                bool filtered = !string.IsNullOrEmpty(_favoritesSearchFilter);
                FavoritesEmptyState.Glyph = "\uE734";
                FavoritesEmptyState.Title = filtered ? "没有找到匹配的收藏" : "还没有收藏";
                FavoritesEmptyState.Description = filtered
                    ? $"没有与“{_favoritesSearchFilter}”匹配的收藏，试试其他关键词。"
                    : "浏览网页时点击 ☆，或从另一个浏览器导入书签。";
                FavoritesEmptyState.ActionText = filtered ? "清除搜索" : "导入收藏夹";
            }
        }

        private void AddFavoriteFolderRows(int? parentId, int depth)
        {
            var manager = FavoritesManager.Instance;
            foreach (var folder in manager.GetFolders(parentId))
            {
                bool expanded = _expandedFavoriteFolders.Contains(folder.Id);
                int childCount = manager.Folders.Count(f => f.ParentId == folder.Id) +
                                 manager.Favorites.Count(f => f.FolderId == folder.Id);
                FavListView.Items.Add(new FavoriteRow
                {
                    Folder = folder,
                    Depth = depth,
                    IsExpanded = expanded,
                    ChildCount = childCount
                });
                if (expanded) AddFavoriteFolderRows(folder.Id, depth + 1);
            }
            foreach (var fav in manager.GetItems(parentId))
            {
                FavListView.Items.Add(new FavoriteRow { Item = fav, Depth = depth });
            }
        }

        private void FavoritesEmptyState_ActionInvoked(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_favoritesSearchFilter))
            {
                FavoritesSearchBox.Text = "";
                return;
            }
            ImportFavBtn_Click(ImportFavBtn, new RoutedEventArgs());
        }

        // ---- 历史记录搜索 ----
        private void HistorySearchBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            _historySearchFilter = HistorySearchBox.Text?.Trim() ?? "";
            RefreshHistory();
        }

        public void RefreshHistory()
        {
            if (SuppressHistory)
            {
                // InPrivate：面板显示提示，不加载列表
                if (HistoryEmptyState != null) HistoryEmptyState.Visibility = Visibility.Collapsed;
                return;
            }
            if (HistoryListView == null) return;
            HistoryListView.Items.Clear();
            _historyGroupByItem.Clear();

            var filtered = string.IsNullOrEmpty(_historySearchFilter)
                ? HistoryManager.History
                : HistoryManager.History.Where(h =>
                    h.Title?.Contains(_historySearchFilter, StringComparison.OrdinalIgnoreCase) == true ||
                    h.Url?.Contains(_historySearchFilter, StringComparison.OrdinalIgnoreCase) == true);

            // 搜索时平铺显示;否则按时间分组(过去 1 小时/今天/昨天/各日期/更早)
            if (!string.IsNullOrEmpty(_historySearchFilter))
            {
                foreach (var item in filtered)
                    HistoryListView.Items.Add(item);
                UpdateHistoryEmptyState();
                return;
            }

            foreach (var group in BuildHistoryGroups(filtered))
            {
                HistoryListView.Items.Add(group);
                if (!group.IsExpanded) continue;
                foreach (var item in group.Items)
                {
                    HistoryListView.Items.Add(item);
                    _historyGroupByItem[item] = group;
                }
            }
            UpdateHistoryEmptyState();
        }

        private void UpdateHistoryEmptyState()
        {
            bool empty = HistoryListView.Items.Count == 0;
            HistoryListView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            HistoryEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (!empty) return;

            bool filtered = !string.IsNullOrEmpty(_historySearchFilter);
            HistoryEmptyState.Glyph = "\uE81C";
            HistoryEmptyState.Title = filtered ? "没有找到匹配的历史记录" : "还没有历史记录";
            HistoryEmptyState.Description = filtered
                ? $"没有与“{_historySearchFilter}”匹配的记录，试试其他关键词。"
                : "开始浏览网页后，访问过的页面会显示在这里。";
            HistoryEmptyState.ActionText = filtered ? "清除搜索" : "开始浏览";
        }

        private void HistoryEmptyState_ActionInvoked(object sender, EventArgs e)
        {
            if (!string.IsNullOrEmpty(_historySearchFilter))
            {
                HistorySearchBox.Text = "";
                return;
            }
            CloseRequested?.Invoke();
        }

        private static readonly string[] WeekdayNames = { "星期日", "星期一", "星期二", "星期三", "星期四", "星期五", "星期六" };

        private static string GetGroupKey(DateTime t)
        {
            var now = DateTime.Now;
            if (t >= now.AddHours(-1)) return "past-hour";
            if (t.Date == now.Date) return "today";
            if (t.Date == now.Date.AddDays(-1)) return "yesterday";
            return t.Date >= now.Date.AddDays(-5) ? $"date-{t:yyyy-M-d}" : "earlier";
        }

        private static string GetGroupHeaderText(DateTime t)
        {
            var now = DateTime.Now;
            string key = GetGroupKey(t);
            if (key == "past-hour") return "过去 1 小时";
            if (key == "today") return $"今天 - {now.Month}/{now.Day}";
            if (key == "yesterday") return "昨天";
            if (key.StartsWith("date-"))
            {
                var day = t.DayOfWeek;
                return $"{WeekdayNames[(int)day]} - {t.Month}/{t.Day}";
            }
            return "更早";
        }

        private List<HistoryGroup> BuildHistoryGroups(IEnumerable<HistoryItem> items)
        {
            var groups = new Dictionary<string, HistoryGroup>();
            foreach (var item in items)
            {
                string key = GetGroupKey(item.VisitTime);
                if (!groups.TryGetValue(key, out var group))
                    groups[key] = group = new HistoryGroup { Key = key, HeaderText = GetGroupHeaderText(item.VisitTime) };
                group.Items.Add(item);
            }
            var ordered = groups.Values
                .OrderBy(g => g.Key == "past-hour" ? 0 : g.Key == "today" ? 1 : g.Key == "yesterday" ? 2 : g.Key.StartsWith("date-") ? 3 : 4)
                .ThenByDescending(g => g.Key)
                .ToList();
            foreach (var g in ordered)
            {
                g.Items.Sort((a, b) => b.VisitTime.CompareTo(a.VisitTime));
                g.IsExpanded = _expandedHistoryGroups.Contains(g.Key) || g.Key == "past-hour";
            }
            return ordered;
        }

        private void ToggleHistoryGroup(HistoryGroup group)
        {
            group.IsExpanded = !group.IsExpanded;
            if (group.IsExpanded) _expandedHistoryGroups.Add(group.Key);
            else _expandedHistoryGroups.Remove(group.Key);

            // 就地更新已实现的容器,避免整体重渲染丢滚动位置
            if (HistoryListView.ItemContainerGenerator.ContainerFromItem(group) is ListViewItem headerContainer
                && headerContainer.ContentTemplateRoot is Grid headerRoot
                && headerRoot.FindName("ChevronText") is TextBlock chevron)
            {
                chevron.Text = group.IsExpanded ? "\uE70E" : "\uE76C";
            }
            foreach (var item in group.Items)
            {
                if (HistoryListView.ItemContainerGenerator.ContainerFromItem(item) is ListViewItem itemContainer)
                    itemContainer.Visibility = group.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        public void ShowHistory()
        {
            ShowSection("History", forceRefresh: true);
            if (HubNavView.MenuItems.Count > 1)
                HubNavView.SelectedItem = HubNavView.MenuItems[1];
        }

        /// <summary>打开 Hub 时把键盘焦点放到当前分区导航项，方向键即可切换分区。</summary>
        public void FocusInitial()
        {
            if (HubNavView.SelectedItem is Windows.UI.Xaml.Controls.NavigationViewItemBase selected)
            {
                selected.Focus(FocusState.Programmatic);
                return;
            }
            if (HubNavView.MenuItems.Count > 0 && HubNavView.MenuItems[0] is Windows.UI.Xaml.Controls.NavigationViewItemBase first)
                first.Focus(FocusState.Programmatic);
            else
                HubNavView.Focus(FocusState.Programmatic);
        }

        private void HubPane_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                CloseRequested?.Invoke();
                e.Handled = true;
            }
        }

        public void ShowDownloads()
        {
            // 导航项顺序：0=收藏夹 1=历史记录 2=稍后读 3=下载 4=集锦
            ShowSection("Downloads", forceRefresh: true);
            if (HubNavView.MenuItems.Count > 3)
                HubNavView.SelectedItem = HubNavView.MenuItems[3];
        }

        public void RefreshDownloads() => LoadDownloads();

        private async void ImportFavBtn_Click(object sender, RoutedEventArgs e)
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.DocumentsLibrary };
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                int imported = await FavoritesManager.ImportFromHtmlAsync(file);
                var importDialog = new ContentDialog
                {
                    Title = "导入完成",
                    Content = $"成功导入 {imported} 个书签。",
                    CloseButtonText = "确定"
                };
                PlatformCompat.SetDialogRoot(importDialog, this);
                await importDialog.ShowAsync();
                RefreshFavorites();
            }
        }

        private async void ExportFavBtn_Click(object sender, RoutedEventArgs e)
        {
            StorageFolder folder;
            try { folder = await DownloadsFolder.CreateFolderAsync("EdgeRebuild", CreationCollisionOption.OpenIfExists); }
            catch { folder = ApplicationData.Current.LocalFolder; }

            var file = await folder.CreateFileAsync("favorites.html", CreationCollisionOption.GenerateUniqueName);
            await FavoritesManager.ExportToHtmlAsync(file);

            var dialog = new ContentDialog
            {
                Title = "导出成功",
                Content = $"收藏夹已导出为 HTML 书签文件。\n保存位置：{file.Path}",
                PrimaryButtonText = "打开文件夹",
                CloseButtonText = "确定"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                var parentFolder = await file.GetParentAsync();
                await Launcher.LaunchFolderAsync(parentFolder);
            }
        }

        private void ClearHistoryBtn_Click(object sender, RoutedEventArgs e)
        {
            _ = HistoryManager.ClearAsync();
            RefreshHistory();
        }

        private void FaviconImage_ImageFailed(object sender, ExceptionRoutedEventArgs e)
        {
            if (sender is Image image)
            {
                image.Visibility = Visibility.Collapsed;
                if (image.Parent is Grid host)
                {
                    var icon = host.Children.OfType<FontIcon>().FirstOrDefault();
                    if (icon != null) icon.Visibility = Visibility.Visible;
                }
            }
        }

        private void FavItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            var row = grid?.DataContext as FavoriteRow;
            if (row == null) return;

            var menu = new MenuFlyout();
            if (row.IsFolder)
                BuildFolderMenu(menu, row.Folder);
            else
                BuildFavoriteMenu(menu, row.Item);

            menu.ShowAt(grid, e.GetPosition(grid));
        }

        private void BuildFavoriteMenu(MenuFlyout menu, FavoriteItem fav)
        {
            var openItem = new MenuFlyoutItem { Text = "打开" };
            openItem.Click += (s, args) => NavigateRequested?.Invoke(fav.Url);
            menu.Items.Add(openItem);

            var renameItem = new MenuFlyoutItem { Text = "重命名" };
            renameItem.Click += async (s, args) =>
            {
                string? name = await PromptTextAsync("重命名书签", "名称", fav.Title);
                if (name == null) return;
                await FavoritesManager.Instance.RenameAsync(fav, name);
                RefreshFavorites();
            };
            menu.Items.Add(renameItem);

            var moveItem = new MenuFlyoutItem { Text = "移动到文件夹…" };
            moveItem.Click += async (s, args) =>
            {
                int target = await PickFolderAsync("移动书签到");
                if (target < 0) return;
                int? folderId = target == 0 ? (int?)null : target;
                if (await FavoritesManager.Instance.MoveItemAsync(fav, folderId))
                    RefreshFavorites();
            };
            menu.Items.Add(moveItem);

            var copyLinkItem = new MenuFlyoutItem { Text = "复制链接" };
            copyLinkItem.Click += (s, args) =>
            {
                var dataPackage = new DataPackage();
                dataPackage.SetText(fav.Url);
                Clipboard.SetContent(dataPackage);
            };
            menu.Items.Add(copyLinkItem);

            if (string.IsNullOrEmpty(_favoritesSearchFilter))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                var manager = FavoritesManager.Instance;
                var moveUpItem = new MenuFlyoutItem { Text = "上移", IsEnabled = manager.CanReorderItem(fav, -1) };
                moveUpItem.Click += async (s, args) =>
                {
                    if (await manager.ReorderItemAsync(fav, -1)) RefreshFavorites();
                };
                menu.Items.Add(moveUpItem);

                var moveDownItem = new MenuFlyoutItem { Text = "下移", IsEnabled = manager.CanReorderItem(fav, 1) };
                moveDownItem.Click += async (s, args) =>
                {
                    if (await manager.ReorderItemAsync(fav, 1)) RefreshFavorites();
                };
                menu.Items.Add(moveDownItem);
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            var deleteItem = new MenuFlyoutItem { Text = "删除" };
            deleteItem.Click += async (s, args) =>
            {
                await FavoritesManager.Instance.RemoveAsync(fav);
                RefreshFavorites();
            };
            menu.Items.Add(deleteItem);
        }

        private void BuildFolderMenu(MenuFlyout menu, FavoriteFolder folder)
        {
            var manager = FavoritesManager.Instance;
            var folderUrls = manager.GetItemsRecursive(folder.Id)
                .Select(f => f.Url)
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .ToList();
            if (folderUrls.Count > 0)
            {
                var openAllItem = new MenuFlyoutItem { Text = "打开全部" };
                openAllItem.Click += (s, args) => OpenAllRequested?.Invoke(folderUrls);
                menu.Items.Add(openAllItem);

                var openAllNewWindowItem = new MenuFlyoutItem { Text = "在新窗口打开全部" };
                openAllNewWindowItem.Click += (s, args) => OpenAllInNewWindowRequested?.Invoke(folderUrls);
                menu.Items.Add(openAllNewWindowItem);
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            bool hasChildren = manager.GetFolders(folder.Id).Any() ||
                               manager.GetItems(folder.Id).Any();
            if (hasChildren)
            {
                var toggleItem = new MenuFlyoutItem
                {
                    Text = _expandedFavoriteFolders.Contains(folder.Id) ? "折叠" : "展开"
                };
                toggleItem.Click += (s, args) => ToggleFavoriteFolder(folder);
                menu.Items.Add(toggleItem);
            }

            var newSubItem = new MenuFlyoutItem { Text = "新建子文件夹" };
            newSubItem.Click += async (s, args) => await CreateFolderAsync(folder.Id);
            menu.Items.Add(newSubItem);

            var renameItem = new MenuFlyoutItem { Text = "重命名" };
            renameItem.Click += async (s, args) =>
            {
                string? name = await PromptTextAsync("重命名文件夹", "名称", folder.Name);
                if (name == null) return;
                await FavoritesManager.Instance.RenameFolderAsync(folder, name);
                RefreshFavorites();
            };
            menu.Items.Add(renameItem);

            var moveItem = new MenuFlyoutItem { Text = "移动到文件夹…" };
            moveItem.Click += async (s, args) =>
            {
                int target = await PickFolderAsync("移动文件夹到", folder);
                if (target < 0) return;
                int? parentId = target == 0 ? (int?)null : target;
                if (await FavoritesManager.Instance.MoveFolderAsync(folder, parentId))
                    RefreshFavorites();
            };
            menu.Items.Add(moveItem);

            if (string.IsNullOrEmpty(_favoritesSearchFilter))
            {
                menu.Items.Add(new MenuFlyoutSeparator());
                var moveUpItem = new MenuFlyoutItem { Text = "上移", IsEnabled = manager.CanReorderFolder(folder, -1) };
                moveUpItem.Click += async (s, args) =>
                {
                    if (await manager.ReorderFolderAsync(folder, -1)) RefreshFavorites();
                };
                menu.Items.Add(moveUpItem);

                var moveDownItem = new MenuFlyoutItem { Text = "下移", IsEnabled = manager.CanReorderFolder(folder, 1) };
                moveDownItem.Click += async (s, args) =>
                {
                    if (await manager.ReorderFolderAsync(folder, 1)) RefreshFavorites();
                };
                menu.Items.Add(moveDownItem);
                menu.Items.Add(new MenuFlyoutSeparator());
            }

            var deleteItem = new MenuFlyoutItem { Text = "删除文件夹" };
            deleteItem.Click += async (s, args) => await DeleteFolderWithConfirmAsync(folder);
            menu.Items.Add(deleteItem);
        }

        private async void NewFolderFavBtn_Click(object sender, RoutedEventArgs e)
            => await CreateFolderAsync(null);

        private async Task CreateFolderAsync(int? parentId)
        {
            string? name = await PromptTextAsync("新建文件夹", "文件夹名称", "新建文件夹");
            if (name == null) return;
            await FavoritesManager.Instance.AddFolderAsync(name, parentId);
            if (parentId.HasValue) _expandedFavoriteFolders.Add(parentId.Value);

            if (!string.IsNullOrEmpty(_favoritesSearchFilter))
            {
                // 清空搜索会触发 TextChanged 并刷新列表，让新文件夹可见
                FavoritesSearchBox.Text = "";
                return;
            }
            RefreshFavorites();
        }

        private async Task<string?> PromptTextAsync(string title, string label, string? initial)
        {
            var box = new TextBox { Text = initial ?? "", Header = label };
            var dialog = new ContentDialog
            {
                Title = title,
                Content = box,
                PrimaryButtonText = "确定",
                CloseButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            var result = await dialog.ShowAsync();
            if (result != ContentDialogResult.Primary) return null;
            string? text = box.Text?.Trim();
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }

        /// <summary>返回 -1=取消，0=根目录，&gt;0=文件夹 Id。</summary>
        private async Task<int> PickFolderAsync(string title, FavoriteFolder? movingFolder = null)
        {
            var combo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 240
            };
            combo.Items.Add(new ComboBoxItem { Content = "收藏夹（根目录）" });
            var folderIds = new List<int> { 0 };
            AddFolderPickItems(combo, folderIds, null, 0, movingFolder);
            combo.SelectedIndex = 0;

            var dialog = new ContentDialog
            {
                Title = title,
                Content = combo,
                PrimaryButtonText = "移动",
                CloseButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return -1;

            int index = combo.SelectedIndex;
            return index >= 0 && index < folderIds.Count ? folderIds[index] : 0;
        }

        private void AddFolderPickItems(ComboBox combo, List<int> folderIds,
            int? parentId, int depth, FavoriteFolder? movingFolder)
        {
            foreach (var folder in FavoritesManager.Instance.GetFolders(parentId))
            {
                if (movingFolder != null &&
                    !FavoritesManager.Instance.CanMoveFolder(movingFolder, folder.Id))
                    continue;

                combo.Items.Add(new ComboBoxItem
                {
                    Content = new TextBlock
                    {
                        Text = folder.Name,
                        Margin = new Thickness(depth * 16, 0, 0, 0)
                    }
                });
                folderIds.Add(folder.Id);
                AddFolderPickItems(combo, folderIds, folder.Id, depth + 1, movingFolder);
            }
        }

        private void ToggleFavoriteFolder(FavoriteFolder folder)
        {
            if (!_expandedFavoriteFolders.Remove(folder.Id))
                _expandedFavoriteFolders.Add(folder.Id);
            RefreshFavorites();
        }

        private async Task DeleteFolderWithConfirmAsync(FavoriteFolder folder)
        {
            var dialog = new ContentDialog
            {
                Title = "删除文件夹",
                Content = $"将删除“{folder.Name}”及其中的所有子文件夹和书签，是否继续？",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            await FavoritesManager.Instance.DeleteFolderAsync(folder);
            _expandedFavoriteFolders.Remove(folder.Id);
            RefreshFavorites();
        }

        // ---- 多选管理模式 ----
        private void ToggleManageBtn_Click(object? sender, RoutedEventArgs? e)
        {
            bool managing = FavListView.SelectionMode == ListViewSelectionMode.None;
            // 先清空选择再切换模式：删除/移动收藏后数据源已变，
            // SelectedItems 可能仍引用已移除的项，此时 Clear() 会抛
            // COMException 0x8000FFFF（E_UNEXPECTED），这里做防御。
            try
            {
                FavListView.SelectedItems.Clear();
            }
            catch (Exception ex)
            {
                Services.Diagnostics.Log($"[Hub] 清空管理选择失败: {ex.GetType().Name}: {ex.Message}");
            }
            FavListView.SelectionMode = managing ? ListViewSelectionMode.Multiple : ListViewSelectionMode.None;
            FavListView.IsItemClickEnabled = !managing;
            ManageBar.Visibility = managing ? Visibility.Visible : Visibility.Collapsed;
            UpdateManageCount();
        }

        private void ManageCancelBtn_Click(object? sender, RoutedEventArgs? e)
            => ToggleManageBtn_Click(null, null);

        private void FavListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
            => UpdateManageCount();

        private void UpdateManageCount()
        {
            if (ManageCountText == null || ManageDeleteBtn == null) return;
            int count = FavListView.SelectedItems.Count;
            ManageCountText.Text = count + " 项已选择";
            ManageDeleteBtn.IsEnabled = count > 0;
            if (ManageMoveBtn != null) ManageMoveBtn.IsEnabled = count > 0;
        }

        private async void ManageMoveBtn_Click(object sender, RoutedEventArgs e)
        {
            var selected = FavListView.SelectedItems.OfType<FavoriteRow>().ToList();
            if (selected.Count == 0) return;

            int target = await PickFolderAsync("移动所选项目到");
            if (target < 0) return;
            int? folderId = target == 0 ? (int?)null : target;

            // 先退出管理模式，再改数据源：移动会触发 Changed → RefreshFavorites，
            // 旧选择集不能跨越数据变更，否则 Clear() 可能抛 0x8000FFFF。
            ToggleManageBtn_Click(null, null);

            var items = selected.Where(r => !r.IsFolder).Select(r => r.Item).ToList();
            var folders = selected.Where(r => r.IsFolder).Select(r => r.Folder).ToList();
            int moved = 0;
            if (items.Count > 0)
                moved += await FavoritesManager.Instance.MoveItemsAsync(items, folderId);
            if (folders.Count > 0)
                moved += await FavoritesManager.Instance.MoveFoldersAsync(folders, folderId);

            if (moved == 0)
                NotificationService.ShowToast("移动收藏", "所选项目无法移动到该位置");
            else if (folderId.HasValue)
                _expandedFavoriteFolders.Add(folderId.Value);

            RefreshFavorites();
        }

        private async void ManageDeleteBtn_Click(object sender, RoutedEventArgs e)
        {
            var selected = FavListView.SelectedItems.OfType<FavoriteRow>().ToList();
            if (selected.Count == 0) return;

            // 先退出管理模式，再删除数据：删除过程中 Changed 会触发 Hub 刷新，
            // 若选择集仍存活，SelectedItems.Clear() 可能抛 COMException 0x8000FFFF。
            ToggleManageBtn_Click(null, null);

            foreach (var row in selected)
            {
                if (row.IsFolder)
                    await FavoritesManager.Instance.DeleteFolderAsync(row.Folder);
                else
                    await FavoritesManager.Instance.RemoveAsync(row.Item);
            }
            RefreshFavorites();
        }

        private void HistoryItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            if (grid == null) return;
            var hist = grid.DataContext as HistoryItem;
            if (hist == null) return;

            var menu = new MenuFlyout();
            var deleteItem = new MenuFlyoutItem { Text = "删除" };
            deleteItem.Click += (s, args) =>
            {
                _ = HistoryManager.RemoveAsync(hist);
                RefreshHistory();
            };
            menu.Items.Add(deleteItem);

            var copyLinkItem = new MenuFlyoutItem { Text = "复制链接" };
            copyLinkItem.Click += (s, args) =>
            {
                var dataPackage = new DataPackage();
                dataPackage.SetText(hist.Url);
                Clipboard.SetContent(dataPackage);
            };
            menu.Items.Add(copyLinkItem);

            menu.ShowAt(grid, e.GetPosition(grid));
        }

        private void FavListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue) return;
            var row = args.Item as FavoriteRow;
            if (row == null) return;
            args.ItemContainer.DataContext = row;

            var root = args.ItemContainer.ContentTemplateRoot as Grid;
            if (root == null) return;
            var chevron = root.FindName("ChevronText") as TextBlock;
            var icon = root.FindName("FavIcon") as FontIcon;
            var faviconImage = root.FindName("FaviconImage") as Image;
            var titleText = root.FindName("TitleText") as TextBlock;
            var urlText = root.FindName("UrlText") as TextBlock;
            var dateText = root.FindName("DateText") as TextBlock;

            root.Padding = new Thickness(12 + row.Depth * 16, 8, 12, 8);
            if (chevron != null) chevron.Foreground = MutedForegroundBrush;

            if (row.IsFolder)
            {
                var folder = row.Folder;
                int childCount = row.ChildCount;
                bool hasChildren = childCount > 0;

                if (chevron != null)
                {
                    chevron.Visibility = hasChildren ? Visibility.Visible : Visibility.Collapsed;
                    chevron.Text = row.IsExpanded ? "\uE70D" : "\uE76C";
                }
                if (icon != null)
                {
                    icon.Glyph = "\uE8B7";
                    icon.Foreground = ForegroundBrush;
                    icon.Visibility = Visibility.Visible;
                }
                if (faviconImage != null)
                {
                    faviconImage.Source = null;
                    faviconImage.Visibility = Visibility.Collapsed;
                }
                if (titleText != null)
                {
                    titleText.Text = folder.Name ?? "";
                    titleText.Foreground = ForegroundBrush;
                }
                if (urlText != null)
                {
                    urlText.Text = hasChildren ? $"{childCount} 项" : "空文件夹";
                    urlText.Foreground = MutedForegroundBrush;
                }
                if (dateText != null) dateText.Text = "";
            }
            else
            {
                var fav = row.Item;
                if (chevron != null) chevron.Visibility = Visibility.Collapsed;
                if (icon != null)
                {
                    icon.Glyph = "\uE735";
                    icon.Foreground = _favoriteGoldBrush;
                    icon.Visibility = Visibility.Visible;
                }
                if (faviconImage != null)
                {
                    faviconImage.Source = null;
                    faviconImage.Visibility = Visibility.Collapsed;
                    if (!string.IsNullOrWhiteSpace(fav.FaviconUrl))
                    {
                        try
                        {
                            faviconImage.Source = new BitmapImage(new Uri(fav.FaviconUrl));
                            faviconImage.Visibility = Visibility.Visible;
                            if (icon != null) icon.Visibility = Visibility.Collapsed;
                        }
                        catch
                        {
                            faviconImage.Visibility = Visibility.Collapsed;
                            if (icon != null) icon.Visibility = Visibility.Visible;
                        }
                    }
                }
                if (titleText != null)
                {
                    titleText.Text = fav.Title ?? "";
                    titleText.Foreground = ForegroundBrush;
                }
                if (urlText != null)
                {
                    urlText.Text = fav.Url ?? "";
                    urlText.Foreground = MutedForegroundBrush;
                }
                if (dateText != null)
                {
                    dateText.Text = !string.IsNullOrEmpty(row.SearchPath)
                        ? "位于 " + row.SearchPath
                        : (fav.AddedDate != DateTime.MinValue
                            ? fav.AddedDate.ToString("yyyy-MM-dd HH:mm")
                            : "");
                    dateText.Foreground = MutedForegroundBrush;
                }
            }
            args.Handled = true;
        }

        private void HistoryListView_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
        {
            if (args.InRecycleQueue)
            {
                args.ItemContainer.Visibility = Visibility.Visible;
                return;
            }

            if (args.Item is HistoryGroup group)
            {
                args.ItemContainer.DataContext = group;
                var headerRoot = args.ItemContainer.ContentTemplateRoot as Grid;
                if (headerRoot != null)
                {
                    if (headerRoot.FindName("ChevronText") is TextBlock chevron)
                    {
                        chevron.Text = group.IsExpanded ? "\uE70E" : "\uE76C";
                        chevron.Foreground = MutedForegroundBrush;
                    }
                    if (headerRoot.FindName("HeaderTitleText") is TextBlock titleText)
                    {
                        titleText.Text = group.HeaderText;
                        titleText.Foreground = ForegroundBrush;
                    }
                    if (headerRoot.FindName("HeaderCountText") is TextBlock countText)
                    {
                        countText.Text = group.CountText;
                        countText.Foreground = MutedForegroundBrush;
                    }
                }
                args.Handled = true;
                return;
            }

            var hist = args.Item as HistoryItem;
            if (hist == null) return;
            args.ItemContainer.DataContext = hist;

            var root = args.ItemContainer.ContentTemplateRoot as Grid;
            if (root != null)
            {
                var titleText = root.FindName("TitleText") as TextBlock;
                var urlText = root.FindName("UrlText") as TextBlock;
                var timeText = root.FindName("TimeText") as TextBlock;
                var badge = root.FindName("DomainBadge") as Border;
                var initialText = root.FindName("DomainInitialText") as TextBlock;

                string domain = GetDomain(hist.Url);
                if (titleText != null) { titleText.Text = hist.Title ?? ""; titleText.Foreground = ForegroundBrush; }
                if (urlText != null) { urlText.Text = domain; urlText.Foreground = MutedForegroundBrush; }
                if (timeText != null)
                {
                    timeText.Text = hist.VisitTime != DateTime.MinValue ? hist.VisitTime.ToString("yyyy-MM-dd HH:mm") : "";
                    timeText.Foreground = MutedForegroundBrush;
                }
                if (badge != null) badge.Background = new SolidColorBrush(GetDomainColor(domain));
                if (initialText != null) initialText.Text = GetDomainInitial(domain);
                ToolTipService.SetToolTip(root, hist.Url ?? "");
                if (_historyGroupByItem.TryGetValue(hist, out var itemGroup) && !itemGroup.IsExpanded)
                    args.ItemContainer.Visibility = Visibility.Collapsed;
            }
            args.Handled = true;
        }

        /// <summary>取域名用于历史条目第二行；去掉 www. 前缀，非绝对 URL 回退到原文。</summary>
        private static string GetDomain(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return "";
            if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
            {
                string host = uri.Host;
                if (string.IsNullOrEmpty(host)) return uri.Scheme ?? url;
                if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                    host = host.Substring(4);
                return host;
            }
            return url;
        }

        /// <summary>同一域名稳定配色（FNV-1a 哈希），色板取 Windows/Edge 常用强调色。</summary>
        private static Color GetDomainColor(string domain)
        {
            if (string.IsNullOrEmpty(domain))
                return Color.FromArgb(0xFF, 0x76, 0x76, 0x76);

            uint hash = 2166136261;
            foreach (char c in domain.ToLowerInvariant())
            {
                hash ^= c;
                hash *= 16777619;
            }

            Color[] palette =
            {
                Color.FromArgb(0xFF, 0x00, 0x78, 0xD7), // 蓝
                Color.FromArgb(0xFF, 0x10, 0x7C, 0x10), // 绿
                Color.FromArgb(0xFF, 0xC2, 0x39, 0xB3), // 品红
                Color.FromArgb(0xFF, 0xCA, 0x50, 0x10), // 橙
                Color.FromArgb(0xFF, 0x87, 0x64, 0xB8), // 紫
                Color.FromArgb(0xFF, 0x03, 0x83, 0x87), // 青
                Color.FromArgb(0xFF, 0x49, 0x82, 0x05), // 橄榄
                Color.FromArgb(0xFF, 0xC5, 0x0F, 0x1F), // 红
                Color.FromArgb(0xFF, 0x5C, 0x2E, 0x91), // 深紫
                Color.FromArgb(0xFF, 0x00, 0x5B, 0x70)  // 深青
            };
            return palette[hash % (uint)palette.Length];
        }

        private static string GetDomainInitial(string domain)
        {
            if (string.IsNullOrEmpty(domain)) return "?";
            char c = domain[0];
            return char.IsLetter(c) ? char.ToUpperInvariant(c).ToString() : "•";
        }

        private void FavListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is FavoriteRow row)
            {
                if (row.IsFolder)
                    ToggleFavoriteFolder(row.Folder);
                else
                    NavigateRequested?.Invoke(row.Item.Url);
            }
        }

        private void HistoryListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is HistoryGroup group)
                ToggleHistoryGroup(group);
            else if (e.ClickedItem is HistoryItem hist)
                NavigateRequested?.Invoke(hist.Url);
        }

        private void HistoryHeader_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var headerRoot = sender as Grid;
            if (headerRoot == null) return;
            var group = headerRoot.DataContext as HistoryGroup;
            if (group == null) return;

            var menu = new MenuFlyout();
            var toggleItem = new MenuFlyoutItem { Text = group.IsExpanded ? "折叠" : "展开" };
            toggleItem.Click += (s, args) => ToggleHistoryGroup(group);
            menu.Items.Add(toggleItem);

            var deleteGroupItem = new MenuFlyoutItem { Text = $"清除此分组 ({group.Items.Count} 项)" };
            deleteGroupItem.Click += async (s, args) =>
            {
                await HistoryManager.RemoveManyAsync(group.Items.Select(i => i.Id).ToList());
                RefreshHistory();
            };
            menu.Items.Add(deleteGroupItem);

            menu.ShowAt(headerRoot, e.GetPosition(headerRoot));
        }

        public void UpdateDownloadItem(DownloadItem item)
        {
            _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                if (!_downloadContainers.TryGetValue(item, out var container))
                {
                    LoadDownloads();
                    return;
                }
                UpdateContainer(container, item);
            });
        }

        private void UpdateContainer(Grid container, DownloadItem item)
        {
            var leftStack = container.Children[0] as StackPanel;
            if (leftStack == null) return;

            if (leftStack.Children[0] is TextBlock nameBlock)
            {
                nameBlock.Text = item.FileName;
                if (item.Deleted)
                {
                    nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                    nameBlock.Foreground = new SolidColorBrush(Colors.Gray);
                }
                else if (item.Status == DownloadStatus.Completed)
                {
                    nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.None;
                    nameBlock.Foreground = new SolidColorBrush(Colors.DodgerBlue);
                }
                else
                {
                    nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.None;
                    nameBlock.Foreground = ForegroundBrush;
                }
            }

            while (leftStack.Children.Count > 1)
                leftStack.Children.RemoveAt(1);

            if (item.Status == DownloadStatus.Completed && !item.Deleted)
            {
                leftStack.Children.Add(new TextBlock
                {
                    Text = item.FullPath,
                    FontSize = 10,
                    Foreground = MutedForegroundBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 0, 2)
                });
            }
            else if (item.Deleted)
            {
                leftStack.Children.Add(new TextBlock
                {
                    Text = "文件已删除",
                    FontSize = 11,
                    Foreground = new SolidColorBrush(Colors.Red),
                    Margin = new Thickness(0, 0, 0, 2)
                });
            }

            if (!item.Deleted && item.IsActive && item.Status != DownloadStatus.Completed && item.Status != DownloadStatus.Failed)
            {
                leftStack.Children.Add(new ProgressBar
                {
                    Maximum = 100,
                    Value = item.Progress,
                    IsIndeterminate = item.Indeterminate,
                    Height = 4,
                    Margin = new Thickness(0, 2, 0, 2)
                });
            }

            string statusText = item.StatusText;
            if (item.Status == DownloadStatus.Downloading && !item.Indeterminate) statusText += $" - {item.Progress:F1}%";
            else if (item.Status == DownloadStatus.Downloading && item.Indeterminate) statusText += " (大小未知)";
            leftStack.Children.Add(new TextBlock { Text = statusText, FontSize = 11, Foreground = MutedForegroundBrush });

            var rightStack = container.Children[1] as StackPanel;
            if (rightStack != null)
            {
                rightStack.Children.Clear();
                BuildButtonPanel(rightStack, item);
            }
        }

        private void BuildButtonPanel(StackPanel panel, DownloadItem item)
        {
            if (item.Status == DownloadStatus.Downloading)
                panel.Children.Add(CreateIconButton("\uE769", "暂停", () => { item.Pause(); UpdateDownloadItem(item); }));
            else if (item.Status == DownloadStatus.Paused)
                panel.Children.Add(CreateIconButton("\uE768", "继续", () => { item.Resume(); UpdateDownloadItem(item); }));

            if (item.IsActive && item.Status != DownloadStatus.Paused)
                panel.Children.Add(CreateIconButton("\uE711", "取消", () => { item.Cancel(); UpdateDownloadItem(item); }));

            if (item.Status == DownloadStatus.Interrupted || item.Status == DownloadStatus.Failed || item.Status == DownloadStatus.Cancelled)
                panel.Children.Add(CreateIconButton("\uE72C", "重试", () => { item.Retry(); UpdateDownloadItem(item); }));

            if (item.Status == DownloadStatus.Completed && !item.Deleted)
            {
                panel.Children.Add(CreateIconButton("\uE8E5", "打开", async () =>
                {
                    try { var f = await StorageFile.GetFileFromPathAsync(item.FullPath); await Launcher.LaunchFileAsync(f); } catch { }
                }));
                panel.Children.Add(CreateIconButton("\uE838", "文件夹", async () =>
                {
                    try { var f = await StorageFile.GetFileFromPathAsync(item.FullPath); var folder = await f.GetParentAsync(); if (folder != null) await Launcher.LaunchFolderAsync(folder); } catch { }
                }));
            }

            panel.Children.Add(CreateIconButton("\uE74D", "删除记录", async () =>
            {
                var dlg = new ContentDialog
                {
                    Title = "删除下载",
                    Content = item.IsActive ? "下载正在进行，确定取消并删除吗？" : "确定删除这条下载记录吗？",
                    PrimaryButtonText = "确定",
                    SecondaryButtonText = "取消"
                };
                PlatformCompat.SetDialogRoot(dlg, this);
                var result = await dlg.ShowAsync();
                if (result == ContentDialogResult.Primary)
                {
                    await DownloadManager.DeleteDownloadAsync(item, item.IsActive);
                    _downloadContainers.Remove(item);
                    LoadDownloads();
                }
            }));
        }

        public void LoadDownloads()
        {
            if (DownloadsStackPanel == null) return;
            DownloadsStackPanel.Children.Clear();
            _downloadContainers.Clear();

            if (!DownloadManager.CanUseSystemDownloadFolder)
            {
                DownloadsStackPanel.Children.Add(new TextBlock
                {
                    Text = "无系统下载权限，文件将保存到应用本地文件夹。可在 Windows 设置 → 隐私 → 文件系统中开启权限。",
                    FontSize = 12,
                    Foreground = new SolidColorBrush(Colors.Orange),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(4, 0, 4, 6)
                });
            }

            foreach (var item in DownloadManager.Downloads)
            {
                var container = new Grid { Margin = new Thickness(4, 6, 4, 6), HorizontalAlignment = HorizontalAlignment.Stretch };
                container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                container.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var leftStack = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
                var nameBlock = new TextBlock
                {
                    Text = item.FileName,
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    FontSize = 14,
                    Foreground = ForegroundBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    MaxWidth = 320
                };

                if (!item.Deleted && item.Status == DownloadStatus.Completed)
                {
                    nameBlock.Tapped += async (_, _) =>
                    {
                        try { var f = await StorageFile.GetFileFromPathAsync(item.FullPath); await Launcher.LaunchFileAsync(f); } catch { }
                    };
                    nameBlock.PointerEntered += (_, _) => nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.Underline;
                    nameBlock.PointerExited += (_, _) => nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.None;
                    nameBlock.Foreground = new SolidColorBrush(Colors.DodgerBlue);
                }
                else if (item.Deleted)
                {
                    nameBlock.TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough;
                    nameBlock.Foreground = new SolidColorBrush(Colors.Gray);
                }
                leftStack.Children.Add(nameBlock);

                if (item.Status == DownloadStatus.Completed && !item.Deleted)
                    leftStack.Children.Add(new TextBlock { Text = item.FullPath, FontSize = 10, Foreground = MutedForegroundBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 2) });
                else if (item.Deleted)
                    leftStack.Children.Add(new TextBlock { Text = "文件已删除", FontSize = 11, Foreground = new SolidColorBrush(Colors.Red), Margin = new Thickness(0, 0, 0, 2) });

                if (!item.Deleted && item.IsActive && item.Status != DownloadStatus.Completed && item.Status != DownloadStatus.Failed)
                    leftStack.Children.Add(new ProgressBar { Maximum = 100, Value = item.Progress, IsIndeterminate = item.Indeterminate, Height = 4, Margin = new Thickness(0, 2, 0, 2) });

                string statusText = item.StatusText;
                if (item.Status == DownloadStatus.Downloading && !item.Indeterminate) statusText += $" - {item.Progress:F1}%";
                else if (item.Status == DownloadStatus.Downloading && item.Indeterminate) statusText += " (大小未知)";
                leftStack.Children.Add(new TextBlock { Text = statusText, FontSize = 11, Foreground = MutedForegroundBrush });

                Grid.SetColumn(leftStack, 0);
                container.Children.Add(leftStack);

                var buttonsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                BuildButtonPanel(buttonsPanel, item);
                Grid.SetColumn(buttonsPanel, 1);
                container.Children.Add(buttonsPanel);

                container.RightTapped += DownloadItem_RightTapped;
                container.Tag = item;

                DownloadsStackPanel.Children.Add(container);
                _downloadContainers[item] = container;
            }

            bool empty = DownloadManager.Downloads.Count == 0;
            DownloadsContainer.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            DownloadsEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (empty)
            {
                DownloadsEmptyState.Description = DownloadManager.CanUseSystemDownloadFolder
                    ? "下载的文件会显示在这里，可随时暂停、重试或打开文件夹。"
                    : "下载的文件会显示在这里。当前无系统下载权限，文件将保存到应用本地文件夹。";
            }
        }

        private async void DownloadsEmptyState_ActionInvoked(object sender, EventArgs e)
        {
            try
            {
                var folder = await DownloadManager.GetDownloadFolderAsync();
                if (folder != null) await Launcher.LaunchFolderAsync(folder);
            }
            catch { }
        }

        private void DownloadItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            if (grid == null) return;
            var item = grid.Tag as DownloadItem;
            if (item == null) return;

            var menu = new MenuFlyout();
            var copyLinkItem = new MenuFlyoutItem { Text = "复制下载链接" };
            copyLinkItem.Click += (s, args) => { var dp = new DataPackage(); dp.SetText(item.Url); Clipboard.SetContent(dp); };
            menu.Items.Add(copyLinkItem);

            if (item.Status == DownloadStatus.Completed && !item.Deleted && File.Exists(item.FullPath))
            {
                var openItem = new MenuFlyoutItem { Text = "打开文件" };
                openItem.Click += async (s, args) => { try { var f = await StorageFile.GetFileFromPathAsync(item.FullPath); await Launcher.LaunchFileAsync(f); } catch { } };
                menu.Items.Add(openItem);
            }

            if (!item.Deleted && (item.Status == DownloadStatus.Completed || File.Exists(item.FullPath)))
            {
                var openFolderItem = new MenuFlyoutItem { Text = "打开文件夹" };
                openFolderItem.Click += async (s, args) => { try { var f = await StorageFile.GetFileFromPathAsync(item.FullPath); var folder = await f.GetParentAsync(); if (folder != null) await Launcher.LaunchFolderAsync(folder); } catch { } };
                menu.Items.Add(openFolderItem);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var deleteItem = new MenuFlyoutItem { Text = "删除记录" };
            deleteItem.Click += async (s, args) =>
            {
                await DownloadManager.DeleteDownloadAsync(item, item.IsActive);
                _downloadContainers.Remove(item);
                LoadDownloads();
            };
            menu.Items.Add(deleteItem);

            menu.ShowAt(grid, e.GetPosition(grid));
        }

        private Button CreateIconButton(string glyph, string tooltip, Action action)
        {
            var btn = new Button
            {
                Content = glyph,
                FontFamily = new FontFamily("Segoe MDL2 Assets"),
                FontSize = 14,
                Foreground = ForegroundBrush,
                Width = 28,
                Height = 28,
                Padding = new Thickness(0),
                Margin = new Thickness(0, 0, 4, 0),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0)
            };
            ToolTipService.SetToolTip(btn, tooltip);
            AutomationProperties.SetName(btn, tooltip);
            btn.Click += (_, _) => action();
            return btn;
        }

        private void HubNavView_ItemInvoked(Windows.UI.Xaml.Controls.NavigationView sender, Windows.UI.Xaml.Controls.NavigationViewItemInvokedEventArgs args)
        {
            // 17763 的 NavigationView 点击导航项时可能只更新选中态、不触发 SelectionChanged。
            // ItemInvoked 是各版本都稳定的用户点击入口，这里作为主路径。
            string? tag = NavigationViewTagHelper.ResolveInvokedTag(sender, args);
            if (tag != null)
                ShowSection(tag);
            else
                Services.Diagnostics.Log($"[Hub] ItemInvoked 未识别 item={args.InvokedItem?.GetType().Name ?? "null"} container={args.InvokedItemContainer?.GetType().Name ?? "null"}");
        }

        private void HubNavView_SelectionChanged(Windows.UI.Xaml.Controls.NavigationView sender, Windows.UI.Xaml.Controls.NavigationViewSelectionChangedEventArgs args)
        {
            string? tag = NavigationViewTagHelper.GetTag(args.SelectedItem);
            if (tag != null)
                ShowSection(tag);
        }

        /// <summary>
        /// 切换 Hub 分区。ItemInvoked 与 SelectionChanged 共用：
        /// 先到的事件负责切面板，后到的同分区事件直接忽略，避免重复刷新数据源。
        /// </summary>
        private void ShowSection(string tag, bool forceRefresh = false)
        {
            bool switched = _appliedSectionTag != tag;
            if (!switched && !forceRefresh) return;

            Services.Diagnostics.Log($"[Hub] 分区={tag} switched={switched} force={forceRefresh}");
            _appliedSectionTag = tag;
            _currentSectionTag = tag;

            if (SuppressHistory && tag == "History")
            {
                // InPrivate 模式：不加载历史列表，面板内显示提示
                FavPanel.Visibility = Visibility.Collapsed;
                HistoryPanel.Visibility = Visibility.Visible;
                ReadingPanel.Visibility = Visibility.Collapsed;
                DownloadsPanel.Visibility = Visibility.Collapsed;
                CollectionsPanel.Visibility = Visibility.Collapsed;
                HistoryToolbar.Visibility = Visibility.Collapsed;
                HistoryListView.Visibility = Visibility.Collapsed;
                HistoryEmptyState.Visibility = Visibility.Collapsed;
                InPrivateNotice.Visibility = Visibility.Visible;
                AnimateSectionEntrance(HistoryPanel);
                return;
            }

            FavPanel.Visibility = tag == "Favorites" ? Visibility.Visible : Visibility.Collapsed;
            HistoryPanel.Visibility = tag == "History" ? Visibility.Visible : Visibility.Collapsed;
            ReadingPanel.Visibility = tag == "ReadingList" ? Visibility.Visible : Visibility.Collapsed;
            DownloadsPanel.Visibility = tag == "Downloads" ? Visibility.Visible : Visibility.Collapsed;
            CollectionsPanel.Visibility = tag == "Collections" ? Visibility.Visible : Visibility.Collapsed;
            if (tag == "Favorites") RefreshFavorites();
            if (tag == "History") RefreshHistory();
            if (tag == "ReadingList") RefreshReadingList();
            if (tag == "Downloads") LoadDownloads();
            if (tag == "Collections") RefreshCollections();

            AnimateSectionEntrance(tag switch
            {
                "Favorites" => FavPanel,
                "History" => HistoryPanel,
                "ReadingList" => ReadingPanel,
                "Downloads" => DownloadsPanel,
                "Collections" => CollectionsPanel,
                _ => null
            });
        }

        /// <summary>
        /// Hub 分区切换：内容淡入 + 上移 8px（160ms）。只动应用壳层，不对网页内容做动画。
        /// </summary>
        private void AnimateSectionEntrance(FrameworkElement? panel)
        {
            if (panel == null || _suppressSectionAnimation || !_uiSettings.AnimationsEnabled) return;
            try
            {
                var transform = panel.RenderTransform as CompositeTransform;
                if (transform == null)
                {
                    transform = new CompositeTransform();
                    panel.RenderTransform = transform;
                }
                transform.TranslateY = 8;
                panel.Opacity = 0;

                var sb = new Storyboard();
                var fade = new DoubleAnimation
                {
                    From = 0,
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(160),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(fade, panel);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var slide = new DoubleAnimation
                {
                    From = 8,
                    To = 0,
                    Duration = TimeSpan.FromMilliseconds(160),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(slide, transform);
                Storyboard.SetTargetProperty(slide, "TranslateY");

                sb.Children.Add(fade);
                sb.Children.Add(slide);
                sb.Begin();
            }
            catch
            {
                panel.Opacity = 1;
            }
        }

        // ---- 稍后读（旧版 Edge 阅读列表） ----
        public void RefreshReadingList()
        {
            if (ReadingListView == null) return;
            ReadingListView.Items.Clear();
            foreach (var item in ReadingListManager.Instance.Items)
                ReadingListView.Items.Add(item);

            bool empty = ReadingListView.Items.Count == 0;
            ReadingListView.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ReadingEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ApplyThemeToReadingList();
        }

        private void ReadingEmptyState_ActionInvoked(object sender, EventArgs e)
            => CloseRequested?.Invoke();

        private void ApplyThemeToReadingList()
        {
            var fg = ForegroundBrush?.Color ?? Colors.Black;
            var muted = MutedForegroundBrush?.Color ?? Colors.DimGray;
            foreach (var container in ReadingListView.ItemsPanelRoot?.Children ?? Enumerable.Empty<DependencyObject>())
            {
                if (!(container is ListViewItem lvi) || !(lvi.Content is ReadingItem)) continue;
                var root = FindElementByName(lvi, "RootGrid");
                if (root == null) continue;
                var title = FindElementByName(root, "TitleText") as TextBlock;
                var urlText = FindElementByName(root, "UrlText") as TextBlock;
                var dateText = FindElementByName(root, "DateText") as TextBlock;
                if (title != null) title.Foreground = new SolidColorBrush(fg);
                if (urlText != null) urlText.Foreground = new SolidColorBrush(muted);
                if (dateText != null) dateText.Foreground = new SolidColorBrush(muted);
            }
        }

        private static DependencyObject? FindElementByName(DependencyObject parent, string name)
        {
            int count = Windows.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = Windows.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is FrameworkElement fe && fe.Name == name) return fe;
                var found = FindElementByName(child, name);
                if (found != null) return found;
            }
            return null;
        }

        private void ReadingListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is ReadingItem item)
            {
                NavigateRequested?.Invoke(item.Url);
                // 读完即删（阅读列表语义：一次性队列）
                _ = ReadingListManager.Instance.RemoveAsync(item);
                RefreshReadingList();
            }
        }

        private void ReadingItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            if (grid?.DataContext is ReadingItem item)
            {
                var menu = new MenuFlyout();
                var openNewTab = new MenuFlyoutItem { Text = "在新标签页打开并移除" };
                openNewTab.Click += (s, a) =>
                {
                    NavigateRequested?.Invoke(item.Url);
                    _ = ReadingListManager.Instance.RemoveAsync(item);
                    RefreshReadingList();
                };
                menu.Items.Add(openNewTab);
                var removeItem = new MenuFlyoutItem { Text = "移除" };
                removeItem.Click += async (s, a) =>
                {
                    await ReadingListManager.Instance.RemoveAsync(item);
                    RefreshReadingList();
                };
                menu.Items.Add(removeItem);
                menu.ShowAt(grid, e.GetPosition(grid));
            }
            e.Handled = true;
        }

        // ---- 集锦 ----
        private int _currentGroupId = -1;   // -1 = 分组列表视图

        public void RefreshCollections()
        {
            if (CollectionsPanel == null) return;
            if (_currentGroupId >= 0)
            {
                ShowCollectionItems(_currentGroupId);
                return;
            }
            // 分组列表视图
            CollectionGroupList.Visibility = Visibility.Visible;
            CollectionItemListContainer.Visibility = Visibility.Collapsed;
            CollectionGroupList.Children.Clear();
            foreach (var group in CollectionManager.Instance.Groups)
            {
                var count = CollectionManager.Instance.Items.Count(i => i.GroupId == group.Id);
                var btn = new Button
                {
                    Content = $"{group.Name}  ({count})",
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Colors.LightGray),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(12, 2, 12, 2),
                    FontSize = 13,
                    Tag = group
                };
                btn.Click += CollectionGroupBtn_Click;
                btn.RightTapped += CollectionGroup_RightTapped;
                AutomationProperties.SetName(btn, $"集锦分组：{group.Name}，{count} 项");
                CollectionGroupList.Children.Add(btn);
            }
            bool empty = CollectionManager.Instance.Groups.Count == 0;
            CollectionGroupList.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            CollectionsEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        }

        private void CollectionsEmptyState_ActionInvoked(object sender, EventArgs e)
            => NewCollectionGroupBtn_Click(NewCollectionGroupBtn, new RoutedEventArgs());

        private async void CollectionGroupBtn_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is CollectionGroup group)
            {
                _currentGroupId = group.Id;
                await CollectionManager.Instance.LoadItemsAsync();
                ShowCollectionItems(group.Id);
            }
        }

        private void ShowCollectionItems(int groupId)
        {
            CollectionGroupList.Visibility = Visibility.Collapsed;
            CollectionsEmptyState.Visibility = Visibility.Collapsed;
            CollectionItemListContainer.Visibility = Visibility.Visible;
            var group = CollectionManager.Instance.Groups.FirstOrDefault(g => g.Id == groupId);
            CollectionGroupNameText.Text = group?.Name ?? "";
            CollectionItemListView.Items.Clear();
            var items = CollectionManager.Instance.Items.Where(i => i.GroupId == groupId).ToList();
            foreach (var item in items)
                CollectionItemListView.Items.Add(item);
        }

        private void CollectionBackBtn_Click(object sender, RoutedEventArgs e)
        {
            _currentGroupId = -1;
            RefreshCollections();
        }

        private void CollectionItemListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is CollectionItem item && item.ItemType == CollectionItemType.Link)
                NavigateRequested?.Invoke(item.Content);
        }

        private void CollectionItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var grid = sender as Grid;
            if (grid?.DataContext is CollectionItem item)
            {
                var menu = new MenuFlyout();
                if (item.ItemType == CollectionItemType.Link)
                {
                    var openItem = new MenuFlyoutItem { Text = "在新标签页打开" };
                    openItem.Click += (s, a) => NavigateRequested?.Invoke(item.Content);
                    menu.Items.Add(openItem);
                }
                var removeItem = new MenuFlyoutItem { Text = "移除" };
                removeItem.Click += async (s, a) =>
                {
                    await CollectionManager.Instance.RemoveItemAsync(item);
                    ShowCollectionItems(_currentGroupId);
                };
                menu.Items.Add(removeItem);
                menu.ShowAt(grid, e.GetPosition(grid));
            }
            e.Handled = true;
        }

        private async void CollectionGroup_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn?.Tag is CollectionGroup group)
            {
                var menu = new MenuFlyout();
                var renameItem = new MenuFlyoutItem { Text = "重命名" };
                renameItem.Click += async (s, a) =>
                {
                    var dialog = new ContentDialog
                    {
                        Title = "重命名分组",
                        PrimaryButtonText = "确定",
                        SecondaryButtonText = "取消"
                    };
                    PlatformCompat.SetDialogRoot(dialog, this);
                    var tb = new TextBox { Text = group.Name, Margin = new Thickness(0, 8, 0, 0) };
                    dialog.Content = tb;
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        await CollectionManager.Instance.RenameGroupAsync(group, tb.Text);
                        RefreshCollections();
                    }
                };
                menu.Items.Add(renameItem);
                var deleteItem = new MenuFlyoutItem { Text = "删除分组", Foreground = new SolidColorBrush(Colors.Red) };
                deleteItem.Click += async (s, a) =>
                {
                    await CollectionManager.Instance.DeleteGroupAsync(group);
                    RefreshCollections();
                };
                menu.Items.Add(deleteItem);
                menu.ShowAt(btn, e.GetPosition(btn));
            }
            e.Handled = true;
        }

        private async void NewCollectionGroupBtn_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                Title = "新建集锦分组",
                PrimaryButtonText = "创建",
                SecondaryButtonText = "取消"
            };
            PlatformCompat.SetDialogRoot(dialog, this);
            var tb = new TextBox { PlaceholderText = "分组名称", Margin = new Thickness(0, 8, 0, 0) };
            dialog.Content = tb;
            if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(tb.Text))
            {
                await CollectionManager.Instance.AddGroupAsync(tb.Text);
                RefreshCollections();
            }
        }

        private async void ExportCollectionBtn_Click(object sender, RoutedEventArgs e)
        {
            if (_currentGroupId < 0)
            {
                NotificationService.ShowToast("导出", "请先进入一个分组再导出");
                return;
            }
            var group = CollectionManager.Instance.Groups.FirstOrDefault(g => g.Id == _currentGroupId);
            if (group == null) return;

            var picker = new FileSavePicker();
            picker.SuggestedStartLocation = PickerLocationId.DocumentsLibrary;
            picker.FileTypeChoices.Add("Markdown 文件", new List<string> { ".md" });
            picker.FileTypeChoices.Add("HTML 文件", new List<string> { ".html" });
            picker.SuggestedFileName = $"集锦_{group.Name}";
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;

            if (file.FileType == ".md")
                await CollectionManager.ExportToMarkdownAsync(group, file);
            else
                await CollectionManager.ExportToHtmlAsync(group, file);
            NotificationService.ShowToast("导出完成", file.Path);
        }
    }
}