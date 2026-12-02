using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace EdgeRebuild.Controls
{
    /// <summary>
    /// NavigationView 导航项 Tag 兼容解析。
    ///
    /// 17763 的 ItemInvoked 容器是 NavigationViewItemBase（ListViewItem），
    /// Tag 通常挂在数据项 InvokedItem 上；不同版本也可能挂在容器或容器的 Content 上。
    /// 这里统一按数据项 → 容器 → 容器 Content → Content 文本 的顺序解析，
    /// 避免 1809 上因类型/挂载位置不同而拿不到分区 Tag。
    /// </summary>
    internal static class NavigationViewTagHelper
    {
        public static string? ResolveInvokedTag(NavigationView sender, NavigationViewItemInvokedEventArgs args)
        {
            string? tag = GetTag(args.InvokedItem) ?? GetTag(args.InvokedItemContainer);
            if (tag != null) return tag;

            if (args.InvokedItemContainer is ContentControl container)
                tag = GetTag(container.Content);
            if (tag != null) return tag;

            // 再兜底：InvokedItem/容器就是 MenuItems 里的数据项时，按对象引用定位。
            int index = sender.MenuItems.IndexOf(args.InvokedItem);
            if (index < 0)
                index = sender.MenuItems.IndexOf(args.InvokedItemContainer);
            if (index >= 0 && index < sender.MenuItems.Count
                && sender.MenuItems[index] is FrameworkElement menuElement
                && menuElement.Tag is string indexTag)
                return indexTag;

            // 最后兜底：某些版本 InvokedItem 直接是 Content 字符串，或数据项的 Tag 丢失。
            string? text = args.InvokedItem as string
                ?? (args.InvokedItem as ContentControl)?.Content as string
                ?? (args.InvokedItemContainer as ContentControl)?.Content as string;
            if (text != null)
            {
                foreach (object menuItem in sender.MenuItems)
                {
                    if (menuItem is NavigationViewItem navItem
                        && navItem.Tag is string menuTag
                        && navItem.Content is string content
                        && content == text)
                        return menuTag;
                }
            }
            return null;
        }

        public static string? GetTag(object? item)
        {
            if (item is FrameworkElement element && element.Tag is string tag)
                return tag;
            if (item is ContentControl container)
                return GetTag(container.Content);
            return null;
        }
    }
}
