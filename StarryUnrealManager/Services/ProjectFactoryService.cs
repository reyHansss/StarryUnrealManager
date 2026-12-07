using System.Text.Json;
using System.Text.RegularExpressions;
using StarryUnrealManager.Contracts.Services;
using StarryUnrealManager.Models;

namespace StarryUnrealManager.Services
{
    public sealed class ProjectFactoryService : IProjectFactoryService
    {
        private readonly IEngineResolverService _resolverService;

        public ProjectFactoryService(IEngineResolverService resolverService)
        {
            _resolverService = resolverService;
        }

        public async Task<ProjectInfo?> CreateAsync(string uprojectPath, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(uprojectPath) || !File.Exists(uprojectPath))
                return null;

            var project = new ProjectInfo
            {
                ProjectPath = uprojectPath,
                ProjectDirectory = Path.GetDirectoryName(uprojectPath) ?? string.Empty,
                DisplayName = Path.GetFileNameWithoutExtension(uprojectPath),
                LastModified = File.GetLastWriteTime(uprojectPath)
            };

            // 读取 .uproject 元数据
            try
            {
                var json = await File.ReadAllTextAsync(uprojectPath, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("EngineAssociation", out var engineAssoc))
                    project.EngineAssociation = engineAssoc.GetString() ?? "";

                if (root.TryGetProperty("Description", out var desc))
                    project.Description = desc.GetString() ?? "";

                if (root.TryGetProperty("Category", out var cat))
                    project.Category = cat.GetString() ?? "";

                if (root.TryGetProperty("Modules", out var modulesEl) && modulesEl.ValueKind == JsonValueKind.Array)
                {
                    var modules = new List<ProjectModule>();
                    foreach (var m in modulesEl.EnumerateArray())
                    {
                        var mod = new ProjectModule();
                        if (m.TryGetProperty("Name", out var n)) mod.Name = n.GetString() ?? string.Empty;
                        if (m.TryGetProperty("Type", out var t)) mod.Type = t.GetString() ?? string.Empty;
                        if (m.TryGetProperty("LoadingPhase", out var lp)) mod.LoadingPhase = lp.GetString() ?? string.Empty;
                        if (m.TryGetProperty("AdditionalDependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
                        {
                            mod.AdditionalDependencies = deps.EnumerateArray()
                                .Select(x => x.GetString())
                                .Where(x => !string.IsNullOrEmpty(x))
                                .Select(x => x!)
                                .ToArray();
                        }

                        modules.Add(mod);
                    }

                    project.Modules = modules;
                }

                if (root.TryGetProperty("Plugins", out var pluginsEl) && pluginsEl.ValueKind == JsonValueKind.Array)
                {
                    var plugins = new List<ProjectPlugin>();
                    foreach (var p in pluginsEl.EnumerateArray())
                    {
                        var pl = new ProjectPlugin();
                        if (p.TryGetProperty("Name", out var n)) pl.Name = n.GetString() ?? string.Empty;
                        if (p.TryGetProperty("Enabled", out var en)) pl.Enabled = en.GetBoolean();
                        if (p.TryGetProperty("TargetAllowList", out var tal) && tal.ValueKind == JsonValueKind.Array)
                            pl.TargetAllowList = tal.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToArray();
                        if (p.TryGetProperty("SupportedTargetPlatforms", out var stp) && stp.ValueKind == JsonValueKind.Array)
                            pl.SupportedTargetPlatforms = stp.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)).Select(x => x!).ToArray();
                        plugins.Add(pl);
                    }

                    project.Plugins = plugins;
                }
            }
            catch
            {
                project.EngineAssociation ??= "未知版本";
                project.Description ??= "无法读取项目描述";
            }

            // 解析引擎（支持 GUID → 注册表 → 引擎路径 → Build.version → 版本号）
            try
            {
                if (!string.IsNullOrEmpty(project.EngineAssociation))
                {
                    var engine = await _resolverService.ResolveAsync(project.EngineAssociation, ct).ConfigureAwait(false);
                    project.AssociatedEngine = engine;

                    if (engine != null)
                    {
                        var readable = !string.IsNullOrEmpty(engine.FullVersion)
                            ? engine.FullVersion
                            : engine.Version;

                        if (!string.IsNullOrWhiteSpace(readable))
                            project.EngineAssociation = readable;
                    }
                    else
                    {
                        // 如果是 GUID 但没找到，就显示“无法解析”
                        if (Regex.IsMatch(project.EngineAssociation.Trim(), @"^\{?[0-9a-fA-F\-]{36}\}?$"))
                            project.EngineAssociation = "无法解析";
                    }

                    project.NotifyDerived();
                }
            }
            catch
            {
                /* 忽略关联异常 */
            }

            // 高频批量构建时不计算 .git 目录体积，减少加载抖动。
            project.RefreshThumbnail(includeGitStatus: false);

            return project;
        }

        public async Task AttachEngineAsync(ProjectInfo project, CancellationToken ct = default)
        {
            // 存盘的 EngineAssociation 已换成可读版本，几个引擎同版本时认不准：先按 .uproject 里原来的关联
            // （源码版是 GUID）找，认不出来再按存盘的版本找，都找不到就保持原样，界面照旧显示版本。
            try
            {
                var engine = await ReadEngineAssociationAsync(project.ProjectPath, ct).ConfigureAwait(false) is { Length: > 0 } original
                    ? await _resolverService.ResolveAsync(original, ct).ConfigureAwait(false)
                    : null;
                engine ??= await _resolverService.ResolveAsync(project.EngineAssociation, ct).ConfigureAwait(false);
                if (engine == null)
                    return;

                project.AssociatedEngine = engine;
                var readable = !string.IsNullOrEmpty(engine.FullVersion) ? engine.FullVersion : engine.Version;
                if (!string.IsNullOrWhiteSpace(readable))
                    project.EngineAssociation = readable;
                project.NotifyDerived();
            }
            catch
            {
                /* 忽略关联异常 */
            }
        }

        private static async Task<string?> ReadEngineAssociationAsync(string uprojectPath, CancellationToken ct)
        {
            try
            {
                var json = await File.ReadAllTextAsync(uprojectPath, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("EngineAssociation", out var engineAssoc) && engineAssoc.ValueKind == JsonValueKind.String
                    ? engineAssoc.GetString()
                    : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or JsonException)
            {
                return null; // 离线盘、文件被占用等
            }
        }
    }
}
