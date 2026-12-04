using StarryUnrealManager.Models;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IProjectFactoryService
    {
        Task<ProjectInfo?> CreateAsync(string uprojectPath, CancellationToken ct = default);
    }
}