using System.Threading.Tasks;
using StarryUnrealManager.Models;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IEngineSwitchService
    {
        Task<bool> SwitchAsync(ProjectInfo project, string newEngineVersion);
    }
}