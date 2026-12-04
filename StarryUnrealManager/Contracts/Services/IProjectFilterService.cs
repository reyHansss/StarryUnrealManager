using StarryUnrealManager.Models;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Contracts.Services
{
    public interface IProjectFilterService
    {
        IEnumerable<ProjectInfo> FilterAndSort(IEnumerable<ProjectInfo> projects, ProjectFilterOptions opt);
    }
}