using System;
using System.Reflection;
using HarmonyLib;
using TABCoopMod.Core;
using DXVision;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Forces ZXGameConfiguration.GrassQuality to VeryLow for everyone.
    /// ZXMapDrawer consumes a quality-dependent number of deterministic RNG draws while
    /// generating grass during InitLevel, so differing GrassQuality between peers shifts the
    /// shared deterministic RNG stream and desyncs the simulation. Forcing a single value
    /// makes the generated decoration/RNG state identical on all peers.
    /// </summary>
    [HarmonyPatch]
    public static class GrassQualityDeterminismPatch
    {
        private static bool _resolved;
        private static MethodBase _target;

        public static MethodBase TargetMethod()
        {
            if (_resolved) return _target;
            _resolved = true;
            var asm = GameBridge.GameAssembly;
            if (asm == null) return null;

            Type[] types;
            try { types = asm.GetTypes(); }
            catch (ReflectionTypeLoadException ex) { types = ex.Types; }

            Type cfg = null;
            if (types != null)
            {
                for (int i = 0; i < types.Length; i++)
                {
                    var t = types[i];
                    if (t != null && t.Name == "ZXGameConfiguration") { cfg = t; break; }
                }
            }
            if (cfg == null) return null;

            var prop = cfg.GetProperty("GrassQuality", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _target = prop != null ? prop.GetGetMethod(true) : null;
            return _target;
        }

        [HarmonyPrefix]
        public static bool Prefix(ref DXQuality4Type __result)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("TABCOOP_FORCE_GRASS_VERYLOW"), "0", StringComparison.Ordinal))
                return true;
            __result = DXQuality4Type.VeryLow;
            return false;
        }
    }
}
