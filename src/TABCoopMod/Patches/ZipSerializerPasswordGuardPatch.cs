using System;
using System.Collections.Generic;
using System.IO;
using DXVision.Serialization;
using HarmonyLib;
using TABCoopMod.Core;

namespace TABCoopMod.Patches
{
    /// <summary>
    /// Guards DXVision.Serialization.ZipSerializer.ReadCrypted / WriteCrypted against global
    /// ZipSerializer.Current.Password leakage when reading non-map Steam Workshop folders or
    /// malformed custom level archives.
    ///
    /// Vanilla bug:
    ///   1. Opening the Custom Levels menu invokes ZXSteamManager.#=zq3vhyjsm7VF7PvakAQ==(), which
    ///      blindly calls ZXFileInfo.#=z0D4mh0Q=(Path.Combine(workshopFolder, "CustomLevel.TABLevel"))
    ///      for EVERY subscribed Steam Workshop item without checking File.Exists.
    ///   2. ZipSerializer.ReadCrypted mutates the static singleton _ZipSerializer.Password BEFORE
    ///      calling _ZipSerializer.Deserialize, with NO try/finally block.
    ///   3. When CustomLevel.TABLevel is missing or invalid, Deserialize retries 5x (500ms stall)
    ///      and throws, leaving ZipSerializer.Current.Password permanently non-null.
    ///   4. Subsequent unencrypted ZipSerializer.Read calls (e.g. loading unit/building .dxatlas or
    ///      .trans assets upon entering a match) hit (Password != null &amp;&amp; !entry.UsesEncryption),
    ///      throwing "Zip File Corrupted" and crashing the game to desktop.
    /// </summary>
    [HarmonyPatch(typeof(ZipSerializer), nameof(ZipSerializer.ReadCrypted), new[] { typeof(string), typeof(string) })]
    public static class ZipSerializerReadCryptedGuardPatch
    {
        [HarmonyPrefix]
        public static void Prefix(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || !File.Exists(fileName))
            {
                lock (typeof(ZipSerializer))
                {
                    if (ZipSerializer.Current != null)
                        ZipSerializer.Current.Password = null;
                }
                throw new FileNotFoundException("Encrypted archive file does not exist.", fileName ?? string.Empty);
            }
        }

        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception, string fileName)
        {
            lock (typeof(ZipSerializer))
            {
                if (ZipSerializer.Current != null && ZipSerializer.Current.Password != null)
                {
                    if (__exception != null)
                    {
                        ModLogger.Verbose($"[ZipSerializerGuard] Cleared leaked Password after ReadCrypted failure on '{fileName}': {__exception.GetType().Name}");
                    }
                    ZipSerializer.Current.Password = null;
                }
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(ZipSerializer), nameof(ZipSerializer.WriteCrypted), new[] { typeof(string), typeof(object) })]
    public static class ZipSerializerWriteCryptedSingleGuardPatch
    {
        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception)
        {
            lock (typeof(ZipSerializer))
            {
                if (ZipSerializer.Current != null)
                    ZipSerializer.Current.Password = null;
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(ZipSerializer), nameof(ZipSerializer.WriteCrypted), new[] { typeof(string), typeof(KeyValuePair<string, object>[]) })]
    public static class ZipSerializerWriteCryptedMultiGuardPatch
    {
        [HarmonyFinalizer]
        public static Exception Finalizer(Exception __exception)
        {
            lock (typeof(ZipSerializer))
            {
                if (ZipSerializer.Current != null)
                    ZipSerializer.Current.Password = null;
            }
            return __exception;
        }
    }
}
