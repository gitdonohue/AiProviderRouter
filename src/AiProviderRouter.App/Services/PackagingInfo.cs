using System.Runtime.InteropServices;

namespace AiProviderRouter.App.Services;

/// <summary>
/// Detects whether the process is running with MSIX package identity.
/// </summary>
public static class PackagingInfo
{
    private const int ErrorInsufficientBuffer = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, char[]? packageFullName);

    public static bool IsPackaged
    {
        get
        {
            try
            {
                var length = 0;
                var result = GetCurrentPackageFullName(ref length, null);
                return result == ErrorInsufficientBuffer || (result == 0 && length > 0);
            }
            catch
            {
                return false;
            }
        }
    }
}
