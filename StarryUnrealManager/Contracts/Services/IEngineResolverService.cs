using StarryUnrealManager.Models;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IEngineResolverService
    {
        Task<UnrealEngineInfo?> ResolveAsync(string engineAssociation, CancellationToken ct = default);
    }
}