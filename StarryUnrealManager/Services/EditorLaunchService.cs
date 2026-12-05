using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services
{
    public sealed class EditorLaunchService : IEditorLaunchService
    {
        private readonly IDialogService _dialog;

        public EditorLaunchService(IDialogService dialog)
        {
            _dialog = dialog;
        }

        public async Task LaunchEditorForEnginePathAsync(string engineRootPath)
        {
            if (string.IsNullOrWhiteSpace(engineRootPath))
            {
                await _dialog.ShowMessageAsync("无法启动", "引擎路径为空。");
                return;
            }

            var exePath = PathUtils.FindUnrealEditorExecutable(engineRootPath);
            if (exePath is null)
            {
                await _dialog.ShowMessageAsync(
                    "启动失败",
                    "搜索不到执行文件 可能是引擎未编译或者已损坏"
                ); // 复用你已有的 DialogService。:contentReference[oaicite:2]{index=2}
                return;
            }

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    WorkingDirectory = Path.GetDirectoryName(exePath)!,
                    UseShellExecute = true // 允许从 UI 进程直接拉起
                };
                Process.Start(psi);
            }
            catch
            {
                await _dialog.ShowMessageAsync("启动失败", "无法启动 UnrealEditor.exe，请以管理员身份或检查文件权限后重试。");
            }
        }
    }
}