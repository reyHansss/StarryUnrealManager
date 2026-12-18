using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using StarryUnrealManager.Models;
using StarryUnrealManager.Services;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace StarryUnrealManager.Views
{
    /// <summary>项目日志 / 崩溃查看器：左边列文件，右边看尾部内容。</summary>
    public static class ProjectLogDialog
    {
        /// <summary>列表和日志这一行默认的高度，拖下沿的分隔条可以调，这次打开期间保持。</summary>
        private const double DefaultLogHeight = 420;

        private const double MinLogHeight = 120;

        public static async Task ShowAsync(XamlRoot xamlRoot, ProjectInfo project)
        {
            if (project == null || string.IsNullOrWhiteSpace(project.ProjectDirectory))
            {
                return;
            }

            var entries = ProjectLogService.Enumerate(project.ProjectDirectory);

            if (entries.Count == 0)
            {
                await ShowMessageAsync(xamlRoot, "没有日志",
                    "该项目的 Saved/Logs 与 Saved/Crashes 下没有找到任何记录。" +
                    Environment.NewLine + "项目至少要用编辑器打开过一次才会生成日志。");
                return;
            }

            var listView = new ListView
            {
                SelectionMode = ListViewSelectionMode.Single,
                ItemsSource = entries.Select(e => new LogListItem(e)).ToList()
            };

            var contentBox = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas"),
                FontSize = 12,
                MinWidth = 560,
                Text = "从左侧选择一条记录查看内容。"
            };

            var scrollHost = new ScrollViewer
            {
                Content = contentBox,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };

            var openFolderButton = new Button { Content = "打开所在目录", IsEnabled = false };
            ProjectLogEntry? current = null;

            listView.SelectionChanged += async (_, _) =>
            {
                if (listView.SelectedItem is not LogListItem item)
                {
                    return;
                }

                current = item.Entry;
                openFolderButton.IsEnabled = true;
                contentBox.Text = "正在读取...";

                try
                {
                    contentBox.Text = await ProjectLogService.ReadTailAsync(item.Entry);
                }
                catch (Exception ex)
                {
                    contentBox.Text = $"(读取失败: {ex.Message})";
                    AppLogService.Error("读取项目日志失败", ex, "ProjectLog");
                }
            };

            openFolderButton.Click += (_, _) =>
            {
                if (current == null)
                {
                    return;
                }

                try
                {
                    // 目录条目直接打开；文件条目用 /select 在资源管理器里选中它。
                    if (current.IsDirectory)
                    {
                        Process.Start("explorer.exe", $"\"{current.FullPath}\"");
                    }
                    else
                    {
                        Process.Start("explorer.exe", $"/select,\"{current.FullPath}\"");
                    }
                }
                catch (Exception ex)
                {
                    AppLogService.Warn($"打开日志目录失败: {ex.Message}", "ProjectLog");
                }
            };

            // 列表最宽 300，日志区占满剩下的宽度；窗口很窄时两边对半分，日志区不会被挤成一条缝
            var body = new Grid { ColumnSpacing = 12, RowSpacing = 8 };
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MaxWidth = 300 });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // 列表和日志这一行按星号分对话框剩下的高度，但不超过拖出来的高度；行里垫一块同样高的透明占位，
            // 日志很短时也撑到这个高度。窗口太矮放不下时这一行跟着压缩，分隔条和按钮不会被挤出对话框
            var logRow = new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MaxHeight = DefaultLogHeight };
            var logSpacer = new Border { Height = DefaultLogHeight };
            body.RowDefinitions.Add(logRow);
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            body.Children.Add(logSpacer);

            var listHost = new ScrollViewer { Content = listView };
            Grid.SetColumn(listHost, 0);
            Grid.SetRow(listHost, 0);
            body.Children.Add(listHost);

            Grid.SetColumn(scrollHost, 1);
            Grid.SetRow(scrollHost, 0);
            body.Children.Add(scrollHost);

            var sizer = new LogSizer(() => logRow.ActualHeight,
                height => logRow.MaxHeight = logSpacer.Height = Math.Max(MinLogHeight, height));
            Grid.SetRow(sizer, 1);
            Grid.SetColumnSpan(sizer, 2);
            body.Children.Add(sizer);

            Grid.SetColumn(openFolderButton, 0);
            Grid.SetRow(openFolderButton, 2);
            body.Children.Add(openFolderButton);

            // 「关闭」放在这一行靠右，普通按钮宽：对话框自带的关闭按钮占底栏右半边，对话框跟着窗口变宽后会被拉得很长。
            // 没有自带按钮时对话框照样按 Esc 关闭
            var closeButton = new Button { Content = "关闭", MinWidth = 120, HorizontalAlignment = HorizontalAlignment.Right };
            Grid.SetColumn(closeButton, 1);
            Grid.SetRow(closeButton, 2);
            body.Children.Add(closeButton);

            var dialog = new ContentDialog
            {
                Title = $"{project.DisplayName} — 日志与崩溃记录",
                Content = body,
                XamlRoot = xamlRoot
            };
            closeButton.Click += (_, _) => dialog.Hide();

            // 对话框宽高都跟着窗口走，四周各留 24：日志区占满列表右边剩下的宽度，往下拖最多拖到窗口高度
            dialog.Resources["ContentDialogMinWidth"] = xamlRoot.Size.Width - 48;
            dialog.Resources["ContentDialogMaxWidth"] = xamlRoot.Size.Width - 48;
            dialog.Resources["ContentDialogMaxHeight"] = xamlRoot.Size.Height - 48;

            // 默认选中最新一条，省掉用户一次点击。
            listView.SelectedIndex = 0;

            await dialog.ShowAsync();
        }

        /// <summary>列表项：把大小/时间格式化好，ListView 直接显示 ToString()。</summary>
        private sealed class LogListItem
        {
            public LogListItem(ProjectLogEntry entry) => Entry = entry;

            public ProjectLogEntry Entry { get; }

            public override string ToString()
            {
                var prefix = Entry.Kind == ProjectLogKind.Crash ? "[崩溃] " : string.Empty;
                return $"{prefix}{Entry.DisplayName}{Environment.NewLine}" +
                       $"{Entry.LastWriteTime:yyyy-MM-dd HH:mm}  ·  {ByteSizeFormatter.Format(Entry.SizeBytes)}";
            }
        }

        /// <summary>
        /// 列表和日志下沿的分隔条：中间一个小把手，悬停时把手变深、光标变成上下箭头，按住上下拖调这一行的高矮。
        /// </summary>
        private sealed class LogSizer : Grid
        {
            private readonly Func<double> _currentHeight;
            private readonly Action<double> _resize;
            private readonly Border _grip;
            private bool _hovering;
            private bool _dragging;
            private double _startY;
            private double _startHeight;

            public LogSizer(Func<double> currentHeight, Action<double> resize)
            {
                _currentHeight = currentHeight;
                _resize = resize;

                Height = 12;
                // 透明背景让整条都接得住指针，不只是中间的把手
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                ProtectedCursor = InputSystemCursor.Create(InputSystemCursorShape.SizeNorthSouth);
                ToolTipService.SetToolTip(this, "拖动调整日志区高度");
                AutomationProperties.SetName(this, "调整日志区高度");

                // 半透明的中灰在浅色和深色主题下都看得见
                _grip = new Border
                {
                    Width = 48,
                    Height = 4,
                    CornerRadius = new CornerRadius(2),
                    Background = new SolidColorBrush(Color.FromArgb(0xFF, 0x8A, 0x8A, 0x8A)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Children.Add(_grip);
                UpdateGrip();

                PointerEntered += (_, _) =>
                {
                    _hovering = true;
                    UpdateGrip();
                };
                PointerExited += (_, _) =>
                {
                    _hovering = false;
                    UpdateGrip();
                };
                PointerPressed += (_, e) =>
                {
                    if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer))
                    {
                        return;
                    }

                    _dragging = true;
                    _startY = e.GetCurrentPoint(null).Position.Y;
                    _startHeight = _currentHeight();
                    UpdateGrip();
                    e.Handled = true;
                };
                PointerMoved += (_, e) =>
                {
                    if (!_dragging)
                    {
                        return;
                    }

                    // 对话框在窗口里上下居中，内容每高 2 DIP 下沿只往下走 1 DIP：按指针位移的两倍改高度，分隔条才跟得住指针
                    _resize(_startHeight + 2 * (e.GetCurrentPoint(null).Position.Y - _startY));
                    e.Handled = true;
                };
                PointerReleased += (_, e) =>
                {
                    if (_dragging)
                    {
                        ReleasePointerCapture(e.Pointer);
                        e.Handled = true;
                    }
                };
                PointerCaptureLost += (_, _) =>
                {
                    _dragging = false;
                    UpdateGrip();
                };
            }

            private void UpdateGrip() => _grip.Opacity = _hovering || _dragging ? 1 : 0.55;
        }

        private static async Task ShowMessageAsync(XamlRoot xamlRoot, string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = "确定",
                XamlRoot = xamlRoot
            };

            await dialog.ShowAsync();
        }
    }
}
