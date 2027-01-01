namespace SharedBase.Utilities;

using System;
using System.Runtime.InteropServices;
using Models;

public static class PlatformUtilities
{
    /// <summary>
    ///   Gets the current platform we run on
    /// </summary>
    /// <returns>The current platform</returns>
    public static PackagePlatform GetCurrentPlatform()
    {
        if (OperatingSystem.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ?
                PackagePlatform.LinuxArm64 :
                PackagePlatform.Linux;
        }

        if (OperatingSystem.IsWindows())
        {
            if (Environment.Is64BitOperatingSystem)
                return PackagePlatform.Windows;

            return PackagePlatform.Windows32;
        }

        if (OperatingSystem.IsMacOS())
            return PackagePlatform.Mac;

        if (OperatingSystem.IsBrowser())
            return PackagePlatform.Web;

        throw new NotSupportedException("Unknown OS to get current platform for");
    }
}
