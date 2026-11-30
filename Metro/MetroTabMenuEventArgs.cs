using EdgeRebuild.Core;
using Windows.UI.Xaml;

namespace EdgeRebuild.Metro
{
    /// <summary>
    /// Metro 标签操作菜单请求：把“右键了哪个标签、菜单挂到哪个元素上”交给 MetroPage 统一建菜单，
    /// 标签条 / 底部面板 / 全屏网格三处共用同一套命令。
    /// </summary>
    public sealed class MetroTabMenuEventArgs : System.EventArgs
    {
        public MetroTabMenuEventArgs(TabViewItem item, FrameworkElement anchor)
        {
            Item = item;
            Anchor = anchor;
        }

        public TabViewItem Item { get; }

        public FrameworkElement Anchor { get; }
    }
}
