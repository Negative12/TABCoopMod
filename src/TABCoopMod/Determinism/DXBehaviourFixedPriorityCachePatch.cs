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
                try
                {
                    if (DXNode.DicNodeByID.TryGetValue(closeId, out DXNode rawNode)
                        && rawNode is DXNode<TData> typedNode)
                    {
                        typedNode.Close(data);
                    }
                }
                catch when (!DXGame.IsDebuggerAttached)
                {
                }
                openNodes.Remove(closeId);
            }
            runningNodes.Clear();

            result = iARes;
            return true;
        }

        internal static IARes RunWithFixedCache(DXNode<TData> root, TData data)
        {
            if (TestHarnessConfig.OptBehFixedCache
                && data != null
                && DXBehaviourDataAccessors.IsReady
                && DXBehaviourDataAccessors.GetCurrentFixedNode(data) != null
                && TryRunCachedFixed(root, data, out IARes cachedRes))
            {
                return cachedRes;
            }
            return DXBehaviour<TData>.Run(root, data);
        }
    }

    /// <summary>
    /// Global lossless engine fix: eliminates per-tick LINQ allocations in
    /// <c>DXBehaviour&lt;ZX.Behaviours.BData&gt;.Run</c> whenever <c>data.CurrentFixedNode != null</c>.
    /// Implemented via a call-site transpiler on <c>ZX.Behaviours.ZXBehaviour.Run()</c> because
    /// <c>DXBehaviour&lt;BData&gt;.Run(DXNode&lt;BData&gt;, BData)</c> contains exception-filter IL
    /// that MonoMod's _DMDEmit cannot rewrite on Desktop CLR 4.6.
    /// Enabled by default; disable with <c>TABCOOP_OPT_BEH_FIXED_CACHE=0</c> for A/B benchmarks.
    /// </summary>
    [HarmonyPatch]
    public static class DXBehaviourFixedPriorityCachePatch
    {
        private delegate IARes RunBaseDel(object behaviour);

        private static RunBaseDel _fastRunBData;
        private static MethodInfo _targetBaseRunMethod;
        private static readonly MethodInfo RedirectMethod =
            AccessTools.Method(typeof(DXBehaviourFixedPriorityCachePatch), nameof(RunBaseWithFixedCache), new[] { typeof(object) });

        public static MethodBase TargetMethod()
        {
            try
            {
                Type tBehaviour = GameBridge.GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXBehaviour)
                    ?? AccessTools.TypeByName(ObfuscatedSymbols.Type_ZXBehaviour);
                Type tBData = GameBridge.GameAssembly?.GetType("ZX.Behaviours.BData");
                if (tBehaviour == null || tBData == null) return null;

                Type tBeh = typeof(DXBehaviour<>).MakeGenericType(tBData);
                Type tNode = typeof(DXNode<>).MakeGenericType(tBData);
                _targetBaseRunMethod = tBeh.GetMethod(
                    "Run",
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                    null,
                    Type.EmptyTypes,
                    null);

                MethodInfo mZxRun = AccessTools.DeclaredMethod(tBehaviour, "Run", Type.EmptyTypes);
                if (mZxRun != null && _targetBaseRunMethod != null)
                    _fastRunBData = CompileFastBaseRunner(tBeh, tBData, tNode);

                return mZxRun;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] DXBehaviourFixedPriorityCachePatch.TargetMethod failed: {ex.Message}");
                return null;
            }
        }

        private static RunBaseDel CompileFastBaseRunner(Type tBeh, Type tBData, Type tNode)
        {
            try
            {
                const BindingFlags BFInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                MethodInfo mGetData = tBeh.GetProperty("Data", BFInst)?.GetGetMethod(true);
                MethodInfo mGetRoot = tBeh.GetProperty("Root", BFInst)?.GetGetMethod(true);
                MethodInfo mDataInit = typeof(DXBehaviourData).GetMethod("Init", BFInst, null, Type.EmptyTypes, null);
                FieldInfo fFirstRun = tBeh.GetField("_FirstRun", BindingFlags.NonPublic | BindingFlags.Instance);
                Type tRunner = typeof(DXBehaviourFixedPriorityRunner<>).MakeGenericType(tBData);
                MethodInfo mRunWithCache = tRunner.GetMethod(
                    "RunWithFixedCache",
                    BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { tNode, tBData },
                    null);

                if (mGetData == null || mGetRoot == null || mDataInit == null || fFirstRun == null || mRunWithCache == null)
                {
                    ModLogger.Warn("[Perf] CompileFastBaseRunner missing required DXBehaviour<BData> member(s).");
                    return null;
                }

                // Exact inline replacement for DXBehaviour<BData>.Run():
                //   Data.Init();
                //   if (_FirstRun) _FirstRun = false;
                //   return DXBehaviourFixedPriorityRunner<BData>.RunWithFixedCache(Root, Data);
                var dm = new DynamicMethod(
                    "TABCoop_DXBehBaseRunWithFixedCache",
                    typeof(IARes),
                    new[] { typeof(object) },
                    typeof(DXBehaviourFixedPriorityCachePatch).Module,
                    skipVisibility: true);
                var il = dm.GetILGenerator();
                var locBeh = il.DeclareLocal(tBeh);
                var locData = il.DeclareLocal(tBData);
                var lblNotFirst = il.DefineLabel();

                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Castclass, tBeh);
                il.Emit(OpCodes.Stloc, locBeh);

                il.Emit(OpCodes.Ldloc, locBeh);
                il.Emit(OpCodes.Call, mGetData);
                il.Emit(OpCodes.Stloc, locData);

                il.Emit(OpCodes.Ldloc, locData);
                il.Emit(OpCodes.Callvirt, mDataInit);

                il.Emit(OpCodes.Ldloc, locBeh);
                il.Emit(OpCodes.Ldfld, fFirstRun);
                il.Emit(OpCodes.Brfalse_S, lblNotFirst);
                il.Emit(OpCodes.Ldloc, locBeh);
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Stfld, fFirstRun);
                il.MarkLabel(lblNotFirst);

                il.Emit(OpCodes.Ldloc, locBeh);
                il.Emit(OpCodes.Callvirt, mGetRoot);
                il.Emit(OpCodes.Ldloc, locData);
                il.Emit(OpCodes.Call, mRunWithCache);
                il.Emit(OpCodes.Ret);

                var del = (RunBaseDel)dm.CreateDelegate(typeof(RunBaseDel));
                ModLogger.Info("[Perf] Compiled DynamicMethod TABCoop_DXBehBaseRunWithFixedCache (zero-alloc fixed-node priority cache).");
                return del;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[Perf] Failed to compile TABCoop_DXBehBaseRunWithFixedCache: {ex.Message}");
                return null;
            }
        }

        public static IARes RunBaseWithFixedCache(object behaviour)
        {
            var runner = _fastRunBData;
            if (runner != null)
                return runner(behaviour);
            return _targetBaseRunMethod != null ? (IARes)_targetBaseRunMethod.Invoke(behaviour, null) : IARes.Fail;
        }

        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction inst in instructions)
            {
                if ((inst.opcode == OpCodes.Call || inst.opcode == OpCodes.Callvirt)
                    && _targetBaseRunMethod != null
                    && RedirectMethod != null
                    && Equals(inst.operand, _targetBaseRunMethod))
                {
                    yield return new CodeInstruction(OpCodes.Call, RedirectMethod)
                    {
                        labels = inst.labels,
                        blocks = inst.blocks
                    };
                    replaced++;
                }
                else
                {
                    yield return inst;
                }
            }

            if (replaced > 0)
                ModLogger.Info($"[Perf] Transpiled ZXBehaviour.Run to use fixed-priority cache (replaced={replaced}).");
            else
                ModLogger.Warn("[Perf] DXBehaviourFixedPriorityCachePatch found 0 DXBehaviour<BData>.Run() call sites in ZXBehaviour.Run.");
        }
    }
}
