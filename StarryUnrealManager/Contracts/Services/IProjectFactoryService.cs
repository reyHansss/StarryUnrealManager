using StarryUnrealManager.Models;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IProjectFactoryService
    {
        Task<ProjectInfo?> CreateAsync(string uprojectPath, CancellationToken ct = default);

        /// <summary>给从 projects.json 读回的项目重新关联引擎（引擎对象不存盘）。</summary>
        Task AttachEngineAsync(ProjectInfo project, CancellationToken ct = default);
    }
}