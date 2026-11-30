using System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace EdgeRebuild.Metro
{
    /// <summary>
    /// 底部命令栏（Windows 8.1 AppBar 形态）：图标+文字平铺全宽，由 MetroPage 唤出/收起。
    /// </summary>
    public sealed partial class MetroAppBarControl : UserControl
    {
        public event Action? NewTabClicked;
        public event Action? TabsClicked;
        public event Action? MoreClicked;

        public MetroAppBarControl()
        {
            InitializeComponent();
        }

        /// <summary>命令栏“更多”按钮：供 MenuFlyout 锚定，避免菜单飘到窗口中间。</summary>
        public FrameworkElement MoreAnchor => MoreBtn;

        public void UpdateTabCount(int count) => TabCountText.Text = $"({count})";

        private void NewTabBtn_Click(object sender, RoutedEventArgs e) => NewTabClicked?.Invoke();
        private void TabsBtn_Click(object sender, RoutedEventArgs e) => TabsClicked?.Invoke();
        private void MoreBtn_Click(object sender, RoutedEventArgs e) => MoreClicked?.Invoke();
    }
}
