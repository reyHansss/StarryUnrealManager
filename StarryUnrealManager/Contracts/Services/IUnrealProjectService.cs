using StarryUnrealManager.Models;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IUnrealProjectService
    {
        Task LaunchProject(ProjectInfo project);
    }
}