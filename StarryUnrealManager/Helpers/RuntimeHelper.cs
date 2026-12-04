using System.Runtime.InteropServices;
using System.Text;

namespace StarryUnrealManager.Helpers;

public class RuntimeHelper
{
#if STARRY_FIXTURE
    internal static string? FixtureProfile { get; } = Environment.GetEnvironmentVariable("STARRYUNREALMANAGER_FIXTURE_PROFILE") is { Length: > 0 } profile
        ? Path.GetFullPath(profile) : null;
#else
    internal static string? FixtureProfile => null;
#endif

    internal static string LocalApplicationData => FixtureProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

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
