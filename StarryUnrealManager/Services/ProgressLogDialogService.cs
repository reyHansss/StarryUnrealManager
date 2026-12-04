// Services/ProgressLogDialog.cs
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Threading;
using Windows.ApplicationModel.DataTransfer;

namespace StarryUnrealManager.Services
{
    public sealed class ProgressLogDialogService
    {
        private readonly ContentDialog _dlg;
        private readonly ProgressBar _bar;
        private readonly TextBlock _logText;

        private readonly CancellationTokenSource _cts;
        public CancellationToken Token => _cts.Token;

        public ProgressLogDialogService(string title, XamlRoot xamlRoot)
        {
            _cts = new CancellationTokenSource();

            // 日志更新时保留滚动容器的位置，避免重新设置 TextBox.Text 把视图带回顶部。
            _logText = new TextBlock
            {
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
                FontFamily = new FontFamily("Consolas")
            };
            var logScroll = new ScrollViewer
            {
                Content = _logText,
                IsTabStop = true,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            AutomationProperties.SetName(logScroll, "输出日志");
            var logCard = new Border
            {
                Style = (Style)Application.Current.Resources["SubCardStyle"],
                MinHeight = 180,
                MaxHeight = 240,
                Child = logScroll
            };

            _bar = new ProgressBar
            {
                IsIndeterminate = true,
                Minimum = 0,
                Maximum = 100,
                Margin = new Thickness(0, 0, 0, 8)
            };

            var copyBtn = new Button { Content = "复制日志", Margin = new Thickness(0, 6, 0, 0) };
            copyBtn.Click += (_, __) =>
            {
                try
                {
                    var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                    data.SetText(_logText.Text);
                    Clipboard.SetContent(data);
                }
                catch { }
            };

            var stack = new StackPanel { Spacing = 8 };
            stack.Children.Add(_bar);
            stack.Children.Add(logCard);
            stack.Children.Add(copyBtn);

            _dlg = new ContentDialog
            {
                Title = title,
                Content = stack,
                PrimaryButtonText = "取消",
                CloseButtonText = "关闭",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = xamlRoot
            };

            _dlg.PrimaryButtonClick += (_, e) =>
            {
                e.Cancel = true;         // 不直接关闭，走取消流程
                TryCancel();
            };
        }

        public void TryCancel()
        {
            try { _cts.Cancel(); } catch { }
            AppendLine("[取消请求已发出]");
            SetIndeterminate(true);
        }

        public async System.Threading.Tasks.Task ShowAsync() => await _dlg.ShowAsync();

        public void Complete(bool success)
        {
            SetProgress(100);
            SetIndeterminate(false);
            AppendLine(success ? "[完成]" : "[失败]");
            // 取消按钮变成不可用
            _dlg.PrimaryButtonText = string.Empty;
            _dlg.IsPrimaryButtonEnabled = false;
        }

        public void AppendLine(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            if (_logText.DispatcherQueue?.HasThreadAccess == true)
            {
                _logText.Text += (_logText.Text.Length > 0 ? Environment.NewLine : string.Empty) + line;
            }
            else
            {
                _logText.DispatcherQueue?.TryEnqueue(() => AppendLine(line));
            }
        }

        public void SetProgress(int v)
        {
            if (_bar.DispatcherQueue?.HasThreadAccess == true)
            {
                _bar.IsIndeterminate = false;
                _bar.Value = Math.Clamp(v, 0, 100);
            }
            else
            {
                _bar.DispatcherQueue?.TryEnqueue(() => SetProgress(v));
            }
        }

        public void SetIndeterminate(bool b)
        {
            if (_bar.DispatcherQueue?.HasThreadAccess == true)
            {
                _bar.IsIndeterminate = b;
            }
            else
            {
                _bar.DispatcherQueue?.TryEnqueue(() => SetIndeterminate(b));
            }
        }
    }
}
