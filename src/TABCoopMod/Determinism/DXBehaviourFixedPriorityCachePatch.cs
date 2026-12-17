using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using DXVision;
using HarmonyLib;
using TABCoopMod.Core;
using TABCoopMod.Testing;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// Compiled zero-overhead accessors for internal <c>DXBehaviourData</c> members in DXVision.dll
    /// (cross-assembly internal access via DynamicMethod with skipVisibility=true).
    /// </summary>
    internal static class DXBehaviourDataAccessors
    {
        internal static readonly Func<DXBehaviourData, DXNode> GetCurrentFixedNode;
        internal static readonly Action<DXBehaviourData, DXNode> SetCurrentFixedNode;
        internal static readonly Func<DXBehaviourData, HashSet<uint>> GetOpenNodes;
        internal static readonly Func<DXBehaviourData, HashSet<uint>> GetRunningNodes;
        internal static readonly Func<DXBehaviourData, List<uint>> GetTempList;
        internal static readonly bool IsReady;

        static DXBehaviourDataAccessors()
        {
            try
            {
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type tData = typeof(DXBehaviourData);

                MethodInfo mGetFixed = tData.GetProperty("CurrentFixedNode", F)?.GetGetMethod(true);
                MethodInfo mSetFixed = tData.GetProperty("CurrentFixedNode", F)?.GetSetMethod(true);
                MethodInfo mGetOpen = tData.GetProperty("OpenNodes", F)?.GetGetMethod(true);
                MethodInfo mGetRun = tData.GetProperty("RunningNodes", F)?.GetGetMethod(true);
                FieldInfo fTemp = tData.GetField("_TempList", F);

                if (mGetFixed != null && mSetFixed != null && mGetOpen != null && mGetRun != null && fTemp != null)
                {
                    GetCurrentFixedNode = CompileGetter<DXNode>("TABCoop_BehGetCurFixed", mGetFixed);
                    SetCurrentFixedNode = CompileSetter<DXNode>("TABCoop_BehSetCurFixed", mSetFixed);
                    GetOpenNodes = CompileGetter<HashSet<uint>>("TABCoop_BehGetOpenNodes", mGetOpen);
                    GetRunningNodes = CompileGetter<HashSet<uint>>("TABCoop_BehGetRunningNodes", mGetRun);
                    GetTempList = CompileFieldGetter<List<uint>>("TABCoop_BehGetTempList", fTemp);
                    IsReady = GetCurrentFixedNode != null && SetCurrentFixedNode != null
                        && GetOpenNodes != null && GetRunningNodes != null && GetTempList != null;
                }
            }
            catch (Exception ex)
            {
                IsReady = false;
                ModLogger.Warn($"[Perf] DXBehaviourDataAccessors init failed: {ex.Message}");
            }
        }

        private static Func<DXBehaviourData, T> CompileGetter<T>(string name, MethodInfo method)
        {
            var dm = new DynamicMethod(name, typeof(T), new[] { typeof(DXBehaviourData) },
                typeof(DXBehaviourDataAccessors).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            return (Func<DXBehaviourData, T>)dm.CreateDelegate(typeof(Func<DXBehaviourData, T>));
        }

        private static Action<DXBehaviourData, T> CompileSetter<T>(string name, MethodInfo method)
        {
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(DXBehaviourData), typeof(T) },
                typeof(DXBehaviourDataAccessors).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            return (Action<DXBehaviourData, T>)dm.CreateDelegate(typeof(Action<DXBehaviourData, T>));
        }

        private static Func<DXBehaviourData, T> CompileFieldGetter<T>(string name, FieldInfo field)
        {
            var dm = new DynamicMethod(name, typeof(T), new[] { typeof(DXBehaviourData) },
                typeof(DXBehaviourDataAccessors).Module, skipVisibility: true);
            var il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return (Func<DXBehaviourData, T>)dm.CreateDelegate(typeof(Func<DXBehaviourData, T>));
        }
    }

    /// <summary>
    /// Helper that caches <c>DXNode&lt;TData&gt;.NodesWithHigherPriority.Where(n =&gt; n.IsFixed)</c>
    /// as a flat read-only array per immutable behaviour tree node and executes the exact
    /// fixed-node branch of <c>DXBehaviour&lt;TData&gt;.Run</c> with zero heap allocations.
    ///
    /// Vanilla <c>DXNode&lt;TData&gt;.NodesWithHigherPriority</c> recursively allocates
    /// <c>List</c>, <c>new DXNode[1]</c>, <c>.Take()</c>, <c>.Union()</c>, and <c>.Where()</c>
    /// iterators on every tick for every entity executing a fixed node (attacking zombies,
    /// firing humans/towers, waiting/animating units) even though the tree topology never mutates.
    /// </summary>
    internal static class DXBehaviourFixedPriorityRunner<TData> where TData : DXBehaviourData, new()
    {
        private static readonly ConcurrentDictionary<DXNode<TData>, DXNode<TData>[]> _fixedHigherCache =
            new ConcurrentDictionary<DXNode<TData>, DXNode<TData>[]>();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static DXNode<TData>[] GetOrBuildFixedHigherPriority(DXNode<TData> node)
        {
            if (_fixedHigherCache.TryGetValue(node, out DXNode<TData>[] cached))
                return cached;

            DXNode<TData>[] built = node.NodesWithHigherPriority
                .Where(n => n != null && n.IsFixed)
                .ToArray();
            return _fixedHigherCache.GetOrAdd(node, built);
        }

        internal static void ClearCache()
        {
            _fixedHigherCache.Clear();
        }

        /// <summary>
        /// Executes the exact vanilla <c>DXBehaviour&lt;TData&gt;.Run</c> logic when
        /// <c>data.CurrentFixedNode != null</c>, using the cached fixed-ancestor array and
        /// a zero-allocation <c>for</c> loop. Returns <c>false</c> to fall through to vanilla
        /// when <c>CurrentFixedNode == null</c> or metadata is unavailable.
        /// </summary>
        internal static bool TryRunCachedFixed(DXNode<TData> root, TData data, out IARes result)
        {
            result = IARes.Fail;
            if (data == null || !DXBehaviourDataAccessors.IsReady)
                return false;

            DXNode rawFixed = DXBehaviourDataAccessors.GetCurrentFixedNode(data);
            if (rawFixed == null)
                return false;

            DXNode<TData> fixedNode = rawFixed as DXNode<TData>;
            if (fixedNode == null)
                return false;

            DXNode<TData>[] higherFixed = GetOrBuildFixedHigherPriority(fixedNode);
            for (int i = 0; i < higherFixed.Length; i++)
            {
                IARes hiRes = higherFixed[i].Evaluate(data);
                if (hiRes != IARes.Fail)
                {
                    (DXBehaviourDataAccessors.GetCurrentFixedNode(data) as DXNode<TData>)?.Close(data);
                    result = hiRes;
                    return true;
                }
            }

            DXBehaviourDataAccessors.SetCurrentFixedNode(data, fixedNode);
            IARes iARes = fixedNode.Evaluate(data);

            List<uint> tempList = DXBehaviourDataAccessors.GetTempList(data);
            tempList.Clear();
            HashSet<uint> openNodes = DXBehaviourDataAccessors.GetOpenNodes(data);
            HashSet<uint> runningNodes = DXBehaviourDataAccessors.GetRunningNodes(data);
            foreach (uint openId in openNodes)
            {
                if (!runningNodes.Contains(openId))
                    tempList.Add(openId);
            }

            for (int idx = tempList.Count - 1; idx >= 0; idx--)
            {
                uint closeId = tempList[idx];
                if (DXNode.DicNodeByID.TryGetValue(closeId, out DXNode rawNode)
                    && rawNode is DXNode<TData> typedNode
                    && typedNode.OnClose != null)
                {
                    typedNode.OnClose(data);
                }
                openNodes.Remove(closeId);
            }
            runningNodes.Clear();

            result = iARes;
            return true;
        }
    }

    /// <summary>
    /// Global lossless engine fix: eliminates per-tick LINQ allocations in
    /// <c>DXBehaviour&lt;ZX.Behaviours.BData&gt;.Run</c> whenever <c>data.CurrentFixedNode != null</c>.
    /// Enabled by default; disable with <c>TABCOOP_OPT_BEH_FIXED_CACHE=0</c> for A/B benchmarks.
    /// </summary>
    [HarmonyPatch]
    public static class DXBehaviourFixedPriorityCachePatch
    {
        private delegate bool TryRunCachedDel(object root, DXBehaviourData data, out IARes result);

        private static TryRunCachedDel _fastRunBData;

        public static MethodBase TargetMethod()
        {
            try
            {
                Type tBData = GameBridge.GameAssembly?.GetType("ZX.Behaviours.BData");
                if (tBData == null) return null;

                Type tBeh = typeof(DXBehaviour<>).MakeGenericType(tBData);
                Type tNode = typeof(DXNode<>).MakeGenericType(tBData);
                MethodInfo mRun = tBeh.GetMethod(
                    "Run",
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { tNode, tBData },
                    null);

                if (mRun != null)
                    _fastRunBData = CompileFastRunner(tBData, tNode);

                return mRun;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] DXBehaviourFixedPriorityCachePatch.TargetMethod failed: {ex.Message}");
                return null;
            }
        }

        private static TryRunCachedDel CompileFastRunner(Type tBData, Type tNode)
        {
            try
            {
                Type tRunner = typeof(DXBehaviourFixedPriorityRunner<>).MakeGenericType(tBData);
                MethodInfo mTryRun = tRunner.GetMethod(
                    "TryRunCachedFixed",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
                if (mTryRun == null) return null;

                var dm = new DynamicMethod(
                    "TABCoop_DXBehFixedPriorityRun",
                    typeof(bool),
                    new[] { typeof(object), typeof(DXBehaviourData), typeof(IARes).MakeByRefType() },
                    typeof(DXBehaviourFixedPriorityCachePatch).Module,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, tNode);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Castclass, tBData);
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Call, mTryRun);
                il.Emit(OpCodes.Ret);

                var del = (TryRunCachedDel)dm.CreateDelegate(typeof(TryRunCachedDel));
                ModLogger.Info("[Perf] Compiled DynamicMethod TABCoop_DXBehFixedPriorityRun (zero-alloc fixed-node priority cache).");
                return del;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] Failed to compile TABCoop_DXBehFixedPriorityRun: {ex.Message}");
                return null;
            }
        }

        [HarmonyPrefix]
        public static bool Prefix(object __0, DXBehaviourData __1, ref IARes __result)
        {
            if (!TestHarnessConfig.OptBehFixedCache
                || __1 == null
                || !DXBehaviourDataAccessors.IsReady
                || DXBehaviourDataAccessors.GetCurrentFixedNode(__1) == null
                || _fastRunBData == null)
            {
                return true;
            }

            if (_fastRunBData(__0, __1, out IARes res))
            {
                __result = res;
                return false;
            }
            return true;
        }
    }
}
