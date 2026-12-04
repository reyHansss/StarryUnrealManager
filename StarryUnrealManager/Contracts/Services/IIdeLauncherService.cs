using StarryUnrealManager.Models;
using System.Threading.Tasks;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IIdeLauncherService
    {
        Task LaunchAsync(ProjectInfo project);
    }
}