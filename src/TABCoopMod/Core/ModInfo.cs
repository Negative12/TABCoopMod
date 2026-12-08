using System;
using System.IO;
using System.Reflection;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Central version metadata shared across assembly attributes, networking handshakes,
    /// Steam lobby metadata, UI headers, and version-tagged log records.
    /// </summary>
    public static class ModInfo
    {
        public const string Version = "0.3.0-6p";
        public const string Tag = "v" + Version;
        public const string AssemblyVersion = "0.3.0.0";

        /// <summary>
        /// Dynamic network handshake tag carrying both TABCoopMod version and runtime environment
        /// (Vanilla returns pure Version for 100% wire compatibility; TABModLoader appends "+ModLoader-vX.Y.Z").
        /// </summary>
        public static string HandshakeVersionTag => ModLoaderCompat.BuildHandshakeVersionTag(Version);

        public static string GetBuildTimestamp()
        {
            try
            {
                string loc = typeof(ModInfo).Assembly.Location;
                if (!string.IsNullOrEmpty(loc) && File.Exists(loc))
                    return File.GetLastWriteTime(loc).ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch { }
            return "unknown";
        }
    }
}
