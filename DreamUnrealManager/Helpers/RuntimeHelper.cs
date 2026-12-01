using System.Runtime.InteropServices;
using System.Text;

namespace DreamUnrealManager.Helpers;

public class RuntimeHelper
{
#if FAB_FIXTURE_TLS
    internal static string? FabFixtureProfile { get; } = Environment.GetEnvironmentVariable("DREAMUNREALMANAGER_FIXTURE_PROFILE");
#else
    internal static string? FabFixtureProfile => null;
#endif

    internal static string LocalApplicationData => FabFixtureProfile is { Length: > 0 } profile
        ? Path.GetFullPath(profile) : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);

    public static bool IsMSIX
    {
        get
        {
            var length = 0;

            return GetCurrentPackageFullName(ref length, null) != 15700L;
        }
    }
}
