using System.IO;

namespace RegretPill;

internal static class LocalSetup
{
    // BepInEx constructs the GUID-based ConfigFile before calling Load().
    // Only import when no config exists under the new GUID.
    public static bool ImportPreviousConfig(string path)
    {
        if (File.Exists(path)) return false;
        var previous = Path.Combine(Path.GetDirectoryName(path)!, "com.regretpill.spt.cfg");
        if (!File.Exists(previous)) return false;
        File.Copy(previous, path, overwrite: false);
        return true;
    }
}
