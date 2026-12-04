using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using StarryUnrealManager.Helpers;

namespace StarryUnrealManager.Services
{
    public static class SettingsService
    {
        internal const string FabDownloadDirectoryKey = "Fab.DownloadDirectory";
        // 一键入库「全部免费」读到哪：NewOnly 只扫新上架，Full 每次扫到最后一页
        internal const string FabAllFreeScanKey = "Fab.AllFreeScan";
        // 一键入库主按钮领哪一类：LimitedTimeFree 当期限免（默认），AllFree 全部免费
        internal const string FabClaimSourceKey = "Fab.ClaimSource";

        private static readonly string Dir = ConfigBackupService.ConfigDirectory;
        private static readonly string FilePath = Path.Combine(Dir, "settings.json");
        private static readonly object _lock = new();
        private static JsonObject _json = new();

        static SettingsService()
        {
            try
            {
                Directory.CreateDirectory(Dir);
                if (File.Exists(FilePath))
                {
                    var txt = File.ReadAllText(FilePath);
                    _json = JsonNode.Parse(txt)?.AsObject() ?? new JsonObject();
                }
            }
            catch
            {
                // 配置损坏：保留损坏文件为 settings.json.bad，避免静默丢弃全部设置且无从排查。
                try
                {
                    if (File.Exists(FilePath))
                    {
                        File.Copy(FilePath, FilePath + ".bad", overwrite: true);
                    }
                }
                catch
                {
                    // 忽略备份失败
                }

                _json = new JsonObject();
            }
        }

        public static T Get<T>(string key, T defaultValue = default!)
        {
            lock (_lock)
            {
                if (_json.TryGetPropertyValue(key, out var node) && node is not null)
                {
                    try { return node.Deserialize<T>()!; } catch { }
                }
                return defaultValue;
            }
        }

        public static void Set<T>(string key, T value)
        {
            lock (_lock)
            {
                var updated = (JsonObject)_json.DeepClone();
                updated[key] = JsonSerializer.SerializeToNode(value);
                AtomicFile.WriteAllText(FilePath, updated.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                _json = updated;
            }
        }
    }
}