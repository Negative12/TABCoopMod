using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using ZX;
using ZX.Commands;
using ZX.Components;
using ZX.Entities;
using ZX.GUI;

namespace TABCoopMod.Core
{
    public static partial class GameBridge
    {
        // ====================================================================
        // Public Strongly-Typed Wrapper API
        // ====================================================================

        public static DXGame ZXGameInstance => _mZXGameCurrent?.Invoke(null, null) as DXGame;
        public static DXSystem LevelSystemInstance => _mLevelSysCurrent?.Invoke(null, null) as DXSystem;
        public static DXSystem MainMenuInstance => _mMainMenuCurrent?.Invoke(null, null) as DXSystem;
        /// <summary>ZXGameState is internal; expose it as object so callers can reflect safely.</summary>
        public static object CurrentGameStateObject => _mGameStateCurrent?.Invoke(null, null);

        private static readonly Dictionary<string, PropertyInfo> _gameStatePropCache = new Dictionary<string, PropertyInfo>();

        public static object GetGameStateProperty(string name)
        {
            object gs = CurrentGameStateObject;
            if (gs == null) return null;
            if (!_gameStatePropCache.TryGetValue(name, out PropertyInfo prop))
            {
                prop = gs.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                _gameStatePropCache[name] = prop;
            }
            try { return prop?.GetValue(gs); } catch { return null; }
        }

        /// <summary>
        /// ZXLevelState is an internal type; a direct cast fails at runtime with TypeAccessException.
        /// Everything touching it must go through reflection, so it is returned as object.
        /// </summary>
        public static object CurrentLevelState => _fastCurrentLevelState != null ? _fastCurrentLevelState() : _mLevelStateCurrent?.Invoke(null, null);
        public static Type LevelStateType => _mLevelStateCurrent?.ReturnType;

        private static readonly Dictionary<string, PropertyInfo> _levelPropCache = new Dictionary<string, PropertyInfo>();

        public static PropertyInfo GetLevelProperty(string name)
        {
            if (_levelPropCache.TryGetValue(name, out var cached)) return cached;
            PropertyInfo prop = LevelStateType?.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            _levelPropCache[name] = prop;
            return prop;
        }

        public static int GetLevelInt(string name)
        {
            var prop = GetLevelProperty(name);
            var ls = CurrentLevelState;
            if (prop == null || ls == null) return 0;
            try { return Convert.ToInt32(prop.GetValue(ls)); } catch { return 0; }
        }

        public static bool SetLevelProperty(string name, object value)
        {
            var prop = GetLevelProperty(name);
            var ls = CurrentLevelState;
            if (prop == null || ls == null || !prop.CanWrite) return false;
            try { prop.SetValue(ls, value); return true; } catch { return false; }
        }

        /// <summary>
        /// Applies an integer delta to a ZXLevelState resource property (Gold/Wood/Stone/Iron/Oil)
        /// via its private setter so engine storage clamping (DXMath.Limit) is respected.
        /// </summary>
        public static bool AddLevelResourceDelta(string name, int delta)
        {
            if (delta == 0) return true;
            var prop = GetLevelProperty(name);
            var ls = CurrentLevelState;
            if (prop == null || ls == null) return false;
            var setter = prop.GetSetMethod(nonPublic: true);
            if (setter == null) return false;
            try
            {
                int cur = Convert.ToInt32(prop.GetValue(ls));
                int next = cur + delta;
                if (!string.Equals(name, "Gold", StringComparison.Ordinal) && next < 0)
                    next = 0;
                setter.Invoke(ls, new object[] { next });
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Reveals the whole map via ZXLevelState.ShowFullMap, which is OR'ed into every visibility
        /// check in ZXSystemMapLayers. Rendering-only — it does not mutate the simulation state.
        /// </summary>
        public static bool SetShowFullMap(bool on) => SetLevelProperty("ShowFullMap", on);

        private static Type _mapLayersType;
        private static FieldInfo _mapLayersCurrentField;
        private static PropertyInfo _fogEnabledProp;
        private static PropertyInfo _shadowEnabledProp;

        private static bool SetMapLayersBoolProperty(ref PropertyInfo propCache, string propName, bool on)
        {
            object inst = GetMapLayersInstance();
            if (inst == null) return false;
            if (propCache == null)
                propCache = _mapLayersType.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (propCache == null || !propCache.CanWrite) return false;
            try { propCache.SetValue(inst, on); return true; } catch { return false; }
        }

        /// <summary>Toggles ZXSystemMapLayers.FogEnabled (the global fog-of-war switch).</summary>
        public static bool SetFogEnabled(bool on) => SetMapLayersBoolProperty(ref _fogEnabledProp, "FogEnabled", on);

        /// <summary>Reads ZXSystemMapLayers.FogEnabled (defaults to true if unavailable).</summary>
        public static bool GetFogEnabled()
        {
            object inst = GetMapLayersInstance();
            if (inst == null) return true;
            if (_fogEnabledProp == null)
                _fogEnabledProp = _mapLayersType?.GetProperty("FogEnabled", BindingFlags.Public | BindingFlags.Instance);
            if (_fogEnabledProp == null || !_fogEnabledProp.CanRead) return true;
            try { return (bool)_fogEnabledProp.GetValue(inst); } catch { return true; }
        }

        /// <summary>Returns true when either ZXLevelState.ShowFullMap (e.g. TheGreatTelescope / Final Swarm) or !FogEnabled reveals the whole map.</summary>
        public static bool IsFullMapRevealed() => GetLevelStateShowFullMap() || !GetFogEnabled();

        /// <summary>Toggles ZXSystemMapLayers.ShadowEnabled (the global dynamic shadow-of-war switch).</summary>
        public static bool SetShadowEnabled(bool on) => SetMapLayersBoolProperty(ref _shadowEnabledProp, "ShadowEnabled", on);

        /// <summary>
        /// Checks whether <paramref name="key"/> matches the player's currently active game
        /// keyboard binding (Standard / WASD / Custom) for <paramref name="command"/>.
        /// </summary>
        public static bool IsKeyBoundToCommand(DXKeys key, ZXKeyboardCommand command, DXKeys fallbackKey = DXKeys.None)
        {
            if (_methodKeyboardIsKeyForCommand != null)
            {
                try
                {
                    return (bool)_methodKeyboardIsKeyForCommand.Invoke(null, new object[] { key, command });
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[GameBridge] IsKeyBoundToCommand failed for {command}: {ex.Message}");
                }
            }
            return fallbackKey != DXKeys.None && key == fallbackKey;
        }

        /// <summary>
        /// Captures the local player's 1..8 (9-slot) control groups as deterministic entity IDs
        /// before an in-game snapshot reload replaces ZXLevelState.
        /// </summary>
        public static ulong[][] CaptureSelectionGroupEntityIds()
        {
            try
            {
                object ls = CurrentLevelState;
                if (ls == null || _methodLevelStateGetSelectionGroups == null) return null;
                var groups = _methodLevelStateGetSelectionGroups.Invoke(ls, null) as IList;
                if (groups == null || groups.Count == 0) return null;

                var captured = new ulong[groups.Count][];
                for (int i = 0; i < groups.Count; i++)
                {
                    var slot = groups[i] as IEnumerable;
                    if (slot == null)
                    {
                        captured[i] = Array.Empty<ulong>();
                        continue;
                    }

                    var ids = new List<ulong>();
                    foreach (object item in slot)
                    {
                        if (item is DXEntity ent && !ent.Disposed && (ent.ID & 0x8000000000000000UL) == 0)
                            ids.Add(ent.ID);
                    }
                    captured[i] = ids.ToArray();
                }
                return captured;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] CaptureSelectionGroupEntityIds failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Restores previously captured local control-group entity IDs onto the newly loaded
        /// ZXLevelState and refreshes the bottom-left control-group HUD slots.
        /// </summary>
        public static void RestoreSelectionGroupEntityIds(ulong[][] savedGroups)
        {
            if (savedGroups == null) return;
            try
            {
                var game = ZXGameInstance;
                object ls = CurrentLevelState;
                if (game == null || ls == null || _methodLevelStateGetSelectionGroups == null) return;

                var groups = _methodLevelStateGetSelectionGroups.Invoke(ls, null) as IList;
                if (groups == null) return;

                var filter = LocalEntityControlFilter;
                int slotCount = Math.Min(savedGroups.Length, groups.Count);
                int restoredTotal = 0;
                for (int i = 0; i < slotCount; i++)
                {
                    var list = groups[i] as IList;
                    if (list == null) continue;
                    list.Clear();

                    ulong[] ids = savedGroups[i];
                    if (ids == null || ids.Length == 0) continue;

                    for (int j = 0; j < ids.Length; j++)
                    {
                        DXEntity ent = game.GetEntityByID(ids[j]);
                        // Never reference internal ZXEntity directly at runtime (CLR 4.6 TypeAccessException);
                        // check via TypeZXEntity reflection and enforce local ownership filter.
                        if (ent != null && !ent.Disposed
                            && (TypeZXEntity == null || TypeZXEntity.IsInstanceOfType(ent))
                            && IsPlayerEntity(ent)
                            && (filter == null || filter(ent))
                            && !list.Contains(ent))
                        {
                            list.Add(ent);
                            restoredTotal++;
                        }
                    }
                }

                object levelSys = LevelSystemInstance;
                if (levelSys != null && _methodLevelSysRefreshSelectionGroupsHud != null)
                {
                    _methodLevelSysRefreshSelectionGroupsHud.Invoke(levelSys, null);
                }
                ModLogger.Info($"[GameBridge] Restored {restoredTotal} entity reference(s) across {slotCount} local control-group slot(s).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RestoreSelectionGroupEntityIds failed: {ex.Message}");
            }
        }

        public static string Localize(string key) => _mLocalize != null ? (string)_mLocalize.Invoke(null, new object[] { key }) : key;
        public static string GetSavesDirectory() => (string)_mGetSavesDir?.Invoke(null, null);

        public static string CurrentGameStateName
        {
            get
            {
                try
                {
                    var gs = CurrentGameStateObject;
                    if (gs == null || _typeZXGameState == null) return null;
                    return AccessTools.Property(_typeZXGameState, "Name")?.GetValue(gs, null) as string;
                }
                catch { return null; }
            }
            set
            {
                try
                {
                    var gs = CurrentGameStateObject;
                    if (gs == null || _typeZXGameState == null) return;
                    var prop = AccessTools.Property(_typeZXGameState, "Name");
                    if (prop != null && prop.CanWrite)
                        prop.SetValue(gs, value, null);
                }
                catch { }
            }
        }

        private static MethodInfo _methodSaveTimeState;
        private static MethodInfo _methodIsSaveLoadable;
        private static FieldInfo _fieldLoadingFadeObj;
        private static FieldInfo _fieldStartupFadeActive;
        private static PropertyInfo _propCurrentGameSystem;
        private static FieldInfo _fieldGameEntities;
        private static FieldInfo _fieldGameEntitiesPerType;
        private static FieldInfo _fieldGameDicBaseTypesPerEntity;
        private static FieldInfo _fieldGameComponentsPerType;
        private static FieldInfo _fieldEntityIndex;
        private static FieldInfo _fieldBodyIndex;
        private static MethodInfo _methodFinishPhysics;
        private static Action<DXEntity, int> _fastSetEntityIndex;
        private static Action<DXPhysicBody, int> _fastSetBodyIndex;
        private static bool _sortFieldsBound;

        private static Action<TTarget, int> CompileIntFieldSetter<TTarget>(FieldInfo fi)
        {
            if (fi == null) return null;
            try
            {
                var dm = new DynamicMethod(
                    $"FastSet_{typeof(TTarget).Name}_{fi.Name}",
                    null,
                    new[] { typeof(TTarget), typeof(int) },
                    typeof(GameBridge),
                    skipVisibility: true);
                ILGenerator il = dm.GetILGenerator();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, fi);
                il.Emit(OpCodes.Ret);
                return (Action<TTarget, int>)dm.CreateDelegate(typeof(Action<TTarget, int>));
            }
            catch
            {
                return (target, value) => fi.SetValue(target, value);
            }
        }

        private static void EnsureSortFieldsBound()
        {
            if (_sortFieldsBound) return;
            _sortFieldsBound = true;
            _fieldGameEntities = AccessTools.Field(typeof(DXGame), "_Entities");
            _fieldGameEntitiesPerType = AccessTools.Field(typeof(DXGame), "_EntitiesPerType");
            _fieldGameDicBaseTypesPerEntity = AccessTools.Field(typeof(DXGame), "_DicBaseTypesPerEntity");
            _fieldGameComponentsPerType = AccessTools.Field(typeof(DXGame), "_ComponentsPerType");
            _fieldEntityIndex = AccessTools.Field(typeof(DXEntity), "_Index");
            _fieldBodyIndex = AccessTools.Field(typeof(DXPhysicBody), "_Index");
            _methodFinishPhysics = AccessTools.Method(typeof(DXPhysicWorld), "FinishPhysics");
            _fastSetEntityIndex = CompileIntFieldSetter<DXEntity>(_fieldEntityIndex);
            _fastSetBodyIndex = CompileIntFieldSetter<DXPhysicBody>(_fieldBodyIndex);
        }

        public static void WriteSaveFile(string fullFilePath)
        {
            Determinism.SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
            Determinism.ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();
            var game = _mZXGameCurrent.Invoke(null, null);
            var ls = CurrentLevelState;
            if (ls != null)
            {
                if (Sync.CoopSessionManager.IsMultiFactionActive || Sync.FactionOwnershipTracker.IsInitialized)
                    Sync.FactionOwnershipTracker.SaveToLevelScriptVariables();
                else if (Sync.FactionOwnershipTracker.IsModCreatedLevel)
                    Sync.FactionOwnershipTracker.SaveOriginMetaToLevelScriptVariables();
                if (_methodSaveTimeState == null)
                    _methodSaveTimeState = AccessTools.Method(typeof(ZXLevelState), ObfuscatedSymbols.Method_ZXLevelState_SaveTimeState);
                _methodSaveTimeState?.Invoke(ls, null);
            }
            _methodWriteSaveFile.Invoke(game, new object[] { fullFilePath });
        }

        public static bool SaveCurrentLevelAndExit(string saveName = null)
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                var gs = CurrentGameStateObject;
                if (game == null || gs == null || _methodSaveGameFlow == null)
                    return false;

                string chosenName = !string.IsNullOrWhiteSpace(saveName) ? saveName.Trim() : CurrentGameStateName;
                if (string.IsNullOrWhiteSpace(chosenName)
                    || string.Equals(chosenName, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase)
                    || IsTempSnapshotStem(chosenName))
                {
                    string orig = Sync.CoopSessionManager.HostOriginalSaveName;
                    chosenName = !string.IsNullOrWhiteSpace(orig)
                        && !string.Equals(orig, "coop_host_snapshot", StringComparison.OrdinalIgnoreCase)
                        && !IsTempSnapshotStem(orig)
                        ? orig
                        : "CoopSave_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                }
                CurrentGameStateName = chosenName;

                if (DXModalScreen.IsInModal)
                    DXModalScreen.CloseAll();

                Action onComplete = () =>
                {
                    try { ReturnToMainMenu(); }
                    catch (Exception ex) { ModLogger.Error("[GameBridge] SaveCurrentLevelAndExit ReturnToMainMenu failed", ex); }
                };

                ModLogger.InfoImmediate($"[GameBridge] Triggering vanilla SaveGameFlow('{chosenName}') and exiting to MainMenu...");
                Determinism.SwarmAlgorithmicOptManager.FlushAllKinematicBodiesToPhysics();
                Determinism.ZombieSimulationLodManager.FlushAllDormantBucketsAndRestoreMasks();
                _methodSaveGameFlow.Invoke(game, new object[] { chosenName, onComplete, false, true });
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] SaveCurrentLevelAndExit failed", ex);
                return false;
            }
        }

        public static void LoadSaveFileAndEnter(string fileNameOrPath)
        {
            var game = _mZXGameCurrent.Invoke(null, null);
            _methodLoadGameAndEnter.Invoke(game, new object[] { fileNameOrPath });
        }

        /// <summary>
        /// Checks ZXGame's own save-file validity gate (the private static bool that
        /// LoadGameAndEnter consults at its very top). A false result makes that call return
        /// silently in ~5 ms with no exception and no loading — the exact symptom we chase.
        /// </summary>
        public static bool IsSaveLoadable(string path)
        {
            try
            {
                if (_methodIsSaveLoadable == null)
                    _methodIsSaveLoadable = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_IsSaveLoadable, new[] { typeof(string) });
                if (_methodIsSaveLoadable == null) return true; // cannot check; let the engine decide
                return (bool)_methodIsSaveLoadable.Invoke(null, new object[] { path });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] IsSaveLoadable check failed: {ex.Message}");
                return true;
            }
        }

        private static MethodInfo _methodAnimate;
        private static int _kickFadeDiag;
        private static PropertyInfo _propZXGameIsLoading;

        public static bool IsGameLoading()
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null) return false;
                if (_propZXGameIsLoading == null)
                    _propZXGameIsLoading = AccessTools.Property(TypeZXGame, "IsLoading");
                return _propZXGameIsLoading != null && (bool)_propZXGameIsLoading.GetValue(game, null);
            }
            catch { return false; }
        }

        /// <summary>
        /// Advances the engine's black loading-fade DXObject by hand. LoadGameAndEnter gates the real
        /// load behind three DXAnimation fades (see ZXGame.#=zXAMaTPI=); if the scene renders the fade
        /// object but never advances its animation (unfocused/background window, no scene frames), the
        /// callback chain never fires and the level never loads. Driving the animation keeps the
        /// engine's own state machine intact instead of skipping callbacks.
        /// </summary>
        public static void KickLoadingFade(double advanceMs = 700.0)
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null) return;
                if (_fieldLoadingFadeObj == null)
                    _fieldLoadingFadeObj = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LoadingFadeObj);
                if (!(_fieldLoadingFadeObj?.GetValue(game) is DXObject fade))
                {
                    if (++_kickFadeDiag <= 5) ModLogger.Info("[GameBridge] KickLoadingFade: fade object is null.");
                    return;
                }
                bool inScene = fade.Scene != null;
                bool hasAnim = fade.Animation != null;
                if (++_kickFadeDiag <= 5)
                    ModLogger.Info($"[GameBridge] KickLoadingFade: inScene={inScene} hasAnimation={hasAnim} opacity={fade.Opacity:F2} visible={fade.Visible}.");

                if (!inScene || !hasAnim) return;
                if (_methodAnimate == null)
                    _methodAnimate = AccessTools.Method(typeof(DXObject), "Animate", new[] { typeof(double) });
                _methodAnimate?.Invoke(fade, new object[] { advanceMs });
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] KickLoadingFade failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Ensures ZXGame's fullscreen loading-fade object (#=zbvwh$ickzalV, MouseClickInteractionEnabled=true,
        /// Z=2147483642) is removed from the active scene once loading completes so it cannot swallow mouse
        /// clicks or leave a translucent overlay over the level.
        /// </summary>
        public static void ClearLoadingFadeOverlay()
        {
            try
            {
                if (IsGameLoading()) return;
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null) return;
                if (_fieldLoadingFadeObj == null)
                    _fieldLoadingFadeObj = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LoadingFadeObj);
                if (_fieldLoadingFadeObj?.GetValue(game) is DXObject fade && fade.Scene != null)
                {
                    fade.Animation = null;
                    fade.Opacity = 0f;
                    fade.Visible = false;
                    fade.RemoveFromScene();
                    ModLogger.Info("[GameBridge] Cleared lingering loading-fade overlay after level load.");
                }
                // Removing the fade object aborts its fade-out animation callback that would otherwise clear
                // StartupFadeActive (#=zTkvm$fc5hNvM); reset it explicitly so future resync loads are not gated.
                if (_fieldStartupFadeActive == null)
                    _fieldStartupFadeActive = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_StartupFadeActive);
                if (_fieldStartupFadeActive?.GetValue(game) is bool sfa && sfa)
                    _fieldStartupFadeActive.SetValue(game, false);
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ClearLoadingFadeOverlay failed: {ex.Message}");
            }
        }

        public static bool IsLoadingFadeInScene()
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null) return false;
                if (_fieldLoadingFadeObj == null)
                    _fieldLoadingFadeObj = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LoadingFadeObj);
                return _fieldLoadingFadeObj?.GetValue(game) is DXObject fade && fade.Scene != null;
            }
            catch { return false; }
        }

        public static DXSystem CurrentGameSystem
        {
            get
            {
                try
                {
                    var game = _mZXGameCurrent?.Invoke(null, null);
                    if (game == null || TypeZXGame == null) return null;
                    if (_propCurrentGameSystem == null)
                        _propCurrentGameSystem = AccessTools.Property(TypeZXGame, "CurrentGameSystem");
                    return _propCurrentGameSystem?.GetValue(game) as DXSystem;
                }
                catch { return null; }
            }
        }

        public static bool IsMainMenuReadyForInput()
        {
            try
            {
                var menu = MainMenuInstance;
                if (menu == null) return false;
                var field = AccessTools.Field(TypeZXSystemMainMenu, ObfuscatedSymbols.Field_MainMenu_ReadyForInput);
                return field != null && (bool)field.GetValue(menu);
            }
            catch { return false; }
        }

        public static bool IsStartupFadeActive()
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null);
                if (game == null) return false;
                if (_fieldStartupFadeActive == null)
                    _fieldStartupFadeActive = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_StartupFadeActive);
                return _fieldStartupFadeActive != null && (bool)_fieldStartupFadeActive.GetValue(game);
            }
            catch { return false; }
        }

        /// <summary>
        /// ZXGame.#=z9DPDdq9qP9lZ silently returns when its black loading-fade object is already in
        /// the scene (e.g. a main-menu transition still animating), so a programmatic load during a
        /// snapshot arrival becomes a no-op. Also works around vanilla LoadGameAndEnter line 229's
        /// inverted null check (`if (CurrentGameSystem == null) CurrentGameSystem.Enabled = false;`),
        /// which otherwise leaves an active ZXSystemGameLevel updating disposed CShadow scene objects
        /// after Scene.Init(Black) and throws NullReferenceException on in-level reloads.
        /// </summary>
        public static void PrepareForProgrammaticLoad()
        {
            try
            {
                if (DXModalScreen.IsInModal)
                    DXModalScreen.CloseAll();
                DisableCameraIntroAnimation();
                var game = _mZXGameCurrent?.Invoke(null, null) as DXGame;
                if (game == null) return;

                // Ensure any background DedicatedSimWorker tick finishes and releases mod entity caches
                // BEFORE tearing down entities/physics so async worker writes or delayed GC finalizers
                // never race ReadSaveFile / InitLevel / new cpSpace creation.
                Determinism.DeterministicSandboxPatches.FlushPendingAsyncTick(game);
                Determinism.DeterministicSandboxPatches.ResetAsyncTickState();

                if (_fieldLoadingFadeObj == null)
                    _fieldLoadingFadeObj = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LoadingFadeObj);
                if (_fieldLoadingFadeObj?.GetValue(game) is DXObject fade && fade.Scene != null)
                {
                    fade.RemoveFromScene();
                    ModLogger.Info("[GameBridge] Detached stale loading-fade object before programmatic load.");
                }
                if (_fieldStartupFadeActive == null)
                    _fieldStartupFadeActive = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_StartupFadeActive);
                if (_fieldStartupFadeActive?.GetValue(game) is bool staleStartupFade && staleStartupFade)
                {
                    _fieldStartupFadeActive.SetValue(game, false);
                    ModLogger.Info("[GameBridge] Cleared stale StartupFadeActive flag before programmatic load.");
                }

                if (_propCurrentGameSystem == null)
                    _propCurrentGameSystem = AccessTools.Property(TypeZXGame, "CurrentGameSystem");
                var sys = _propCurrentGameSystem?.GetValue(game) as DXSystem;
                if (sys != null)
                {
                    bool wasInLevel = TypeZXSystemGameLevel != null && TypeZXSystemGameLevel.IsInstanceOfType(sys);
                    sys.Enabled = false;
                    game.Paused = true;
                    game.PostMethods_OnStartFrame?.Clear();
                    game.PostMethods_OnFinishFrame?.Clear();
                    game.PostMethods_OnSafeLogicAndDrawing?.Clear();
                    if (wasInLevel)
                    {
                        game.ClearEntities();
                        try
                        {
                            if (DXProject.Current != null) DXEntityPool.Clear();
                            DXPool.Clear();
                        }
                        catch { }
                        Determinism.LockstepClock.ZeroGameClockForWorldReset(game);
                        ModLogger.Info("[GameBridge] Disabled active level system, cleared pools/entities, and zeroed pre-load clock before in-level reload.");
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] PrepareForProgrammaticLoad failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Clears any stuck Wait/Hourglass cursor lock left behind by interrupted async level loads
        /// or programmatic snapshot transitions so hover/click cursor updates resume normally.
        /// </summary>
        public static void ClearWaitCursor()
        {
            try
            {
                var game = _mZXGameCurrent?.Invoke(null, null) as DXGame;
                if (game == null) return;

                var fWait = AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_WaitCursorCount);
                int prevCount = 0;
                if (fWait != null)
                {
                    prevCount = (int)fWait.GetValue(game);
                    fWait.SetValue(game, 0);
                }

                bool wasLocked = game.CursorLocked;
                var mEnd = AccessTools.Method(TypeZXGame, ObfuscatedSymbols.Method_ZXGame_EndWaitCursor, Type.EmptyTypes);
                if (mEnd != null)
                {
                    mEnd.Invoke(game, null);
                }
                else
                {
                    game.CursorLocked = false;
                }

                game.CursorVisible = true;
                if (wasLocked || prevCount > 0)
                    ModLogger.Info($"[GameBridge] Cleared stuck WaitCursor (prevCount={prevCount}, wasLocked={wasLocked}).");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ClearWaitCursor failed: {ex.Message}");
            }
        }

        public static void ShowTopBanner(string message, Color color, int durationMs = 3000)
        {
            var levelSys = _mLevelSysCurrent.Invoke(null, null);
            if (levelSys != null)
            {
                _methodShowTopBanner.Invoke(levelSys, new object[] { message, color, durationMs });
            }
        }

        public static bool OpenLevelGameMenu()
        {
            try
            {
                var levelSys = _mLevelSysCurrent?.Invoke(null, null);
                if (levelSys == null || _methodLevelSysOpenGameMenu == null) return false;
                _methodLevelSysOpenGameMenu.Invoke(levelSys, null);
                return true;
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] OpenLevelGameMenu failed: {ex.Message}");
                return false;
            }
        }

        // NOTE: ZXCommand and ZXCommandTarget are internal types. Never cast to / `is`-check them here —
        // the Desktop CLR throws TypeAccessException on castclass/isinst of an inaccessible type
        // (铁律#3). All command execution paths therefore use object + reflection.
        public static object GetCommandById(int id) => _mCmdById.Invoke(null, new object[] { id });
        public static object GetCommandByName(string typeName) => _mCmdByName.Invoke(null, new object[] { typeName });

        private static Action<object, object, object> _fastCmdExec;
        private static Action<object, List<DXEntity>, object, PointF> _fastAssignGroupMove;
        private static Func<object, object> _fastGetCmdable;
        private static Func<object, object> _fastGetCurCmd;
        private static Type _fastGetCmdTargetDeclType;
        private static Func<object, object> _fastGetCmdTarget;
        private static Func<DXGame, List<DXEntity>> _fastGetGameEntities;
        private static Func<object, object> _fastGetLifeObj;
        private static Type _fastGetLifeIntDeclType;
        private static Func<object, int> _fastGetLifeInt;
        private static Func<DXEntity, bool> _fastIsEntityAlive;
        private static Type _fastGetOrdersQueuedDeclType;
        private static Func<object, IList> _fastGetOrdersQueued;
        private static Func<object> _fastCurrentLevelState;
        private static Func<bool> _fastGetShowFullMap;
        private static Action<bool> _fastSetShowFullMap;
        private static Func<int> _fastGetEnergyFree;
        private static Func<DXEntity, DXProjectImage> _fastGetPortraitImage;
        private static Action<object> _fastInvokeStructUpdateEnabled;
        private delegate void FastGetCombatAndMoveTargetsDelegate(object entity, out ulong targetEntityId, out float moveX, out float moveY);
        private static FastGetCombatAndMoveTargetsDelegate _fastGetCombatAndMoveTargets;
        private delegate bool TryGetPointFDelegate(object instance, out PointF value);
        private static TryGetPointFDelegate _fastTryGetBDataTargetPos;
        private static TryGetPointFDelegate _fastTryGetBDataLastEnemyPos;
        private static Func<object, DXEntity> _fastBDataGetOwner;
        private static Func<object, object> _fastGetEntityMovable;

        private static TryGetPointFDelegate CompileNullablePointFPropertyGetter(string dmName, Type targetType, PropertyInfo prop)
        {
            var getter = prop?.GetGetMethod(true);
            if (targetType == null || getter == null || prop.PropertyType != typeof(PointF?))
                return null;
            var mNullHasVal = typeof(PointF?).GetProperty("HasValue")?.GetGetMethod();
            var mNullGetVal = typeof(PointF?).GetMethod("GetValueOrDefault", Type.EmptyTypes);
            if (mNullHasVal == null || mNullGetVal == null)
                return null;

            var dm = new DynamicMethod(
                dmName,
                typeof(bool),
                new[] { typeof(object), typeof(PointF).MakeByRefType() },
                typeof(GameBridge).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            var locTyped = il.DeclareLocal(targetType);
            var locOptPt = il.DeclareLocal(typeof(PointF?));
            var lblEmpty = il.DefineLabel();

            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, targetType);
            il.Emit(OpCodes.Stloc, locTyped);
            il.Emit(OpCodes.Ldloc, locTyped);
            il.Emit(OpCodes.Brfalse_S, lblEmpty);

            il.Emit(OpCodes.Ldloc, locTyped);
            il.Emit(OpCodes.Callvirt, getter);
            il.Emit(OpCodes.Stloc, locOptPt);
            il.Emit(OpCodes.Ldloca_S, locOptPt);
            il.Emit(OpCodes.Call, mNullHasVal);
            il.Emit(OpCodes.Brfalse_S, lblEmpty);

            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldloca_S, locOptPt);
            il.Emit(OpCodes.Call, mNullGetVal);
            il.Emit(OpCodes.Stobj, typeof(PointF));
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Ret);

            il.MarkLabel(lblEmpty);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Initobj, typeof(PointF));
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);
            return (TryGetPointFDelegate)dm.CreateDelegate(typeof(TryGetPointFDelegate));
        }

        private static Func<object, TRet> CompileCheckedUnaryMethod<TRet>(string dmName, Type targetType, MethodInfo method)
            where TRet : class
        {
            if (targetType == null || method == null || !typeof(TRet).IsAssignableFrom(method.ReturnType))
                return null;
            var dm = new DynamicMethod(
                dmName,
                typeof(TRet),
                new[] { typeof(object) },
                typeof(GameBridge).Module,
                skipVisibility: true);
            var il = dm.GetILGenerator();
            var lblNull = il.DefineLabel();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Isinst, targetType);
            il.Emit(OpCodes.Dup);
            il.Emit(OpCodes.Brfalse_S, lblNull);
            il.Emit(OpCodes.Callvirt, method);
            il.Emit(OpCodes.Ret);
            il.MarkLabel(lblNull);
            il.Emit(OpCodes.Ret);
            return (Func<object, TRet>)dm.CreateDelegate(typeof(Func<object, TRet>));
        }

        private static void TryCompileFastCommandDelegates()
        {
            try
            {
                if (_mCmdExec != null)
                {
                    var dmExec = new DynamicMethod("TABCoop_FastCmdExec", typeof(void),
                        new[] { typeof(object), typeof(object), typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmExec.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, typeof(ZXCommand));
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Castclass, typeof(ZXEntity));
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(typeof(ZXCommandTarget).IsValueType ? OpCodes.Unbox_Any : OpCodes.Castclass, typeof(ZXCommandTarget));
                    il.Emit(OpCodes.Callvirt, _mCmdExec);
                    il.Emit(OpCodes.Ret);
                    _fastCmdExec = (Action<object, object, object>)dmExec.CreateDelegate(typeof(Action<object, object, object>));
                }

                if (_methodAssignGroupMove != null
                    && TypeZXSystemGameLevel != null
                    && _methodAssignGroupMove.GetParameters()[0].ParameterType == typeof(List<DXEntity>))
                {
                    var dmGroup = new DynamicMethod("TABCoop_FastAssignGroupMove", typeof(void),
                        new[] { typeof(object), typeof(List<DXEntity>), typeof(object), typeof(PointF) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmGroup.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, TypeZXSystemGameLevel);
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldarg_2);
                    il.Emit(OpCodes.Castclass, typeof(ZXCommand));
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Callvirt, _methodAssignGroupMove);
                    il.Emit(OpCodes.Ret);
                    _fastAssignGroupMove = (Action<object, List<DXEntity>, object, PointF>)dmGroup.CreateDelegate(
                        typeof(Action<object, List<DXEntity>, object, PointF>));
                }

                if (_mGetEntityCmd != null)
                {
                    var dmCmdable = new DynamicMethod("TABCoop_FastGetCommandable", typeof(object),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmCmdable.GetILGenerator();
                    var lblNull = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, _mGetEntityCmd.DeclaringType);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblNull);
                    il.Emit(OpCodes.Callvirt, _mGetEntityCmd);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Ret);
                    _fastGetCmdable = (Func<object, object>)dmCmdable.CreateDelegate(typeof(Func<object, object>));
                }

                if (_mCurCmd != null && _mCurCmd.DeclaringType != null)
                {
                    var dmCurCmd = new DynamicMethod("TABCoop_FastGetCurrentCommand", typeof(object),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmCurCmd.GetILGenerator();
                    var lblNull = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, _mCurCmd.DeclaringType);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblNull);
                    il.Emit(OpCodes.Callvirt, _mCurCmd);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Ret);
                    _fastGetCurCmd = (Func<object, object>)dmCurCmd.CreateDelegate(typeof(Func<object, object>));
                }

                Type ccmd = TypeCCommandable;
                var targetProp = ccmd?.GetProperty("Target", BindingFlags.Public | BindingFlags.Instance);
                var targetGetter = targetProp?.GetGetMethod(true);
                if (targetGetter != null)
                {
                    _fastGetCmdTargetDeclType = targetGetter.DeclaringType;
                    var dmTarget = new DynamicMethod("TABCoop_FastGetCmdTarget", typeof(object),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmTarget.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, _fastGetCmdTargetDeclType);
                    il.Emit(OpCodes.Callvirt, targetGetter);
                    if (targetGetter.ReturnType.IsValueType)
                        il.Emit(OpCodes.Box, targetGetter.ReturnType);
                    il.Emit(OpCodes.Ret);
                    _fastGetCmdTarget = (Func<object, object>)dmTarget.CreateDelegate(typeof(Func<object, object>));
                }

                var fEnt = typeof(DXGame).GetField("_Entities", BindingFlags.NonPublic | BindingFlags.Instance);
                if (fEnt != null && fEnt.FieldType == typeof(List<DXEntity>))
                {
                    var dmEnt = new DynamicMethod("TABCoop_FastGetGameEntities", typeof(List<DXEntity>),
                        new[] { typeof(DXGame) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmEnt.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Ldfld, fEnt);
                    il.Emit(OpCodes.Ret);
                    _fastGetGameEntities = (Func<DXGame, List<DXEntity>>)dmEnt.CreateDelegate(typeof(Func<DXGame, List<DXEntity>>));
                }

                if (_mGetEntityLife != null)
                {
                    var dmLifeObj = new DynamicMethod("TABCoop_FastGetLifeObj", typeof(object),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmLifeObj.GetILGenerator();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Castclass, _mGetEntityLife.DeclaringType);
                    il.Emit(OpCodes.Callvirt, _mGetEntityLife);
                    il.Emit(OpCodes.Ret);
                    _fastGetLifeObj = (Func<object, object>)dmLifeObj.CreateDelegate(typeof(Func<object, object>));

                    var lifeGetter = _mGetEntityLife.ReturnType?.GetProperty("Life", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                    if (lifeGetter != null && lifeGetter.ReturnType == typeof(int))
                    {
                        _fastGetLifeIntDeclType = lifeGetter.DeclaringType;
                        var dmLifeInt = new DynamicMethod("TABCoop_FastGetLifeInt", typeof(int),
                            new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilI = dmLifeInt.GetILGenerator();
                        ilI.Emit(OpCodes.Ldarg_0);
                        ilI.Emit(OpCodes.Castclass, _fastGetLifeIntDeclType);
                        ilI.Emit(OpCodes.Callvirt, lifeGetter);
                        ilI.Emit(OpCodes.Ret);
                        _fastGetLifeInt = (Func<object, int>)dmLifeInt.CreateDelegate(typeof(Func<object, int>));
                    }

                    var aliveGetter = _mGetEntityLife.ReturnType?.GetProperty("IsAlive", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                    if (aliveGetter != null && aliveGetter.ReturnType == typeof(bool))
                    {
                        var dmAlive = new DynamicMethod("TABCoop_FastIsEntityAlive", typeof(bool),
                            new[] { typeof(DXEntity) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilA = dmAlive.GetILGenerator();
                        var lblAliveTrue = ilA.DefineLabel();
                        ilA.Emit(OpCodes.Ldarg_0);
                        ilA.Emit(OpCodes.Isinst, _mGetEntityLife.DeclaringType);
                        ilA.Emit(OpCodes.Dup);
                        ilA.Emit(OpCodes.Brfalse_S, lblAliveTrue);
                        ilA.Emit(OpCodes.Callvirt, _mGetEntityLife);
                        ilA.Emit(OpCodes.Dup);
                        ilA.Emit(OpCodes.Brfalse_S, lblAliveTrue);
                        ilA.Emit(OpCodes.Callvirt, aliveGetter);
                        ilA.Emit(OpCodes.Ret);
                        ilA.MarkLabel(lblAliveTrue);
                        ilA.Emit(OpCodes.Pop);
                        ilA.Emit(OpCodes.Ldc_I4_1);
                        ilA.Emit(OpCodes.Ret);
                        _fastIsEntityAlive = (Func<DXEntity, bool>)dmAlive.CreateDelegate(typeof(Func<DXEntity, bool>));
                    }
                }

                var ordersGetter = ccmd?.GetProperty("OrdersQueued", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                if (ordersGetter != null && typeof(IList).IsAssignableFrom(ordersGetter.ReturnType))
                {
                    _fastGetOrdersQueuedDeclType = ordersGetter.DeclaringType;
                    var dmOrders = new DynamicMethod("TABCoop_FastGetOrdersQueued", typeof(IList),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var il = dmOrders.GetILGenerator();
                    var lblNull = il.DefineLabel();
                    il.Emit(OpCodes.Ldarg_0);
                    il.Emit(OpCodes.Isinst, _fastGetOrdersQueuedDeclType);
                    il.Emit(OpCodes.Dup);
                    il.Emit(OpCodes.Brfalse_S, lblNull);
                    il.Emit(OpCodes.Callvirt, ordersGetter);
                    il.Emit(OpCodes.Ret);
                    il.MarkLabel(lblNull);
                    il.Emit(OpCodes.Ret);
                    _fastGetOrdersQueued = (Func<object, IList>)dmOrders.CreateDelegate(typeof(Func<object, IList>));
                }

                if (_mLevelStateCurrent != null)
                {
                    var dmLsCur = new DynamicMethod("TABCoop_FastCurrentLevelState", typeof(object),
                        Type.EmptyTypes, typeof(GameBridge).Module, skipVisibility: true);
                    var ilLs = dmLsCur.GetILGenerator();
                    ilLs.Emit(OpCodes.Call, _mLevelStateCurrent);
                    ilLs.Emit(OpCodes.Ret);
                    _fastCurrentLevelState = (Func<object>)dmLsCur.CreateDelegate(typeof(Func<object>));

                    var getShowFullMap = _pLsShowFullMap?.GetGetMethod(true);
                    if (getShowFullMap != null && getShowFullMap.ReturnType == typeof(bool))
                    {
                        var dmGetShow = new DynamicMethod("TABCoop_FastGetShowFullMap", typeof(bool),
                            Type.EmptyTypes, typeof(GameBridge).Module, skipVisibility: true);
                        var ilG = dmGetShow.GetILGenerator();
                        var lblNull = ilG.DefineLabel();
                        ilG.Emit(OpCodes.Call, _mLevelStateCurrent);
                        ilG.Emit(OpCodes.Dup);
                        ilG.Emit(OpCodes.Brfalse_S, lblNull);
                        ilG.Emit(OpCodes.Callvirt, getShowFullMap);
                        ilG.Emit(OpCodes.Ret);
                        ilG.MarkLabel(lblNull);
                        ilG.Emit(OpCodes.Pop);
                        ilG.Emit(OpCodes.Ldc_I4_0);
                        ilG.Emit(OpCodes.Ret);
                        _fastGetShowFullMap = (Func<bool>)dmGetShow.CreateDelegate(typeof(Func<bool>));
                    }

                    var setShowFullMap = _pLsShowFullMap?.GetSetMethod(true);
                    if (setShowFullMap != null)
                    {
                        var dmSetShow = new DynamicMethod("TABCoop_FastSetShowFullMap", typeof(void),
                            new[] { typeof(bool) }, typeof(GameBridge).Module, skipVisibility: true);
                        var ilS = dmSetShow.GetILGenerator();
                        var lblNull = ilS.DefineLabel();
                        ilS.Emit(OpCodes.Call, _mLevelStateCurrent);
                        ilS.Emit(OpCodes.Dup);
                        ilS.Emit(OpCodes.Brfalse_S, lblNull);
                        ilS.Emit(OpCodes.Ldarg_0);
                        ilS.Emit(OpCodes.Callvirt, setShowFullMap);
                        ilS.Emit(OpCodes.Ret);
                        ilS.MarkLabel(lblNull);
                        ilS.Emit(OpCodes.Pop);
                        ilS.Emit(OpCodes.Ret);
                        _fastSetShowFullMap = (Action<bool>)dmSetShow.CreateDelegate(typeof(Action<bool>));
                    }

                    Type lsRetType = _mLevelStateCurrent.ReturnType;
                    var mEnergyFree = lsRetType != null ? AccessTools.Method(lsRetType, ObfuscatedSymbols.Method_ZXLevelState_AvailEnergy, Type.EmptyTypes) : null;
                    if (mEnergyFree != null && mEnergyFree.ReturnType == typeof(int))
                    {
                        var dmEf = new DynamicMethod("TABCoop_FastGetEnergyFree", typeof(int),
                            Type.EmptyTypes, typeof(GameBridge).Module, skipVisibility: true);
                        var ilE = dmEf.GetILGenerator();
                        var lblNull = ilE.DefineLabel();
                        ilE.Emit(OpCodes.Call, _mLevelStateCurrent);
                        ilE.Emit(OpCodes.Dup);
                        ilE.Emit(OpCodes.Brfalse_S, lblNull);
                        ilE.Emit(OpCodes.Callvirt, mEnergyFree);
                        ilE.Emit(OpCodes.Ret);
                        ilE.MarkLabel(lblNull);
                        ilE.Emit(OpCodes.Pop);
                        ilE.Emit(OpCodes.Ldc_I4_0);
                        ilE.Emit(OpCodes.Ret);
                        _fastGetEnergyFree = (Func<int>)dmEf.CreateDelegate(typeof(Func<int>));
                    }
                }

                if (_mEntityGetPortraitImage != null && _mEntityGetPortraitImage.DeclaringType != null
                    && typeof(DXProjectImage).IsAssignableFrom(_mEntityGetPortraitImage.ReturnType))
                {
                    var dmPort = new DynamicMethod("TABCoop_FastGetPortraitImage", typeof(DXProjectImage),
                        new[] { typeof(DXEntity) }, typeof(GameBridge).Module, skipVisibility: true);
                    var ilP = dmPort.GetILGenerator();
                    var lblNull = ilP.DefineLabel();
                    ilP.Emit(OpCodes.Ldarg_0);
                    ilP.Emit(OpCodes.Isinst, _mEntityGetPortraitImage.DeclaringType);
                    ilP.Emit(OpCodes.Dup);
                    ilP.Emit(OpCodes.Brfalse_S, lblNull);
                    ilP.Emit(OpCodes.Callvirt, _mEntityGetPortraitImage);
                    ilP.Emit(OpCodes.Ret);
                    ilP.MarkLabel(lblNull);
                    ilP.Emit(OpCodes.Ret);
                    _fastGetPortraitImage = (Func<DXEntity, DXProjectImage>)dmPort.CreateDelegate(typeof(Func<DXEntity, DXProjectImage>));
                }

                if (_methodStructureUpdateEnabled != null && _methodStructureUpdateEnabled.DeclaringType != null)
                {
                    var dmUpd = new DynamicMethod("TABCoop_FastInvokeStructUpdateEnabled", typeof(void),
                        new[] { typeof(object) }, typeof(GameBridge).Module, skipVisibility: true);
                    var ilU = dmUpd.GetILGenerator();
                    var lblNull = ilU.DefineLabel();
                    ilU.Emit(OpCodes.Ldarg_0);
                    ilU.Emit(OpCodes.Isinst, _methodStructureUpdateEnabled.DeclaringType);
                    ilU.Emit(OpCodes.Dup);
                    ilU.Emit(OpCodes.Brfalse_S, lblNull);
                    ilU.Emit(OpCodes.Callvirt, _methodStructureUpdateEnabled);
                    ilU.Emit(OpCodes.Ret);
                    ilU.MarkLabel(lblNull);
                    ilU.Emit(OpCodes.Pop);
                    ilU.Emit(OpCodes.Ret);
                    _fastInvokeStructUpdateEnabled = (Action<object>)dmUpd.CreateDelegate(typeof(Action<object>));
                }

                if (_mGetEntityBehaviour != null && _mGetEntityMovable != null && _typeBData != null && _fieldBDataTargetRef != null && _propMovableTargetPosProp != null)
                {
                    Type tCBeh = _mGetEntityBehaviour.ReturnType;
                    var mGetBeh = tCBeh?.GetProperty("Behaviour", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                    var mGetData = mGetBeh?.ReturnType?.GetProperty("Data", BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy)?.GetGetMethod(true);
                    var mGetRefId = _fieldBDataTargetRef.FieldType.GetProperty("IDEntity", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                    var mGetMoveTarget = _propMovableTargetPosProp.GetGetMethod(true);
                    var mNullHasVal = typeof(PointF?).GetProperty("HasValue")?.GetGetMethod();
                    var mNullGetVal = typeof(PointF?).GetMethod("GetValueOrDefault", Type.EmptyTypes);
                    var mPtX = typeof(PointF).GetProperty("X")?.GetGetMethod();
                    var mPtY = typeof(PointF).GetProperty("Y")?.GetGetMethod();

                    if (mGetBeh != null && mGetData != null && mGetRefId != null && mGetMoveTarget != null
                        && mNullHasVal != null && mNullGetVal != null && mPtX != null && mPtY != null)
                    {
                        var dmTgt = new DynamicMethod(
                            "TABCoop_FastGetCombatAndMoveTargets",
                            typeof(void),
                            new[] { typeof(object), typeof(ulong).MakeByRefType(), typeof(float).MakeByRefType(), typeof(float).MakeByRefType() },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dmTgt.GetILGenerator();
                        var locZx = il.DeclareLocal(typeof(ZXEntity));
                        var locCBeh = il.DeclareLocal(tCBeh);
                        var locBeh = il.DeclareLocal(mGetBeh.ReturnType);
                        var locBData = il.DeclareLocal(_typeBData);
                        var locMov = il.DeclareLocal(_mGetEntityMovable.ReturnType);
                        var locOptPt = il.DeclareLocal(typeof(PointF?));
                        var locPt = il.DeclareLocal(typeof(PointF));
                        var lblMovable = il.DefineLabel();
                        var lblRet = il.DefineLabel();

                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stind_I8);
                        il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Ldc_R4, float.NaN); il.Emit(OpCodes.Stind_R4);
                        il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Ldc_R4, float.NaN); il.Emit(OpCodes.Stind_R4);

                        il.Emit(OpCodes.Ldarg_0);
                        il.Emit(OpCodes.Isinst, typeof(ZXEntity));
                        il.Emit(OpCodes.Stloc, locZx);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Brfalse, lblRet);

                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, _mGetEntityBehaviour);
                        il.Emit(OpCodes.Stloc, locCBeh);
                        il.Emit(OpCodes.Ldloc, locCBeh);
                        il.Emit(OpCodes.Brfalse, lblMovable);

                        il.Emit(OpCodes.Ldloc, locCBeh);
                        il.Emit(OpCodes.Callvirt, mGetBeh);
                        il.Emit(OpCodes.Stloc, locBeh);
                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Brfalse, lblMovable);

                        il.Emit(OpCodes.Ldloc, locBeh);
                        il.Emit(OpCodes.Callvirt, mGetData);
                        if (!_typeBData.IsAssignableFrom(mGetData.ReturnType))
                            il.Emit(OpCodes.Isinst, _typeBData);
                        il.Emit(OpCodes.Stloc, locBData);
                        il.Emit(OpCodes.Ldloc, locBData);
                        il.Emit(OpCodes.Brfalse, lblMovable);

                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locBData);
                        if (_fieldBDataTargetRef.FieldType.IsValueType)
                        {
                            il.Emit(OpCodes.Ldflda, _fieldBDataTargetRef);
                            il.Emit(OpCodes.Call, mGetRefId);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldfld, _fieldBDataTargetRef);
                            il.Emit(OpCodes.Dup);
                            var lblHasRef = il.DefineLabel();
                            il.Emit(OpCodes.Brtrue, lblHasRef);
                            il.Emit(OpCodes.Pop);
                            il.Emit(OpCodes.Pop);
                            il.Emit(OpCodes.Br, lblMovable);
                            il.MarkLabel(lblHasRef);
                            il.Emit(OpCodes.Callvirt, mGetRefId);
                        }
                        il.Emit(OpCodes.Stind_I8);

                        il.MarkLabel(lblMovable);
                        il.Emit(OpCodes.Ldloc, locZx);
                        il.Emit(OpCodes.Callvirt, _mGetEntityMovable);
                        il.Emit(OpCodes.Stloc, locMov);
                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Brfalse, lblRet);

                        il.Emit(OpCodes.Ldloc, locMov);
                        il.Emit(OpCodes.Callvirt, mGetMoveTarget);
                        il.Emit(OpCodes.Stloc, locOptPt);
                        il.Emit(OpCodes.Ldloca, locOptPt);
                        il.Emit(OpCodes.Call, mNullHasVal);
                        il.Emit(OpCodes.Brfalse, lblRet);

                        il.Emit(OpCodes.Ldloca, locOptPt);
                        il.Emit(OpCodes.Call, mNullGetVal);
                        il.Emit(OpCodes.Stloc, locPt);
                        il.Emit(OpCodes.Ldarg_2);
                        il.Emit(OpCodes.Ldloca, locPt);
                        il.Emit(OpCodes.Call, mPtX);
                        il.Emit(OpCodes.Stind_R4);
                        il.Emit(OpCodes.Ldarg_3);
                        il.Emit(OpCodes.Ldloca, locPt);
                        il.Emit(OpCodes.Call, mPtY);
                        il.Emit(OpCodes.Stind_R4);

                        il.MarkLabel(lblRet);
                        il.Emit(OpCodes.Ret);

                        _fastGetCombatAndMoveTargets = (FastGetCombatAndMoveTargetsDelegate)dmTgt.CreateDelegate(typeof(FastGetCombatAndMoveTargetsDelegate));
                    }
                }

                _fastTryGetBDataTargetPos = CompileNullablePointFPropertyGetter("TABCoop_TryGetBDataTargetPos", _typeBData, _propBDataTargetPos);
                _fastTryGetBDataLastEnemyPos = CompileNullablePointFPropertyGetter("TABCoop_TryGetBDataLastEnemyPos", _typeBData, _propBDataLastEnemy);
                _fastBDataGetOwner = CompileCheckedUnaryMethod<DXEntity>("TABCoop_FastBDataGetOwner", _typeBData, _methodBDataGetOwner);
                _fastGetEntityMovable = CompileCheckedUnaryMethod<object>("TABCoop_FastGetEntityMovable", _mGetEntityMovable?.DeclaringType, _mGetEntityMovable);

                ModLogger.Info("[Perf] Compiled DynamicMethods for fast command replay & state hashing.");
            }
            catch (Exception ex)
            {
                _fastCmdExec = null;
                _fastAssignGroupMove = null;
                _fastGetCmdable = null;
                _fastGetCurCmd = null;
                _fastGetCmdTarget = null;
                _fastGetCmdTargetDeclType = null;
                _fastGetGameEntities = null;
                _fastGetLifeObj = null;
                _fastGetLifeIntDeclType = null;
                _fastGetLifeInt = null;
                _fastIsEntityAlive = null;
                _fastGetOrdersQueuedDeclType = null;
                _fastGetOrdersQueued = null;
                _fastCurrentLevelState = null;
                _fastGetShowFullMap = null;
                _fastSetShowFullMap = null;
                _fastGetEnergyFree = null;
                _fastGetPortraitImage = null;
                _fastInvokeStructUpdateEnabled = null;
                _fastGetCombatAndMoveTargets = null;
                _fastTryGetBDataTargetPos = null;
                _fastTryGetBDataLastEnemyPos = null;
                _fastBDataGetOwner = null;
                _fastGetEntityMovable = null;
                ModLogger.Warn($"[Perf] TryCompileFastCommandDelegates failed (falling back to reflection): {ex.Message}");
            }
        }

        public static List<DXEntity> GetEntitiesList(DXGame game)
        {
            if (game == null || _fastGetGameEntities == null) return null;
            try { return _fastGetGameEntities(game); } catch { return null; }
        }

        public static bool IsZombieType(Type type) => type != null && _typeZombie != null && _typeZombie.IsAssignableFrom(type);

        public static bool IsBossZombieType(Type type) =>
            type != null && ((TypeZombieGiant != null && TypeZombieGiant.IsAssignableFrom(type))
                          || (TypeZombieMutant != null && TypeZombieMutant.IsAssignableFrom(type)));

        public static bool IsColonistType(Type type) => type != null && TypeColonist != null && TypeColonist.IsAssignableFrom(type);

        public static bool IsStructureType(Type type) => type != null && TypeStructure != null && TypeStructure.IsAssignableFrom(type);

        private static void ApplyImmediateCommandableState(object cmd, object executor, object target)
        {
            try
            {
                object cmdable = GetCommandableObject(executor);
                if (cmdable == null)
                    return;

                // Mirror vanilla OnSceneRightClick ordering: assign CurrentCommand first (which cleanly cancels any
                // previous continuous command and sets ShouldUpdateCommand=false), then write _Target so
                // ZXBehaviour's Interact node sees both Target.Entity and Target.Position.
                _mSetCurrentCmd?.Invoke(cmdable, new[] { cmd });

                if (target != null && _fieldCmdTarget != null)
                {
                    if (TypeZXCommandTarget != null && target.GetType() == TypeZXCommandTarget)
                    {
                        UnpackCommandTarget(target, out ulong tgtId, out PointF pos, out SizeF size, out PointF origin);
                        if (pos == PointF.Empty && tgtId != 0UL)
                        {
                            DXEntity tgtEnt = DXGame.Current?.GetEntityByID(tgtId);
                            if (tgtEnt != null && !tgtEnt.Disposed)
                            {
                                pos = DXWorldGrid.PointFromCell_Center(tgtEnt.Cell);
                                target = CreateCommandTarget(pos, size, origin, tgtId);
                            }
                        }
                    }
                    _fieldCmdTarget.SetValue(cmdable, target);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] ApplyImmediateCommandableState failed: {ex.Message}");
            }
        }

        public static void ExecuteCommandOnEntity(object cmd, object executor, object target)
        {
            // ZX.Commands.Interact inherits ProgressType=Inmediate (BuildingTime==0) so vanilla
            // ZXCommand.Execute leaves CCommandable.Command and Target untouched, expecting
            // OnSceneRightClick to have pre-assigned them. Restore them here before replay.
            if (TypeInteract != null && cmd != null && TypeInteract.IsInstanceOfType(cmd) && executor != null)
                ApplyImmediateCommandableState(cmd, executor, target);

            if (_fastCmdExec != null)
            {
                _fastCmdExec(cmd, executor, target);
                return;
            }
            _mCmdExec.Invoke(cmd, new object[] { executor, target });
        }

        public static void AssignGroupMoveTargets(List<DXEntity> entities, object cmd, PointF destination)
        {
            var levelSys = _mLevelSysCurrent.Invoke(null, null);
            if (levelSys != null)
            {
                if (_fastAssignGroupMove != null)
                {
                    _fastAssignGroupMove(levelSys, entities, cmd, destination);
                    return;
                }
                var param0Type = _methodAssignGroupMove.GetParameters()[0].ParameterType;
                if (param0Type == typeof(List<DXEntity>))
                {
                    _methodAssignGroupMove.Invoke(levelSys, new object[] { entities, cmd, destination });
                    return;
                }
                var converted = (System.Collections.IList)Activator.CreateInstance(param0Type);
                if (entities != null && TypeZXEntity != null)
                {
                    for (int i = 0; i < entities.Count; i++)
                    {
                        var ent = entities[i];
                        if (ent != null && TypeZXEntity.IsInstanceOfType(ent))
                            converted.Add(ent);
                    }
                }
                _methodAssignGroupMove.Invoke(levelSys, new object[] { converted, cmd, destination });
            }
        }

        public static object PlaceBuilding(object builder, object target, Type buildingType, bool isBonus = false, bool instant = false, DXEntityTemplate template = null)
        {
            return _methodPlaceBuilding.Invoke(null, new object[] { builder, target, buildingType, isBonus, instant, template });
        }

        public static CSelectable GetSelectable(this ZXEntity entity) => (CSelectable)_mGetEntitySel.Invoke(entity, null);
        public static CLife GetLife(this ZXEntity entity) => (CLife)_mGetEntityLife.Invoke(entity, null);

        public static object GetCurrentCommandObject(object commandable)
        {
            if (commandable == null) return null;
            if (_fastGetCurCmd != null) return _fastGetCurCmd(commandable);
            return _mCurCmd?.Invoke(commandable, null);
        }
        public static void CancelCurrentOrderObject(object commandable) => _mCancelCur?.Invoke(commandable, null);
        public static bool TryCancelQueueSlotObject(object commandable, int slotIndex)
        {
            if (commandable == null || slotIndex < 0 || _mCancelSlot == null)
                return false;

            IList orders = GetOrdersQueued(commandable);
            if (orders == null)
                return false;

            lock (orders)
            {
                if (slotIndex >= orders.Count)
                    return false;
                _mCancelSlot.Invoke(commandable, new object[] { slotIndex });
                return true;
            }
        }

        public static void CancelQueueSlotObject(object commandable, int slotIndex)
        {
            TryCancelQueueSlotObject(commandable, slotIndex);
        }

        private static PropertyInfo _propSelectedSetData;

        public static object GetLocallySelectedList()
        {
            return _fieldSelectedList?.GetValue(null);
        }

        internal static IEnumerable EnumerateSelectedComponents()
        {
            object setObj = _fieldSelectedList?.GetValue(null);
            if (setObj == null) return Array.Empty<object>();
            if (_propSelectedSetData == null)
                _propSelectedSetData = setObj.GetType().GetProperty("Data", BindingFlags.Public | BindingFlags.Instance);
            return (_propSelectedSetData?.GetValue(setObj, null) as IEnumerable) ?? Array.Empty<object>();
        }

        public static ZXEntity GetPrimarySelectedEntity() => (ZXEntity)_mPrimarySel.Invoke(null, null);
        public static void UnselectAllLocal() => _mUnselectAll.Invoke(null, null);

        public static DXTextRenderer GetPlainTextRenderer()
        {
            return (DXTextRenderer)_methodGetPlainTextRenderer.Invoke(null, null);
        }

        public static bool CanShowAlertMessageBox => _methodShowAlert != null;
        public static int LastMissingBindingCount { get; private set; }
        public static int LastVerifiedBindingCount { get; private set; }

        internal static void RecordValidationSummary(int missingCount, int verifiedCount)
        {
            LastMissingBindingCount = missingCount;
            LastVerifiedBindingCount = verifiedCount;
        }

        public static void ResolveDXComponentSetEntityLambdas(out MethodInfo detachLambda, out MethodInfo attachLambda)
        {
            detachLambda = null;
            attachLambda = null;
            try
            {
                MethodInfo setEntity = AccessTools.PropertySetter(typeof(DXComponent), "Entity");
                if (setEntity != null)
                {
                    var instructions = PatchProcessor.GetOriginalInstructions(setEntity);
                    var candidates = new List<MethodInfo>(2);
                    foreach (var ins in instructions)
                    {
                        if (ins.opcode == OpCodes.Ldftn &&
                            ins.operand is MethodInfo mi &&
                            mi.DeclaringType == typeof(DXComponent) &&
                            !mi.IsStatic &&
                            mi.GetParameters().Length == 0 &&
                            mi.ReturnType == typeof(void) &&
                            mi.Name.IndexOf("set_Entity", StringComparison.Ordinal) >= 0)
                        {
                            candidates.Add(mi);
                        }
                    }
                    if (candidates.Count >= 2)
                    {
                        // First branch (value == null) is detach, second branch (value != null) is attach.
                        detachLambda = candidates[0];
                        attachLambda = candidates[1];
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Verbose($"[GameBridge] IL scan for DXComponent.set_Entity lambdas fell back: {ex.Message}");
            }

            // Fallback by compiler-generated lambda suffix (<set_Entity>b__36_0/b__39_0/b__40_0, ...).
            foreach (MethodInfo m in typeof(DXComponent).GetMethods(
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            {
                if (m.GetParameters().Length != 0 || m.ReturnType != typeof(void))
                    continue;
                if (!m.Name.StartsWith("<set_Entity>b__", StringComparison.Ordinal))
                    continue;
                if (m.Name.EndsWith("_0", StringComparison.Ordinal) && detachLambda == null)
                    detachLambda = m;
                else if (m.Name.EndsWith("_1", StringComparison.Ordinal) && attachLambda == null)
                    attachLambda = m;
            }
        }

        public static object ShowAlertMessageBox(string title, string message, Action onOk = null)
        {
            if (_methodShowAlert == null) return null;
            return _methodShowAlert.Invoke(null, new object[] { title, message, onOk });
        }

        public static object ShowInputBox(
            string title,
            string message,
            string defaultText,
            Action<string> onOk,
            Action onCancel = null,
            int maxLength = 64,
            Func<string, bool> validator = null)
        {
            if (_methodShowInputBox == null || TypeDXEditBoxTypeOfInput == null)
            {
                onOk?.Invoke(defaultText ?? string.Empty);
                return null;
            }

            try
            {
                // TypeOfInput.AllCharactersExceptNewLines = 0 (allows digits, dots, colons, IPv6 brackets).
                object inputType = Enum.ToObject(TypeDXEditBoxTypeOfInput, 0);
                return _methodShowInputBox.Invoke(null, new object[]
                {
                    title ?? string.Empty,
                    message ?? string.Empty,
                    defaultText ?? string.Empty,
                    inputType,
                    Math.Max(1, maxLength),
                    onOk ?? (s => { }),
                    onCancel ?? (() => { }),
                    validator ?? (s => true)
                });
            }
            catch (Exception ex)
            {
                ModLogger.Error("[GameBridge] ShowInputBox failed", ex);
                onOk?.Invoke(defaultText ?? string.Empty);
                return null;
            }
        }

        public static object ShowYesNoMessageBox(string title, string message, Action onYes, Action onNo = null)
        {
            return _methodShowYesNo.Invoke(null, new object[] { title, message, onYes, onNo });
        }

        public static object ShowListSelectorMessageBox(
            string title,
            string message,
            string[] options,
            Action<int> onOk,
            Action onCancel = null)
        {
            if (TypeZXWindowMessage == null || _methodShowListSelector == null)
                return ShowAlertMessageBox(title, message, onCancel);

            object msgObj = Activator.CreateInstance(TypeZXWindowMessage);
            _propWindowMsgTitle?.SetValue(msgObj, title, null);
            _propWindowMsgText?.SetValue(msgObj, message, null);
            return _methodShowListSelector.Invoke(null, new object[] { msgObj, onOk, onCancel, options });
        }

        // ====================================================================
        // Deterministic test-harness helpers.
        // NOTE: all game entity/component classes are internal, so these return base/public
        // types (DXEntity) and use reflection internally. Never cast to ZXEntity here.
        // ====================================================================

        private static readonly Dictionary<Type, PropertyInfo> _teamPropCache = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _lifePropCache = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _ordersPropCache = new Dictionary<Type, PropertyInfo>();
        private static PropertyInfo _ccProp;

        internal sealed class DeterministicEntityComparer<T> : IComparer<T> where T : DXEntity
        {
            public static readonly DeterministicEntityComparer<T> Instance = new DeterministicEntityComparer<T>();
            public int Compare(T x, T y) => CompareEntitiesDeterministically(x, y);
        }

        internal sealed class DeterministicEntityDescendingComparer<T> : IComparer<T> where T : DXEntity
        {
            public static readonly DeterministicEntityDescendingComparer<T> Instance = new DeterministicEntityDescendingComparer<T>();
            public int Compare(T x, T y) => CompareEntitiesDeterministically(y, x);
        }

        [ThreadStatic]
        private static List<DXEntity> _tlsIListEntitySortBuf;

        public static void SortEntityListAscendingById<T>(List<T> list) where T : DXEntity
        {
            if (list != null && list.Count > 1 && TABCoopMod.Determinism.LockstepClock.IsDeterministicModeActive)
                list.Sort(DeterministicEntityComparer<T>.Instance);
        }

        public static void SortEntityListDescendingById<T>(List<T> list) where T : DXEntity
        {
            if (list != null && list.Count > 1 && TABCoopMod.Determinism.LockstepClock.IsDeterministicModeActive)
                list.Sort(DeterministicEntityDescendingComparer<T>.Instance);
        }

        /// <summary>
        /// Safely sorts any internal-type List&lt;ZXEntity&gt; (such as List&lt;ZX.Entities.ZXEntity&gt;)
        /// in-place via non-generic IList without cross-assembly generic IL tokens that trigger
        /// Desktop CLR 4.6 TypeAccessException.
        /// </summary>
        public static void SortZxEntityIListAscending(object listObj)
        {
            if (!TABCoopMod.Determinism.LockstepClock.IsDeterministicModeActive)
                return;
            if (!(listObj is IList rawList) || rawList.Count <= 1)
                return;

            List<DXEntity> buf = _tlsIListEntitySortBuf;
            if (buf == null)
            {
                buf = new List<DXEntity>(32);
                _tlsIListEntitySortBuf = buf;
            }
            buf.Clear();
            int n = rawList.Count;
            for (int i = 0; i < n; i++)
                buf.Add(rawList[i] as DXEntity);

            buf.Sort(DeterministicEntityComparer<DXEntity>.Instance);
            for (int i = 0; i < n; i++)
                rawList[i] = buf[i];
            buf.Clear();
        }

        /// <summary>
        /// Stage C (#53): Orders PickableItem proximity candidates strictly by ascending
        /// squared distance to the pickable, breaking equal distances by ascending Entity.ID.
        /// Keeps selection identical regardless of spatial bucket enumeration order.
        /// </summary>
        public static int ComparePickableCandidate(DXEntity a, DXEntity b, float originX, float originY)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return 1;
            if (b == null) return -1;

            double adx = a.Position.X - originX;
            double ady = a.Position.Y - originY;
            double bdx = b.Position.X - originX;
            double bdy = b.Position.Y - originY;
            double da = adx * adx + ady * ady;
            double db = bdx * bdx + bdy * bdy;
            int cmp = da.CompareTo(db);
            if (cmp != 0) return cmp;
            return CompareEntitiesDeterministically(a, b);
        }

        /// <summary>
        /// Zero-allocation in-place insertion sort used after DXWorldGrid.GetEntitiesInCircle
        /// inside PickableItem.OnUpdate.
        /// </summary>
        public static void SortPickableCandidatesByDistSqAndId(List<DXEntity> list, DXEntity pickable)
        {
            if (list == null || list.Count <= 1 || pickable == null || !TABCoopMod.Determinism.LockstepClock.IsDeterministicModeActive)
                return;

            float ox = pickable.Position.X;
            float oy = pickable.Position.Y;
            int count = list.Count;
            for (int i = 1; i < count; i++)
            {
                DXEntity key = list[i];
                int j = i - 1;
                while (j >= 0 && ComparePickableCandidate(list[j], key, ox, oy) > 0)
                {
                    list[j + 1] = list[j];
                    j--;
                }
                list[j + 1] = key;
            }
        }

        private static bool _triedCompileWorldGridLocksGetter;
        private static Func<DXSimpleReadWriteLock[]> _fastGetWorldGridLocks;

        internal static DXSimpleReadWriteLock[] GetWorldGridLocksFast()
        {
            if (!_triedCompileWorldGridLocksGetter)
            {
                _triedCompileWorldGridLocksGetter = true;
                try
                {
                    FieldInfo fi = _fieldWorldGridLocksEntitiesAtCell ?? AccessTools.Field(typeof(DXWorldGrid), "_LocksEntitiesAtCell");
                    if (fi != null && fi.IsStatic && fi.FieldType == typeof(DXSimpleReadWriteLock[]))
                    {
                        var dm = new DynamicMethod(
                            "TABCoop_FastGetWorldGridLocks",
                            typeof(DXSimpleReadWriteLock[]),
                            Type.EmptyTypes,
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldsfld, fi);
                        il.Emit(OpCodes.Ret);
                        _fastGetWorldGridLocks = (Func<DXSimpleReadWriteLock[]>)dm.CreateDelegate(typeof(Func<DXSimpleReadWriteLock[]>));
                    }
                }
                catch { }
            }
            if (_fastGetWorldGridLocks != null)
                return _fastGetWorldGridLocks();
            return _fieldWorldGridLocksEntitiesAtCell?.GetValue(null) as DXSimpleReadWriteLock[];
        }

        private static FieldInfo _cachedCWallGridField;
        private static Func<bool[,]> _fastGetCWallGrid;
        private static bool _triedCWallGridCompile;

        internal static FieldInfo GetCWallPlacementGridField()
        {
            if (_cachedCWallGridField != null)
                return _cachedCWallGridField;
            Type tCWall = GameAssembly?.GetType("ZX.Components.CWall");
            if (tCWall == null) return null;
            FieldInfo[] fields = tCWall.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            for (int i = 0; i < fields.Length; i++)
            {
                if (fields[i].FieldType == typeof(bool[,]))
                {
                    _cachedCWallGridField = fields[i];
                    break;
                }
            }
            return _cachedCWallGridField;
        }

        internal static bool[,] GetCWallPlacementGrid()
        {
            if (!_triedCWallGridCompile)
            {
                _triedCWallGridCompile = true;
                try
                {
                    FieldInfo fi = GetCWallPlacementGridField();
                    if (fi != null)
                    {
                        var dm = new DynamicMethod(
                            "TABCoop_FastGetCWallGrid",
                            typeof(bool[,]),
                            Type.EmptyTypes,
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var il = dm.GetILGenerator();
                        il.Emit(OpCodes.Ldsfld, fi);
                        il.Emit(OpCodes.Ret);
                        _fastGetCWallGrid = (Func<bool[,]>)dm.CreateDelegate(typeof(Func<bool[,]>));
                    }
                }
                catch { }
            }
            if (_fastGetCWallGrid != null)
                return _fastGetCWallGrid();
            return GetCWallPlacementGridField()?.GetValue(null) as bool[,];
        }

        /// <summary>
        /// Keeps DXWorldGrid._EntitiesAtCell lists sorted deterministically by Entity.ID whenever an
        /// entity enters a grid cell via SetNewCellFor(DXEntity), eliminating list-insertion tie drift
        /// in FirstEntityAtCell / EntitiesAtCellArea / GetNearestEntityAtCell.
        /// </summary>
        internal static void SortWorldGridCellsForEntity(DXEntity entity)
        {
            if (entity == null || !TABCoopMod.Determinism.LockstepClock.IsDeterministicModeActive)
                return;

            List<DXEntity>[,] cellGrid = GetWorldGridEntitiesAtCellFast();
            DXSimpleReadWriteLock[] locks = GetWorldGridLocksFast();
            if (cellGrid == null || locks == null)
                return;

            int n0 = cellGrid.GetLength(0);
            int n1 = cellGrid.GetLength(1);
            if (n0 <= 0 || n1 <= 0) return;

            if (!entity.IsOneCellSize)
            {
                Rectangle area = entity.CellArea;
                int x0 = Math.Max(0, area.X);
                int x1 = Math.Min(n0, area.Right);
                int y0 = Math.Max(0, area.Y);
                int y1 = Math.Min(n1, area.Bottom);
                for (int x = x0; x < x1; x++)
                {
                    DXSimpleReadWriteLock colLock = (uint)x < (uint)locks.Length ? locks[x] : null;
                    colLock?.EnterWriteLock();
                    try
                    {
                        for (int y = y0; y < y1; y++)
                        {
                            List<DXEntity> list = cellGrid[x, y];
                            if (list != null && list.Count > 1)
                                list.Sort(DeterministicEntityComparer<DXEntity>.Instance);
                        }
                    }
                    finally
                    {
                        colLock?.ExitWriteLock();
                    }
                }
            }
            else
            {
                Point cell = entity.Cell;
                int x = cell.X;
                int y = cell.Y;
                if ((uint)x >= (uint)n0 || (uint)y >= (uint)n1)
                    return;

                DXSimpleReadWriteLock colLock = (uint)x < (uint)locks.Length ? locks[x] : null;
                colLock?.EnterWriteLock();
                try
                {
                    List<DXEntity> list = cellGrid[x, y];
                    if (list != null && list.Count > 1)
                        list.Sort(DeterministicEntityComparer<DXEntity>.Instance);
                }
                finally
                {
                    colLock?.ExitWriteLock();
                }
            }
        }

        internal static MethodInfo ResolveZXCommandGetTargetsMethod()
        {
            Type tCmd = typeof(ZXCommand);
            MethodInfo m = AccessTools.DeclaredMethod(tCmd, ObfuscatedSymbols.Method_ZXCommand_GetTargetsInAttackArea,
                new[] { typeof(ZXEntity), typeof(PointF), typeof(ZXEntity) });
            if (m != null) return m;

            if (ModLoaderCompat.IsModLoaderRuntime)
            {
                foreach (MethodInfo cand in tCmd.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = cand.GetParameters();
                    if (ps.Length == 3
                        && ps[0].ParameterType == typeof(ZXEntity)
                        && ps[1].ParameterType == typeof(PointF)
                        && ps[2].ParameterType == typeof(ZXEntity)
                        && cand.ReturnType == typeof(List<ZXEntity>))
                        return cand;
                }
            }
            return null;
        }

        internal static MethodInfo ResolveZombieOnAttackedMethod()
        {
            Type tZombie = TypeZombie ?? GameAssembly?.GetType(ObfuscatedSymbols.Type_Zombie);
            if (tZombie == null) return null;
            MethodInfo m = AccessTools.DeclaredMethod(tZombie, ObfuscatedSymbols.Method_Zombie_OnAttacked, new[] { typeof(ZXEntity) });
            if (m != null) return m;

            if (ModLoaderCompat.IsModLoaderRuntime)
            {
                foreach (MethodInfo cand in tZombie.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = cand.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(ZXEntity) && cand.ReturnType == typeof(void))
                        return cand;
                }
            }
            return null;
        }

        internal static MethodInfo ResolveCEntityWatcherGetWallInRouteMethod()
        {
            Type tWatcher = GameAssembly?.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
            if (tWatcher == null) return null;
            MethodInfo m = AccessTools.DeclaredMethod(tWatcher, ObfuscatedSymbols.Method_CEntityWatcher_GetWallInRoute,
                new[] { typeof(PointF), typeof(int) });
            if (m != null) return m;

            if (ModLoaderCompat.IsModLoaderRuntime && TypeDeffensiveStructure != null)
            {
                foreach (MethodInfo cand in tWatcher.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = cand.GetParameters();
                    if (ps.Length == 2
                        && ps[0].ParameterType == typeof(PointF)
                        && ps[1].ParameterType == typeof(int)
                        && cand.ReturnType == TypeDeffensiveStructure)
                        return cand;
                }
            }
            return null;
        }

        internal static MethodInfo ResolveCEntityWatcherAlertOnAttackMethod()
        {
            Type tWatcher = GameAssembly?.GetType(ObfuscatedSymbols.Type_CEntityWatcher);
            if (tWatcher == null) return null;
            MethodInfo m = AccessTools.DeclaredMethod(tWatcher, ObfuscatedSymbols.Method_CEntityWatcher_AlertOnAttack, new[] { typeof(ZXEntity) });
            if (m != null) return m;

            if (ModLoaderCompat.IsModLoaderRuntime)
            {
                MethodInfo mWall = ResolveCEntityWatcherGetWallInRouteMethod();
                foreach (MethodInfo cand in tWatcher.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = cand.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(ZXEntity) && cand.ReturnType == typeof(void) && mWall != null)
                    {
                        try
                        {
                            var ins = PatchProcessor.GetOriginalInstructions(cand);
                            for (int i = 0; i < ins.Count; i++)
                            {
                                if (Equals(ins[i].operand, mWall))
                                    return cand;
                            }
                        }
                        catch { }
                    }
                }
            }
            return null;
        }

        private static Action<object> _fastSortColonistsWorkingBuildings;
        private static bool _colonistSortCompiled;

        /// <summary>
        /// Sorts SysColonists._WorkingBuildings deterministically by Entity.ID ascending
        /// with zero per-call allocations or reflection overhead.
        /// </summary>
        public static void SortColonistsWorkingBuildings(object sysColonistsInst)
        {
            if (sysColonistsInst == null) return;

            if (!_colonistSortCompiled)
            {
                _colonistSortCompiled = true;
                try
                {
                    Type tSys = GameAssembly?.GetType(ObfuscatedSymbols.Type_SysColonists);
                    if (tSys != null && _fSysColonistsList != null && TypeBuilding != null)
                    {
                        Type listType = _fSysColonistsList.FieldType;
                        Type comparerType = typeof(DeterministicEntityComparer<>).MakeGenericType(TypeBuilding);
                        Type icomparerType = typeof(IComparer<>).MakeGenericType(TypeBuilding);
                        MethodInfo sortMethod = listType.GetMethod("Sort", new[] { icomparerType });
                        FieldInfo instanceField = comparerType.GetField("Instance", BindingFlags.Public | BindingFlags.Static);
                        if (sortMethod != null && instanceField != null)
                        {
                            var dm = new System.Reflection.Emit.DynamicMethod(
                                "TABCoop_SortColonistsWorkingBuildings",
                                typeof(void),
                                new[] { typeof(object) },
                                typeof(GameBridge).Module,
                                skipVisibility: true);
                            var il = dm.GetILGenerator();
                            var lblDone = il.DefineLabel();
                            il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
                            il.Emit(System.Reflection.Emit.OpCodes.Castclass, tSys);
                            il.Emit(System.Reflection.Emit.OpCodes.Ldfld, _fSysColonistsList);
                            il.Emit(System.Reflection.Emit.OpCodes.Dup);
                            il.Emit(System.Reflection.Emit.OpCodes.Brfalse_S, lblDone);
                            il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, instanceField);
                            il.Emit(System.Reflection.Emit.OpCodes.Callvirt, sortMethod);
                            il.Emit(System.Reflection.Emit.OpCodes.Ret);
                            il.MarkLabel(lblDone);
                            il.Emit(System.Reflection.Emit.OpCodes.Pop);
                            il.Emit(System.Reflection.Emit.OpCodes.Ret);
                            _fastSortColonistsWorkingBuildings = (Action<object>)dm.CreateDelegate(typeof(Action<object>));
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[GameBridge] Failed to compile SortColonistsWorkingBuildings: {ex.Message}");
                }
            }

            if (_fastSortColonistsWorkingBuildings != null)
            {
                _fastSortColonistsWorkingBuildings(sysColonistsInst);
                return;
            }

            if (_fSysColonistsList?.GetValue(sysColonistsInst) is IList rawList && rawList.Count > 1)
            {
                var copy = new List<DXEntity>(rawList.Count);
                for (int i = 0; i < rawList.Count; i++)
                {
                    if (rawList[i] is DXEntity e) copy.Add(e);
                }
                copy.Sort(CompareEntitiesDeterministically);
                rawList.Clear();
                for (int i = 0; i < copy.Count; i++)
                    rawList.Add(copy[i]);
            }
        }

        internal static int CompareEntitiesDeterministically(DXEntity a, DXEntity b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;

            bool aHigh = (a.ID & 0x8000000000000000UL) != 0UL;
            bool bHigh = (b.ID & 0x8000000000000000UL) != 0UL;
            if (aHigh != bHigh) return aHigh ? 1 : -1;

            if (!aHigh)
                return a.ID.CompareTo(b.ID);

            int cmp = a.Cell.X.CompareTo(b.Cell.X);
            if (cmp != 0) return cmp;
            cmp = a.Cell.Y.CompareTo(b.Cell.Y);
            if (cmp != 0) return cmp;
            cmp = a.Position.X.CompareTo(b.Position.X);
            if (cmp != 0) return cmp;
            cmp = a.Position.Y.CompareTo(b.Position.Y);
            if (cmp != 0) return cmp;
            cmp = (a.Template?.ID ?? 0UL).CompareTo(b.Template?.ID ?? 0UL);
            if (cmp != 0) return cmp;
            cmp = string.CompareOrdinal(a.GetType().FullName, b.GetType().FullName);
            if (cmp != 0) return cmp;
            return a.ID.CompareTo(b.ID);
        }

        private static int CompareBodiesDeterministically(DXPhysicBody a, DXPhysicBody b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;

            int cmp = CompareEntitiesDeterministically(a.GameEntity, b.GameEntity);
            if (cmp != 0) return cmp;

            cmp = a.PositionComputed.X.CompareTo(b.PositionComputed.X);
            if (cmp != 0) return cmp;
            cmp = a.PositionComputed.Y.CompareTo(b.PositionComputed.Y);
            if (cmp != 0) return cmp;
            return ((int)a.Shape).CompareTo((int)b.Shape);
        }

        private static bool _chaseGridMetaInit;
        private static FieldInfo _fLevelSysChaseGrid;
        private static FieldInfo _fLevelSysChaseGridCol;
        private static Type _tZXBodyMask;

        /// <summary>
        /// Flushes pending DXPhysicWorld.PostMethods (deferred DXEntity.CreateBody calls) on demand.
        /// Required before Stage C ApplySavePayload on Host initial load and before CaptureDynamicPhysicsEntities
        /// during snapshot export so dynamic bodies are materialized and never dropped (bodies=0).
        /// </summary>
        public static void FlushPhysicsPostMethods()
        {
            if (_methodFinishPhysics == null)
                _methodFinishPhysics = AccessTools.Method(typeof(DXPhysicWorld), "FinishPhysics", Type.EmptyTypes);
            _methodFinishPhysics?.Invoke(null, null);
        }

        private static void EnsureChaseGridMeta()
        {
            if (_chaseGridMetaInit) return;
            _chaseGridMetaInit = true;
            try
            {
                Type tLvl = TypeZXSystemGameLevel ?? GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemGameLevel);
                if (tLvl == null) return;
                const BindingFlags F = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
                FieldInfo[] fields = tLvl.GetFields(F);
                int gridIdx = -1;
                for (int i = 0; i < fields.Length; i++)
                {
                    Type ft = fields[i].FieldType;
                    if (ft.IsArray && ft.GetArrayRank() == 2 && ft.GetElementType()?.Name == "ZXBodyMask")
                    {
                        _fLevelSysChaseGrid = fields[i];
                        _tZXBodyMask = ft.GetElementType();
                        gridIdx = i;
                        break;
                    }
                }
                if (gridIdx >= 0 && gridIdx + 1 < fields.Length && fields[gridIdx + 1].FieldType == typeof(int))
                {
                    // The rolling 8x8 Chase grid column index is declared immediately after the unique
                    // ZXBodyMask[,] field in both Vanilla and TABModLoader builds.
                    _fLevelSysChaseGridCol = fields[gridIdx + 1];
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnsureChaseGridMeta failed: {ex.Message}");
            }
        }

        public static bool TryCaptureChaseCoarseGrid(out int dim, out int colIdx, out uint[] masks)
        {
            dim = 0;
            colIdx = 0;
            masks = null;
            EnsureChaseGridMeta();
            if (_fLevelSysChaseGrid == null || _fLevelSysChaseGridCol == null || _mLevelSysCurrent == null)
                return false;
            try
            {
                object lvlSys = _mLevelSysCurrent.Invoke(null, null);
                if (lvlSys == null) return false;
                if (!(_fLevelSysChaseGrid.GetValue(lvlSys) is Array arr) || arr.Rank != 2)
                    return false;
                int d0 = arr.GetLength(0);
                int d1 = arr.GetLength(1);
                if (d0 <= 0 || d0 != d1 || d0 > 128)
                    return false;
                int col = (int)_fLevelSysChaseGridCol.GetValue(lvlSys);
                var flat = new uint[d0 * d0];
                int idx = 0;
                for (int x = 0; x < d0; x++)
                {
                    for (int y = 0; y < d0; y++)
                        flat[idx++] = Convert.ToUInt32(arr.GetValue(x, y));
                }
                dim = d0;
                colIdx = col;
                masks = flat;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool TryRestoreChaseCoarseGrid(int dim, int colIdx, uint[] masks)
        {
            if (dim <= 0 || dim > 128 || masks == null || masks.Length != dim * dim)
                return false;
            EnsureChaseGridMeta();
            if (_fLevelSysChaseGrid == null || _fLevelSysChaseGridCol == null || _tZXBodyMask == null || _mLevelSysCurrent == null)
                return false;
            try
            {
                object lvlSys = _mLevelSysCurrent.Invoke(null, null);
                if (lvlSys == null) return false;
                Array arr = _fLevelSysChaseGrid.GetValue(lvlSys) as Array;
                if (arr == null || arr.Rank != 2 || arr.GetLength(0) != dim || arr.GetLength(1) != dim)
                {
                    arr = Array.CreateInstance(_tZXBodyMask, dim, dim);
                    _fLevelSysChaseGrid.SetValue(lvlSys, arr);
                }
                int idx = 0;
                for (int x = 0; x < dim; x++)
                {
                    for (int y = 0; y < dim; y++)
                        arr.SetValue(Enum.ToObject(_tZXBodyMask, masks[idx++]), x, y);
                }
                int clampedCol = ((colIdx % dim) + dim) % dim;
                _fLevelSysChaseGridCol.SetValue(lvlSys, clampedCol);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static void SortEntitiesById(bool rebuildDynamicBodies = false)
        {
            try
            {
                var game = DXGame.Current;
                if (game == null) return;

                EnsureSortFieldsBound();
                List<DXEntity> list = _fieldGameEntities?.GetValue(game) as List<DXEntity>;
                if (list != null && list.Count > 1)
                {
                    list.Sort(CompareEntitiesDeterministically);
                    if (_fastSetEntityIndex != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            var ent = list[i];
                            if (ent != null)
                                _fastSetEntityIndex(ent, i);
                        }
                    }
                    ModLogger.Info($"[GameBridge] Re-ordered {list.Count} entities deterministically.");

                    // ClearEntities() clears HashSets in place without resetting bucket capacities, so an
                    // in-level reload leaves larger _buckets arrays than a fresh MainMenu load and makes
                    // EntitiesOfType<T>() iterate in a different hash-collision order (e.g. SysColonists).
                    // Rebuild _EntitiesPerType and _DicBaseTypesPerEntity from fresh HashSets in sorted order.
                    if (_fieldGameEntitiesPerType?.GetValue(game) is Dictionary<Type, HashSet<DXEntity>> perType &&
                        _fieldGameDicBaseTypesPerEntity?.GetValue(null) is Dictionary<Type, List<HashSet<DXEntity>>> baseTypes)
                    {
                        int rebuiltSets = 0;
                        lock (DXGame.SyncLogic)
                        {
                            perType.Clear();
                            baseTypes.Clear();
                            for (int i = 0; i < list.Count; i++)
                            {
                                var e = list[i];
                                if (e == null) continue;
                                Type et = e.GetType();
                                if (!baseTypes.TryGetValue(et, out var setList))
                                {
                                    setList = new List<HashSet<DXEntity>>();
                                    baseTypes.Add(et, setList);
                                    Type t = et;
                                    while (t != null && t != typeof(DXEntity))
                                    {
                                        if (!perType.TryGetValue(t, out var hs))
                                        {
                                            hs = new HashSet<DXEntity>();
                                            perType.Add(t, hs);
                                            rebuiltSets++;
                                        }
                                        setList.Add(hs);
                                        t = t.BaseType;
                                    }
                                }
                                for (int j = 0; j < setList.Count; j++)
                                    setList[j].Add(e);
                            }
                        }
                        ModLogger.Info($"[GameBridge] Rebuilt {rebuiltSets} _EntitiesPerType sets deterministically.");
                    }

                    // Also rebuild _ComponentsPerType (Dictionary<Type, HashSet<DXComponent>>) in deterministic
                    // entity-ID order so ComponentsOfType<CInfectionNest>() / ComponentsOfType<CUnitGenerator>()
                    // iterate identically across fresh loads and mid-game reloads (prevents swapped DXGuid spawns).
                    if (_fieldGameComponentsPerType?.GetValue(game) is Dictionary<Type, HashSet<DXComponent>> compPerType && compPerType.Count > 0)
                    {
                        int rebuiltCompSets = 0;
                        lock (DXGame.SyncLogic)
                        {
                            var keys = new List<Type>(compPerType.Keys);
                            keys.Sort((a, b) => string.CompareOrdinal(a?.FullName, b?.FullName));
                            for (int k = 0; k < keys.Count; k++)
                            {
                                Type ct = keys[k];
                                if (!compPerType.TryGetValue(ct, out var oldSet) || oldSet == null)
                                    continue;
                                var sortedComps = new List<DXComponent>(oldSet.Count);
                                foreach (var comp in oldSet)
                                {
                                    if (comp == null) continue;
                                    if (comp.Entity != null && comp.Entity.Disposed) continue;
                                    sortedComps.Add(comp);
                                }
                                if (sortedComps.Count > 1)
                                {
                                    sortedComps.Sort((a, b) =>
                                    {
                                        ulong idA = a.Entity != null ? a.Entity.ID : 0UL;
                                        ulong idB = b.Entity != null ? b.Entity.ID : 0UL;
                                        int cmp = idA.CompareTo(idB);
                                        if (cmp != 0) return cmp;
                                        var comps = a.Entity?.Components;
                                        if (comps != null)
                                            return comps.IndexOf(a).CompareTo(comps.IndexOf(b));
                                        return 0;
                                    });
                                }
                                var freshSet = new HashSet<DXComponent>();
                                for (int j = 0; j < sortedComps.Count; j++)
                                    freshSet.Add(sortedComps[j]);
                                compPerType[ct] = freshSet;
                                rebuiltCompSets++;
                            }
                        }
                        ModLogger.Info($"[GameBridge] Rebuilt {rebuiltCompSets} _ComponentsPerType sets deterministically.");
                    }
                    InvalidateCommandCenterCache();
                }

                // Flush deferred DXEntity.CreateBody() calls queued during async level load, then sort
                // DXPhysicWorld.Bodies in place WITHOUT calling Clear() — InitLevel also registers ~358
                // static terrain/gate colliders directly via DXPhysicBody.CreateRectangle(userData:null
                // or gate sub-bodies) that CreateBody() does not recreate.
                _methodFinishPhysics?.Invoke(null, null);

                // Native Chipmunk2D cpSpace->dynamicShapes (cpBBTree) and cpShape->hashid depend on the
                // exact order in which CreateBody() inserted dynamic shapes during async InitLevel — which
                // varies between fresh MainMenu loads and in-level reloads (async CUnitsHolder callbacks,
                // pooled fast-serialized units, etc.). Disposing all dynamic bodies empties dynamicShapes
                // to root==NULL, aligns shapeIDCounter, and recreates every dynamic body in strict ascending
                // Entity.ID order while leaving static terrain and Gate sub-bodies untouched.
                if (rebuildDynamicBodies && list != null && list.Count > 0 && DXPhysicWorld.Handle != IntPtr.Zero)
                {
                    if (Determinism.DeterministicPhysics.DeterministicPhysicsWorld.IsActive)
                    {
                        Determinism.DeterministicPhysics.DeterministicPhysicsWorld.SortCanonicalOrder();
                        ModLogger.Info("[GameBridge] DeterministicPhysicsWorld active -> skipped native cpSpace dynamic body rebuild & shapeIDCounter alignment.");
                    }
                    else
                    {
                        int rebuiltDyn = 0;
                        lock (DXPhysicWorld.Sync)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                var e = list[i];
                                if (e == null || e.Disposed || e.PhysicalType == DXBodyType.Static || e.PhysicalType == DXBodyType.None)
                                    continue;
                                if (e.Body != null)
                                {
                                    e.Body.Dispose();
                                    e.Body = null;
                                }
                            }

                            long curIdCnt = System.Runtime.InteropServices.Marshal.ReadInt64(DXPhysicWorld.Handle, 0x58);
                            long alignedIdCnt = Math.Max(65536L, (curIdCnt + 65535L) & ~65535L);
                            System.Runtime.InteropServices.Marshal.WriteInt64(DXPhysicWorld.Handle, 0x58, alignedIdCnt);

                            for (int i = 0; i < list.Count; i++)
                            {
                                var e = list[i];
                                if (e == null || e.Disposed || !e.InScene || e.PhysicsDisabled)
                                    continue;
                                if (e.PhysicalType == DXBodyType.Static || e.PhysicalType == DXBodyType.None)
                                    continue;
                                e.CreateBody();
                                rebuiltDyn++;
                            }
                        }
                        _methodFinishPhysics?.Invoke(null, null);
                        ModLogger.Info($"[GameBridge] Rebuilt {rebuiltDyn} dynamic cpSpace bodies in sorted entity-ID order.");
                    }
                }

                var bodies = DXPhysicWorld.Bodies;
                if (bodies != null && bodies.Count > 1)
                {
                    bodies.RemoveAll(b => b == null || b.Handle == IntPtr.Zero);
                    bodies.Sort(CompareBodiesDeterministically);
                    if (_fastSetBodyIndex != null)
                    {
                        for (int i = 0; i < bodies.Count; i++)
                        {
                            var b = bodies[i];
                            if (b != null)
                                _fastSetBodyIndex(b, i);
                        }
                    }
                    ModLogger.Info($"[GameBridge] Re-ordered {bodies.Count} physics bodies deterministically (preserved terrain/gate colliders).");
                }

                // Also sort per-cell entity lists in DXWorldGrid._EntitiesAtCell so spatial queries
                // (GetNearestVisibleEntityAtPoint / GetVisibleEntitiesInCircle) start from identical
                // cell-list ordering across fresh loads and mid-game snapshot reloads.
                var gridField = _fieldWorldGridEntitiesAtCell ?? AccessTools.Field(typeof(DXWorldGrid), "_EntitiesAtCell");
                if (gridField?.GetValue(null) is List<DXEntity>[,] cellGrid)
                {
                    int n0 = cellGrid.GetLength(0);
                    int n1 = cellGrid.GetLength(1);
                    int sortedCells = 0;
                    lock (DXGame.SyncLogic)
                    {
                        for (int x = 0; x < n0; x++)
                        {
                            for (int y = 0; y < n1; y++)
                            {
                                var cellList = cellGrid[x, y];
                                if (cellList != null && cellList.Count > 1)
                                {
                                    cellList.Sort(CompareEntitiesDeterministically);
                                    sortedCells++;
                                }
                            }
                        }
                    }
                    ModLogger.Info($"[GameBridge] Re-ordered {sortedCells} multi-entity DXWorldGrid cell list(s) deterministically.");
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SortEntitiesById failed: {ex.InnerException ?? ex}");
            }
        }

        // ====================================================================
        // Deterministic clock / RNG / fog / camera helpers (P0 & P1 fixes).
        // ====================================================================

        /// <summary>
        /// Re-seats the 30Hz logic clock and the 12Hz physics clock on the current GameTime so both
        /// peers start a run with an identical zero-phase boundary. NEVER set these to 0.0: on a
        /// late-game save (GameTime ≈ 5.6e6 ms) that makes UpdatePhysics run tens of thousands of
        /// steps in one frame and desyncs the two processes.
        /// </summary>
        public static void AlignSimulationClocks()
        {
            var game = DXGame.Current;
            if (game == null) return;
            try
            {
                double gt = game.GameTime;
                DXGame.LastGameTimeIAUpdate = gt;
                DXPhysicWorld.LastGameTimeUpdatePhysics = gt;
                DXPhysicWorld.TimeBodyPosition = gt;
                DXPhysicWorld.TimeLastBodyPosition = gt;
                ModLogger.Info($"[GameBridge] Simulation clocks aligned at GameTime={gt:F1}ms.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] AlignSimulationClocks failed: {ex.Message}");
            }
        }

        /// <summary>Re-seeds DXLevel.Current.Random and ZXGameState.Current.Random so Host and Client roll identical mayors, events, and inn mercenaries.</summary>
        public static void SeedLevelRandom(int seed)
        {
            try
            {
                var level = DXLevel.Current;
                if (level != null)
                    level.Random = new DXRandom(seed);

                // TheInn.OnUpdate() rolls mercenary pools from ZXGameState.Current.Random rather than
                // DXLevel.Current.Random; sync it identically across peers.
                object gs = CurrentGameStateObject;
                if (gs != null)
                {
                    if (_propGameStateRandom == null)
                        _propGameStateRandom = _typeZXGameState?.GetProperty("Random", BindingFlags.Public | BindingFlags.Instance);
                    if (_propGameStateRandom != null && _propGameStateRandom.CanWrite)
                        _propGameStateRandom.SetValue(gs, new DXRandom(unchecked(seed ^ 0x5A475352)), null);
                }

                ModLogger.Info($"[GameBridge] Re-seeded DXLevel.Current.Random (seed={seed}) and ZXGameState.Random.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] SeedLevelRandom failed: {ex.Message}");
            }
        }

        public static DXRandom GetGameStateRandom()
        {
            try
            {
                object gs = CurrentGameStateObject;
                if (gs == null) return null;
                if (_propGameStateRandom == null)
                    _propGameStateRandom = _typeZXGameState?.GetProperty("Random", BindingFlags.Public | BindingFlags.Instance);
                return _propGameStateRandom?.GetValue(gs, null) as DXRandom;
            }
            catch { return null; }
        }

        private static PropertyInfo _propLevelStateLevelEvents;
        private static PropertyInfo _propLevelEventId;
        private static PropertyInfo _propLevelEventRandom;

        internal static void EnumerateLevelEventRandoms(Action<int, int, DXRandom> visitor)
        {
            if (visitor == null) return;
            try
            {
                object ls = CurrentLevelState;
                if (ls == null || _typeZXLevelEvent == null) return;
                if (_propLevelStateLevelEvents == null)
                    _propLevelStateLevelEvents = ls.GetType().GetProperty("LevelEvents", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (!(_propLevelStateLevelEvents?.GetValue(ls, null) is IList events) || events.Count == 0)
                    return;

                if (_propLevelEventId == null)
                    _propLevelEventId = _typeZXLevelEvent.GetProperty("ID", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (_propLevelEventRandom == null)
                    _propLevelEventRandom = _typeZXLevelEvent.GetProperty("Random", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                for (int i = 0; i < events.Count; i++)
                {
                    object ev = events[i];
                    if (ev == null) continue;
                    int evId = 0;
                    try { if (_propLevelEventId != null) evId = Convert.ToInt32(_propLevelEventId.GetValue(ev, null)); } catch { }
                    if (!(_propLevelEventRandom?.GetValue(ev, null) is DXRandom rng)) continue;
                    visitor(i, evId, rng);
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] EnumerateLevelEventRandoms failed: {ex.Message}");
            }
        }

        private static bool IsValidTargetInGame(DXGame game, DXEntity target)
        {
            if (game == null || target == null || target.Disposed || !target.InScene)
                return false;
            return ReferenceEquals(game.GetEntityByID(target.ID), target);
        }

        private static bool SanitizeBoxedEntityRef(DXGame game, ref object boxedRef)
        {
            if (boxedRef == null) return false;
            Type refType = boxedRef.GetType();
            if (_propEntityRefId == null)
                _propEntityRefId = refType.GetProperty("IDEntity", BindingFlags.Public | BindingFlags.Instance);
            if (_propEntityRefEntity == null)
                _propEntityRefEntity = refType.GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);

            ulong id = 0UL;
            try { if (_propEntityRefId != null) id = (ulong)_propEntityRefId.GetValue(boxedRef, null); } catch { }

            DXEntity resolved = null;
            if (id != 0UL)
                resolved = game.GetEntityByID(id);

            bool valid = resolved != null && !resolved.Disposed && resolved.InScene
                && (TypeZXEntity == null || TypeZXEntity.IsInstanceOfType(resolved));
            if (id != 0UL && !valid)
            {
                object cleared = Activator.CreateInstance(refType);
                _propEntityRefId?.SetValue(cleared, 0UL, null);
                boxedRef = cleared;
                return true;
            }

            // Touch Entity getter cleanly only to check/clear dangling cached reference when id == 0.
            if (id == 0UL)
            {
                try
                {
                    if (_propEntityRefEntity?.GetValue(boxedRef, null) != null)
                    {
                        object cleared = Activator.CreateInstance(refType);
                        _propEntityRefId?.SetValue(cleared, 0UL, null);
                        boxedRef = cleared;
                        return true;
                    }
                }
                catch { }
            }
            else if (valid)
            {
                // Eagerly resolve Entity inside DXEntityRef so both Host and Client bind _Entity synchronously.
                try { _ = _propEntityRefEntity?.GetValue(boxedRef, null); } catch { }
            }
            return false;
        }

        /// <summary>
        /// Stage C (#68): Scans loaded entities cleanly after save/snapshot load to purge stale
        /// CEntityWatcher and BData target references pointing to disposed/missing entities from
        /// previous scenes.
        /// </summary>
        public static void NormalizeBehaviourAndWatcherTargets(DXGame game = null)
        {
            try
            {
                game = game ?? DXGame.Current;
                if (game == null) return;
                var entities = GetEntitiesList(game);
                if (entities == null || entities.Count == 0) return;

                int watchersCleared = 0;
                int bdataRefsCleared = 0;
                int actionRefsCleared = 0;

                for (int i = 0; i < entities.Count; i++)
                {
                    DXEntity ent = entities[i];
                    if (ent == null || ent.Disposed) continue;

                    object watcher = GetWatcherObject(ent);
                    if (watcher != null)
                    {
                        bool clearedThis = false;
                        if (_fieldWatcherTargetEntity != null)
                        {
                            if (_fieldWatcherTargetEntity.GetValue(watcher) is DXEntity wt && !IsValidTargetInGame(game, wt))
                            {
                                _fieldWatcherTargetEntity.SetValue(watcher, null);
                                clearedThis = true;
                            }
                        }
                        if (_fieldWatcherTargetId != null)
                        {
                            ulong tid = 0UL;
                            try { tid = (ulong)_fieldWatcherTargetId.GetValue(watcher); } catch { }
                            if (tid != 0UL)
                            {
                                DXEntity resolved = game.GetEntityByID(tid);
                                if (resolved == null || resolved.Disposed || !resolved.InScene
                                    || (TypeZXEntity != null && !TypeZXEntity.IsInstanceOfType(resolved)))
                                {
                                    _fieldWatcherTargetId.SetValue(watcher, 0UL);
                                    clearedThis = true;
                                }
                            }
                        }
                        if (clearedThis) watchersCleared++;
                    }

                    object bData = GetBDataObject(ent);
                    if (bData != null)
                    {
                        if (_fieldBDataTargetRef != null)
                        {
                            object refObj = _fieldBDataTargetRef.GetValue(bData);
                            if (SanitizeBoxedEntityRef(game, ref refObj))
                            {
                                _fieldBDataTargetRef.SetValue(bData, refObj);
                                bdataRefsCleared++;
                            }
                        }
                        if (_fieldBDataActionTarget != null && _fieldCmdTargetEntityRef != null)
                        {
                            object cmdTarget = _fieldBDataActionTarget.GetValue(bData);
                            if (cmdTarget != null)
                            {
                                object innerRef = _fieldCmdTargetEntityRef.GetValue(cmdTarget);
                                if (SanitizeBoxedEntityRef(game, ref innerRef))
                                {
                                    _fieldCmdTargetEntityRef.SetValue(cmdTarget, innerRef);
                                    _fieldBDataActionTarget.SetValue(bData, cmdTarget);
                                    actionRefsCleared++;
                                }
                            }
                        }
                    }
                }

                if (watchersCleared > 0 || bdataRefsCleared > 0 || actionRefsCleared > 0)
                    ModLogger.Info($"[GameBridge] Normalized stale targets (#68): watchers={watchersCleared}, bdataRefs={bdataRefsCleared}, actionRefs={actionRefsCleared}.");
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] NormalizeBehaviourAndWatcherTargets failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Makes every entity visible immediately. Beyond flipping ShowFullMap/FogEnabled, this clears
        /// the three ZXSystemMapLayers watch arrays and forces SceneObject.Opacity=1/Visible=true:
        /// CInvisibleWhenNotWatched uses the Point overload that ignores FogEnabled and only fades in
        /// by +0.09 every 4 logic ticks, so without this reveal_map shows an empty map for ~45 ticks.
        /// </summary>
        public static bool RevealAll(bool reveal)
        {
            bool ok = SetShowFullMap(reveal);
            SetFogEnabled(!reveal);

            try
            {
                if (!reveal) return ok;

                object inst = GetMapLayersInstance();
                if (inst != null)
                {
                    ClearIntArray(inst, ObfuscatedSymbols.Field_MapLayers_VisibleCells);
                    ClearIntArray(inst, ObfuscatedSymbols.Field_MapLayers_VisibleBackBuf);
                    ClearIntArray(inst, ObfuscatedSymbols.Field_MapLayers_ExploredCells);
                    SetInstanceBool(inst, "LayerFogUpdated", true);
                    SetInstanceBool(inst, "LayerShadowUpdated", true);
                }

                var game = DXGame.Current;
                if (game?.Entities != null)
                {
                    foreach (var e in game.Entities)
                    {
                        var so = e?.SceneObject;
                        if (so == null) continue;
                        so.Opacity = 1f;
                        so.Visible = true;
                    }
                }
            }
            catch (Exception ex)
            {
                ModLogger.Warn($"[GameBridge] RevealAll failed: {ex.Message}");
            }
            return ok;
        }

        public static object GetMapLayersInstance()
        {
            if (_mapLayersType == null)
                _mapLayersType = GameAssembly?.GetType(ObfuscatedSymbols.Type_ZXSystemMapLayers);
            if (_mapLayersType == null) return null;
            if (_mapLayersCurrentField == null)
                _mapLayersCurrentField = _mapLayersType.GetField(ObfuscatedSymbols.Field_MapLayers_Current,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            return _mapLayersCurrentField?.GetValue(null);
        }

        private static void ClearIntArray(object instance, string fieldName)
        {
            var f = _mapLayersType?.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f?.GetValue(instance) is int[] arr) Array.Clear(arr, 0, arr.Length);
        }

        internal static int[] CloneMapLayerIntArray(object instance, string fieldName)
        {
            if (instance == null) return null;
            GetMapLayersInstance();
            var f = _mapLayersType?.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            return f?.GetValue(instance) is int[] arr ? (int[])arr.Clone() : null;
        }

        internal static void RestoreMapLayerIntArray(object instance, string fieldName, int[] backup)
        {
            if (instance == null || backup == null) return;
            GetMapLayersInstance();
            var f = _mapLayersType?.GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (f?.GetValue(instance) is int[] arr && arr.Length == backup.Length)
                Buffer.BlockCopy(backup, 0, arr, 0, backup.Length * sizeof(int));
        }

        internal static bool GetInstanceBool(object instance, string propName, bool fallback = false)
        {
            if (instance == null) return fallback;
            var p = instance.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanRead && p.PropertyType == typeof(bool))
            {
                try { return (bool)p.GetValue(instance); } catch { }
            }
            return fallback;
        }

        internal static void SetInstanceBool(object instance, string propName, bool value)
        {
            var p = _mapLayersType?.GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
            if (p != null && p.CanWrite) p.SetValue(instance, value);
        }

        /// <summary>
        /// Centers the camera on a WORLD point. entity.Position is world-grid; CameraArea is isometric
        /// scene space, so the point must go through DXWorldGrid.ScenePointFromWorldPoint. Also clears
        /// the opening zoom animation flag which otherwise overwrites CameraArea every frame.
        /// </summary>
        public static bool SetCameraWorld(PointF worldCenter, float width = 0f, float height = 0f)
        {
            var scene = DXScene.Current;
            if (scene == null) return false;

            DisableCameraIntroAnimation();

            RectangleF cur = scene.CameraArea;
            Rectangle screen = DXScene.ScreenArea;
            float aspect = (screen.Width > 0 && screen.Height > 0)
                ? (float)screen.Width / screen.Height
                : ((cur.Width > 0f && cur.Height > 0f) ? cur.Width / cur.Height : 0f);
            if (aspect <= 0f) return false;

            float w = width;
            if (w <= 0f && height > 0f) w = height * aspect;
            if (w <= 0f) w = cur.Width;
            if (w <= 0f) return false;

            float maxW = Math.Max(15f, 45f * aspect);
            w = Math.Max(15f, Math.Min(w, maxW));
            float h = w / aspect;

            var scenePt = DXWorldGrid.ScenePointFromWorldPoint(worldCenter);
            scene.CameraArea = new RectangleF(scenePt.X - w * 0.5f, scenePt.Y - h * 0.5f, w, h);
            ModLogger.Info($"[GameBridge] Camera world=({worldCenter.X:F1},{worldCenter.Y:F1}) -> scene=({scenePt.X:F1},{scenePt.Y:F1}) size={w:F1}x{h:F1} aspect={aspect:F3}");
            return true;
        }

        private static FieldInfo _fLevelSysHudRoot;
        private static FieldInfo _fLevelSysIntroCinematic;
        private static FieldInfo _fLevelSysScreenAnim;

        private static void EnsureCameraIntroFields()
        {
            if (TypeZXSystemGameLevel == null) return;
            if (_fLevelSysHudRoot == null)
                _fLevelSysHudRoot = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_HudRoot);
            if (_fLevelSysIntroCinematic == null)
                _fLevelSysIntroCinematic = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_CameraIntroAnim);
            if (_fLevelSysScreenAnim == null)
                _fLevelSysScreenAnim = AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_ScreenAnim);
        }

        public static void EnforceDisabledCameraIntroForLevel(object levelSys)
        {
            try
            {
                EnsureCameraIntroFields();
                if (_fLevelSysIntroCinematic != null && _fLevelSysIntroCinematic.GetValue(null) is bool intro && intro)
                {
                    _fLevelSysIntroCinematic.SetValue(null, false);
                    _fLevelSysScreenAnim?.SetValue(null, null);
                    var rootObj = DXScene.Current?.RootObject;
                    if (rootObj != null)
                    {
                        rootObj.Blur = 0f;
                        if (rootObj.State != null) rootObj.State.Blur = 0f;
                    }
                }

                if (levelSys != null && _fLevelSysHudRoot != null && _fLevelSysHudRoot.GetValue(levelSys) is DXObject hudObj)
                {
                    bool clearedAnim = false;
                    if (hudObj.Animation != null && hudObj.Animation.Animating)
                    {
                        hudObj.Animation.Clear();
                        clearedAnim = true;
                    }
                    var sp = DXScreenParameters.Current;
                    if (sp != null && !sp.ViewArea.IsEmpty && (clearedAnim || Math.Abs(hudObj.Y - sp.ViewArea.Y) > 0.5f))
                    {
                        hudObj.Area = sp.ViewArea;
                        hudObj.Opacity = 1f;
                    }
                }
            }
            catch { }
        }

        public static void DisableCameraIntroAnimation()
        {
            try
            {
                EnsureCameraIntroFields();
                _fLevelSysIntroCinematic?.SetValue(null, false);
                _fLevelSysScreenAnim?.SetValue(null, null);

                var rootObj = DXScene.Current?.RootObject;
                if (rootObj != null)
                {
                    rootObj.Blur = 0f;
                    if (rootObj.State != null) rootObj.State.Blur = 0f;
                }

                var levelSys = LevelSystemInstance;
                if (levelSys != null && _fLevelSysHudRoot != null && _fLevelSysHudRoot.GetValue(levelSys) is DXObject hudObj)
                {
                    if (hudObj.Animation != null && hudObj.Animation.Animating)
                        hudObj.Animation.Clear();
                    var sp = DXScreenParameters.Current;
                    if (sp != null && !sp.ViewArea.IsEmpty && Math.Abs(hudObj.Y - sp.ViewArea.Y) > 0.5f)
                    {
                        hudObj.Area = sp.ViewArea;
                    }
                    hudObj.Opacity = 1f;
                }
            }
            catch { }
        }

        public static string GetHudDiagSummary()
        {
            try
            {
                var levelSys = LevelSystemInstance;
                var fHud = TypeZXSystemGameLevel != null ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_HudRoot) : null;
                var fIntro = TypeZXSystemGameLevel != null ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_CameraIntroAnim) : null;
                var fIntroTime = TypeZXSystemGameLevel != null ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_IntroStartTime) : null;
                var fIntroBlur = TypeZXSystemGameLevel != null ? AccessTools.Field(TypeZXSystemGameLevel, ObfuscatedSymbols.Field_LevelSys_ScreenAnim) : null;
                var fIsLoadSave = TypeZXGame != null ? AccessTools.Field(TypeZXGame, ObfuscatedSymbols.Field_ZXGame_LoadingSaveGame) : null;

                var hudObj = levelSys != null && fHud != null ? fHud.GetValue(levelSys) as DXObject : null;
                bool introFlag = fIntro?.GetValue(null) is bool b && b;
                int introStart = fIntroTime?.GetValue(null) is int t ? t : -1;
                var introBlur = fIntroBlur?.GetValue(null) as DXAnimation;
                var gx = _mZXGameCurrent?.Invoke(null, null);
                bool isLoadSave = gx != null && fIsLoadSave?.GetValue(gx) is bool ls && ls;

                var scene = DXScene.Current;
                var sp = DXScreenParameters.Current;
                var viewArea = sp?.ViewArea ?? Rectangle.Empty;
                float? fixedAr = sp?.FixedAspectRatio;
                var cam = scene?.CameraArea ?? RectangleF.Empty;
                var screen = scene != null ? DXScene.ScreenArea : Rectangle.Empty;
                float unit = DXScene.Unit;
                float rootBlur = scene?.RootObject?.Blur ?? -1f;
                float scaleX = scene?.RootObject?.ScalingX ?? -1f;
                float scaleY = scene?.RootObject?.ScalingY ?? -1f;
                int vtime = scene?.VirtualTimeInt ?? -1;

                string clipDesc = "";
                if (hudObj?.Animation != null && hudObj.Animation.Clips != null && hudObj.Animation.Clips.Count > 0)
                {
                    var parts = new System.Collections.Generic.List<string>();
                    foreach (var cl in hudObj.Animation.Clips)
                    {
                        foreach (var tr in cl.Transitions)
                        {
                            parts.Add($"[dur={tr.Duration},loc={tr.RangeLocation},op={tr.RangeOpacity}]");
                        }
                    }
                    clipDesc = ",clips=" + string.Join(";", parts);
                }

                string hudStr = hudObj != null
                    ? $"({hudObj.X:F1},{hudObj.Y:F1},{hudObj.Width:F1}x{hudObj.Height:F1},anim={hudObj.Animation?.Animating}{clipDesc},vis={hudObj.Visible},style={hudObj.State?.AreaStyle})"
                    : "null";

                string fixedArStr = fixedAr.HasValue ? fixedAr.Value.ToString("F3") : "null";
                return $"hud={hudStr} intro={introFlag}(t0={introStart},vt={vtime}) blurAnim={(introBlur != null ? (introBlur.Finished ? "done" : "running") : "null")} rootBlur={rootBlur:F3} isLoadSave={isLoadSave} unit={unit:F3} view={viewArea} screen={screen} cam=({cam.X:F1},{cam.Y:F1},{cam.Width:F1}x{cam.Height:F1}) scale=({scaleX:F2},{scaleY:F2}) fixedAR={fixedArStr}";
            }
            catch (Exception ex)
            {
                return $"err:{ex.Message}";
            }
        }

        /// <summary>
        /// Returns the entity Type produced by a Build / EntityBonusCreation command (both internal,
        /// so the caller passes them as object). Used to capture And replay building placements.
        /// </summary>
        public static Type GetBuildingTypeFromCommand(object command)
        {
            if (command == null) return null;
            Type t = command.GetType();
            var entityTypeProp = t.GetProperty("EntityType", BindingFlags.Public | BindingFlags.Instance);
            if (entityTypeProp != null)
            {
                try { if (entityTypeProp.GetValue(command) is Type et) return et; } catch { }
            }
            var entityProp = t.GetProperty("Entity", BindingFlags.Public | BindingFlags.Instance);
            if (entityProp != null)
            {
                try { return (entityProp.GetValue(command) as DXEntity)?.GetType(); } catch { }
            }
            return null;
        }


        public static List<DXEntity> GetPlayerEntities()
        {
            var result = new List<DXEntity>();
            var game = DXGame.Current;
            if (game?.Entities == null) return result;

            foreach (var entity in game.Entities)
            {
                if (entity == null || entity.Disposed) continue;
                if ((entity.ID & 0x8000000000000000UL) != 0) continue;
                if (IsPlayerTeam(entity)) result.Add(entity);
            }
            result.Sort((a, b) => a.ID.CompareTo(b.ID));
            return result;
        }

        public static List<DXEntity> GetPlayerEntitiesByTypeName(string typeNameSubstring, int maxCount = int.MaxValue)
        {
            var result = new List<DXEntity>();
            if (string.IsNullOrEmpty(typeNameSubstring)) return result;

            foreach (var entity in GetPlayerEntities())
            {
                if (entity.GetType().Name.IndexOf(typeNameSubstring, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.Add(entity);
                    if (result.Count >= maxCount) break;
                }
            }
            return result;
        }

        private static Func<object, int> _fastGetEntityTeamInt;
        private static int _playerTeamIntValue = int.MinValue;
        private static Func<object, bool> _fastIsEntityEnabled;
        private static Func<object, int> _fastGetEnergyTransferRadius;
        private static Func<object, uint> _fastGetPathfindingMask;
        private static Func<object, int> _fastGetMovableCellSize;
        private static Func<object, PointF> _fastGetCmdTargetPos;
        private static bool _perfDelegatesCompiled;

        private static void TryCompileFastPerfDelegates()
        {
            if (_perfDelegatesCompiled) return;
            _perfDelegatesCompiled = true;
            try
            {
                if (TypeZXEntity != null)
                {
                    if (_propEntityTeam == null)
                        _propEntityTeam = TypeZXEntity.GetProperty("Team", BindingFlags.Public | BindingFlags.Instance);
                    var teamGetter = _propEntityTeam?.GetGetMethod(true);
                    if (teamGetter != null && _propEntityTeam.PropertyType.IsEnum)
                    {
                        _playerTeamIntValue = Convert.ToInt32(Enum.Parse(_propEntityTeam.PropertyType, "Player", true));
                        var dmTeam = new DynamicMethod(
                            "TABCoop_FastGetEntityTeamInt",
                            typeof(int),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilT = dmTeam.GetILGenerator();
                        var lblBad = ilT.DefineLabel();
                        ilT.Emit(OpCodes.Ldarg_0);
                        ilT.Emit(OpCodes.Isinst, TypeZXEntity);
                        ilT.Emit(OpCodes.Dup);
                        ilT.Emit(OpCodes.Brfalse_S, lblBad);
                        ilT.Emit(OpCodes.Callvirt, teamGetter);
                        ilT.Emit(OpCodes.Conv_I4);
                        ilT.Emit(OpCodes.Ret);
                        ilT.MarkLabel(lblBad);
                        ilT.Emit(OpCodes.Pop);
                        ilT.Emit(OpCodes.Ldc_I4_M1);
                        ilT.Emit(OpCodes.Ret);
                        _fastGetEntityTeamInt = (Func<object, int>)dmTeam.CreateDelegate(typeof(Func<object, int>));
                    }

                    if (_pStructEnabled == null)
                        _pStructEnabled = TypeZXEntity.GetProperty("Enabled", BindingFlags.Public | BindingFlags.Instance);
                    var enabledGetter = _pStructEnabled?.GetGetMethod(true);
                    if (enabledGetter != null)
                    {
                        var dmEn = new DynamicMethod(
                            "TABCoop_FastIsEntityEnabled",
                            typeof(bool),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilE = dmEn.GetILGenerator();
                        var lblBad = ilE.DefineLabel();
                        ilE.Emit(OpCodes.Ldarg_0);
                        ilE.Emit(OpCodes.Isinst, TypeZXEntity);
                        ilE.Emit(OpCodes.Dup);
                        ilE.Emit(OpCodes.Brfalse_S, lblBad);
                        ilE.Emit(OpCodes.Callvirt, enabledGetter);
                        ilE.Emit(OpCodes.Ret);
                        ilE.MarkLabel(lblBad);
                        ilE.Emit(OpCodes.Pop);
                        ilE.Emit(OpCodes.Ldc_I4_0);
                        ilE.Emit(OpCodes.Ret);
                        _fastIsEntityEnabled = (Func<object, bool>)dmEn.CreateDelegate(typeof(Func<object, bool>));
                    }

                    var radiusGetter = _propDefaultParamsEnergyRadius?.GetGetMethod(true);
                    if (_methodEntityGetDefaultParams != null && radiusGetter != null)
                    {
                        var dmRad = new DynamicMethod(
                            "TABCoop_FastGetEnergyTransferRadius",
                            typeof(int),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilR = dmRad.GetILGenerator();
                        var lblZero = ilR.DefineLabel();
                        ilR.Emit(OpCodes.Ldarg_0);
                        ilR.Emit(OpCodes.Isinst, TypeZXEntity);
                        ilR.Emit(OpCodes.Dup);
                        ilR.Emit(OpCodes.Brfalse_S, lblZero);
                        ilR.Emit(OpCodes.Callvirt, _methodEntityGetDefaultParams);
                        ilR.Emit(OpCodes.Dup);
                        ilR.Emit(OpCodes.Brfalse_S, lblZero);
                        ilR.Emit(OpCodes.Callvirt, radiusGetter);
                        ilR.Emit(OpCodes.Conv_I4);
                        ilR.Emit(OpCodes.Ret);
                        ilR.MarkLabel(lblZero);
                        ilR.Emit(OpCodes.Pop);
                        ilR.Emit(OpCodes.Ldc_I4_0);
                        ilR.Emit(OpCodes.Ret);
                        _fastGetEnergyTransferRadius = (Func<object, int>)dmRad.CreateDelegate(typeof(Func<object, int>));
                    }

                    var maskGetter = TypeZXEntity.GetProperty("PathfindingMask", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod(true);
                    if (maskGetter != null)
                    {
                        var dmMask = new DynamicMethod(
                            "TABCoop_FastGetPathfindingMask",
                            typeof(uint),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilM = dmMask.GetILGenerator();
                        var lblAll = ilM.DefineLabel();
                        ilM.Emit(OpCodes.Ldarg_0);
                        ilM.Emit(OpCodes.Isinst, TypeZXEntity);
                        ilM.Emit(OpCodes.Dup);
                        ilM.Emit(OpCodes.Brfalse_S, lblAll);
                        ilM.Emit(OpCodes.Callvirt, maskGetter);
                        ilM.Emit(OpCodes.Conv_U4);
                        ilM.Emit(OpCodes.Ret);
                        ilM.MarkLabel(lblAll);
                        ilM.Emit(OpCodes.Pop);
                        ilM.Emit(OpCodes.Ldc_I4_M1);
                        ilM.Emit(OpCodes.Conv_U4);
                        ilM.Emit(OpCodes.Ret);
                        _fastGetPathfindingMask = (Func<object, uint>)dmMask.CreateDelegate(typeof(Func<object, uint>));
                    }
                }

                if (TypeCMovable != null)
                {
                    var fCellSize = TypeCMovable.GetField(ObfuscatedSymbols.Field_CMovable_CellFootprintSize, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);
                    if (fCellSize != null && fCellSize.FieldType == typeof(int))
                    {
                        var dmCs = new DynamicMethod(
                            "TABCoop_FastGetMovableCellSize",
                            typeof(int),
                            new[] { typeof(object) },
                            typeof(GameBridge).Module,
                            skipVisibility: true);
                        var ilC = dmCs.GetILGenerator();
                        var lblOne = ilC.DefineLabel();
                        ilC.Emit(OpCodes.Ldarg_0);
                        ilC.Emit(OpCodes.Isinst, TypeCMovable);
                        ilC.Emit(OpCodes.Dup);
                        ilC.Emit(OpCodes.Brfalse_S, lblOne);
                        ilC.Emit(OpCodes.Ldfld, fCellSize);
                        ilC.Emit(OpCodes.Ret);
                        ilC.MarkLabel(lblOne);
                        ilC.Emit(OpCodes.Pop);
                        ilC.Emit(OpCodes.Ldc_I4_1);
                        ilC.Emit(OpCodes.Ret);
                        _fastGetMovableCellSize = (Func<object, int>)dmCs.CreateDelegate(typeof(Func<object, int>));
                    }
                }

                EnsureCommandTargetMeta();
                var serPosGetter = _pSerPosition?.GetGetMethod(true);
                if (_typeZXCommandTargetRef != null && serPosGetter != null && serPosGetter.ReturnType == typeof(PointF))
                {
                    var dmPos = new DynamicMethod(
                        "TABCoop_FastGetCmdTargetPos",
                        typeof(PointF),
                        new[] { typeof(object) },
                        typeof(GameBridge).Module,
                        skipVisibility: true);
                    var ilP = dmPos.GetILGenerator();
                    var lblEmpty = ilP.DefineLabel();
                    var locEmpty = ilP.DeclareLocal(typeof(PointF));
                    ilP.Emit(OpCodes.Ldarg_0);
                    ilP.Emit(OpCodes.Isinst, _typeZXCommandTargetRef);
                    ilP.Emit(OpCodes.Brfalse_S, lblEmpty);
                    ilP.Emit(OpCodes.Ldarg_0);
                    if (_typeZXCommandTargetRef.IsValueType)
                    {
                        ilP.Emit(OpCodes.Unbox, _typeZXCommandTargetRef);
                        ilP.Emit(OpCodes.Call, serPosGetter);
                    }
                    else
                    {
                        ilP.Emit(OpCodes.Castclass, _typeZXCommandTargetRef);
                        ilP.Emit(OpCodes.Callvirt, serPosGetter);
                    }
                    ilP.Emit(OpCodes.Ret);
                    ilP.MarkLabel(lblEmpty);
                    ilP.Emit(OpCodes.Ldloca_S, locEmpty);
                    ilP.Emit(OpCodes.Initobj, typeof(PointF));
                    ilP.Emit(OpCodes.Ldloc, locEmpty);
                    ilP.Emit(OpCodes.Ret);
                    _fastGetCmdTargetPos = (Func<object, PointF>)dmPos.CreateDelegate(typeof(Func<object, PointF>));
                }

                EnsureFastEconomyPerfDelegates();
            }
            catch (Exception ex)
            {
                _fastGetEntityTeamInt = null;
                _fastIsEntityEnabled = null;
                _fastGetEnergyTransferRadius = null;
                ModLogger.Warn($"[Perf] TryCompileFastPerfDelegates failed (falling back to reflection): {ex.Message}");
            }
        }

        public static bool IsPlayerEntity(object entity) => IsPlayerTeam(entity);

        private static bool IsPlayerTeam(object entity)
        {
            if (entity == null) return false;
            var fastTeam = _fastGetEntityTeamInt;
            if (fastTeam != null)
                return fastTeam(entity) == _playerTeamIntValue;

            Type t = entity.GetType();
            if (!_teamPropCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("Team", BindingFlags.Public | BindingFlags.Instance);
                _teamPropCache[t] = prop;
            }
            if (prop == null) return false;
            try { return string.Equals(prop.GetValue(entity)?.ToString(), "Player", StringComparison.OrdinalIgnoreCase); }
            catch { return false; }
        }

        public static DXEntity GetCommandCenterEntity()
        {
            var ls = CurrentLevelState;
            if (ls == null) return null;
            if (_ccProp == null)
                _ccProp = LevelStateType?.GetProperty("CurrentCommandCenter", BindingFlags.Public | BindingFlags.Instance);
            if (_ccProp == null) return null;
            try { return _ccProp.GetValue(ls) as DXEntity; } catch { return null; }
        }

        public static object GetLifeObject(object entity)
        {
            if (entity == null || _mGetEntityLife == null) return null;
            if (!_mGetEntityLife.DeclaringType.IsInstanceOfType(entity)) return null;
            if (_fastGetLifeObj != null)
            {
                try { return _fastGetLifeObj(entity); } catch { return null; }
            }
            try { return _mGetEntityLife.Invoke(entity, null); } catch { return null; }
        }

        public static int GetLifeValue(object entity)
        {
            object life = GetLifeObject(entity);
            if (life == null) return 0;
            if (_fastGetLifeInt != null && _fastGetLifeIntDeclType != null && _fastGetLifeIntDeclType.IsInstanceOfType(life))
            {
                try { return _fastGetLifeInt(life); } catch { return 0; }
            }
            Type t = life.GetType();
            if (!_lifePropCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                _lifePropCache[t] = prop;
            }
            if (prop == null) return 0;
            try { return Convert.ToInt32(prop.GetValue(life)); } catch { return 0; }
        }

        private static readonly Dictionary<Type, PropertyInfo> _isAlivePropCache = new Dictionary<Type, PropertyInfo>();
        private static readonly Dictionary<Type, PropertyInfo> _deathProcessedPropCache = new Dictionary<Type, PropertyInfo>();

        /// <summary>
        /// Host-authoritative HP correction for async alignment. Applies lifeDelta to the current
        /// CLife.Life (or forces 0 when forceKill) only while the entity is still alive locally; the
        /// engine's own CLife update then runs normal death processing on the next tick.
        /// </summary>
        public static bool TryCorrectLife(object entity, int lifeDelta, bool forceKill)
        {
            object life = GetLifeObject(entity);
            if (life == null) return false;
            Type t = life.GetType();
            try
            {
                if (!_lifePropCache.TryGetValue(t, out PropertyInfo lifeProp))
                {
                    lifeProp = t.GetProperty("Life", BindingFlags.Public | BindingFlags.Instance);
                    _lifePropCache[t] = lifeProp;
                }
                if (lifeProp == null || !lifeProp.CanWrite) return false;

                if (!_isAlivePropCache.TryGetValue(t, out PropertyInfo aliveProp))
                {
                    aliveProp = t.GetProperty("IsAlive", BindingFlags.Public | BindingFlags.Instance);
                    _isAlivePropCache[t] = aliveProp;
                }
                if (!_deathProcessedPropCache.TryGetValue(t, out PropertyInfo deadProp))
                {
                    deadProp = t.GetProperty("DeathProccessed", BindingFlags.Public | BindingFlags.Instance);
                    _deathProcessedPropCache[t] = deadProp;
                }
                if (aliveProp != null && !(bool)aliveProp.GetValue(life)) return false;
                if (deadProp != null && (bool)deadProp.GetValue(life)) return false;

                int cur = Convert.ToInt32(lifeProp.GetValue(life));
                int next = forceKill ? 0 : cur + lifeDelta;
                if (next < 0) next = 0;
                if (next == cur) return false;
                lifeProp.SetValue(life, next);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Computes a deterministic aggro/alert signature for a Zombie entity without touching internal
        /// types at compile time. Returns 0 when idle/roaming so pure micro-physics nudges never trip aggro alerts.
        /// </summary>
        public static bool GetUnitAttackCommandCenter(DXEntity entity)
        {
            if (entity == null || _typeZombie == null || !_typeZombie.IsInstanceOfType(entity))
                return false;
            if (!_zombieAggroReflectionInit)
            {
                _zombieAggroReflectionInit = true;
                _propZombieAttackCC = _typeZombie.GetProperty("AttackCommandCenter", BindingFlags.Public | BindingFlags.Instance);
            }
            if (_propZombieAttackCC == null) return false;
            try { return (bool)_propZombieAttackCC.GetValue(entity); }
            catch { return false; }
        }

        public static bool SetUnitAttackCommandCenter(DXEntity entity, bool enabled)
        {
            if (entity == null || _typeZombie == null || !_typeZombie.IsInstanceOfType(entity))
                return false;
            if (!_zombieAggroReflectionInit)
            {
                _zombieAggroReflectionInit = true;
                _propZombieAttackCC = _typeZombie.GetProperty("AttackCommandCenter", BindingFlags.Public | BindingFlags.Instance);
            }
            if (_propZombieAttackCC == null) return false;
            try
            {
                _propZombieAttackCC.SetValue(entity, enabled);
                if (enabled && Determinism.ZombieSimulationLodManager.IsEntityInDormantBucket(entity))
                {
                    Determinism.ActiveUpdateEntityManager.ClearParkedSlot(entity);
                    Determinism.ZombieSimulationLodManager.WakeDormantEntity(entity);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static long GetZombieAggroSignature(DXEntity entity, out bool isAlerted)
        {
            isAlerted = false;
            if (entity == null || _typeZombie == null || !_typeZombie.IsInstanceOfType(entity))
                return 0L;

            try
            {
                if (!_zombieAggroReflectionInit)
                {
                    _zombieAggroReflectionInit = true;
                    _propZombieAttackCC = _typeZombie.GetProperty("AttackCommandCenter", BindingFlags.Public | BindingFlags.Instance);
                }

                bool attackCC = _propZombieAttackCC != null && (bool)_propZombieAttackCC.GetValue(entity);

                int moveMode = 0;
                if (_mGetEntityMovable != null)
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null)
                    {
                        if (_propMovableMode == null)
                            _propMovableMode = movable.GetType().GetProperty("MovementMode", BindingFlags.Public | BindingFlags.Instance);
                        if (_propMovableMode != null)
                            moveMode = Convert.ToInt32(_propMovableMode.GetValue(movable));
                    }
                }

                ulong targetId = 0;
                bool hasLastEnemy = false;
                if (_mGetEntityBehaviour != null)
                {
                    object cbehav = _mGetEntityBehaviour.Invoke(entity, null);
                    if (cbehav != null)
                    {
                        if (_propCBehavBehaviour == null)
                            _propCBehavBehaviour = cbehav.GetType().GetProperty("Behaviour", BindingFlags.Public | BindingFlags.Instance);
                        object behav = _propCBehavBehaviour?.GetValue(cbehav);
                        if (behav != null)
                        {
                            if (_propBehavData == null)
                                _propBehavData = behav.GetType().GetProperty("Data", BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
                            object bdata = _propBehavData?.GetValue(behav);
                            if (bdata != null)
                            {
                                Type bType = bdata.GetType();
                                if (_fieldBDataTargetRef == null)
                                    _fieldBDataTargetRef = bType.GetField(ObfuscatedSymbols.Field_BData_TargetRef, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                                if (_fieldBDataTargetRef != null)
                                {
                                    object boxedRef = _fieldBDataTargetRef.GetValue(bdata);
                                    if (boxedRef != null)
                                    {
                                        if (_propTargetRefId == null)
                                            _propTargetRefId = boxedRef.GetType().GetProperty("IDEntity", BindingFlags.Public | BindingFlags.Instance);
                                        if (_propTargetRefId != null)
                                            targetId = Convert.ToUInt64(_propTargetRefId.GetValue(boxedRef));
                                    }
                                }

                                if (_propBDataLastEnemy == null)
                                    _propBDataLastEnemy = bType.GetProperty("LastEnemyPosition", BindingFlags.Public | BindingFlags.Instance);
                                if (_propBDataLastEnemy != null)
                                {
                                    object lastEnemyObj = _propBDataLastEnemy.GetValue(bdata);
                                    hasLastEnemy = lastEnemyObj != null;
                                }
                            }
                        }
                    }
                }

                // TMovementMode: Walk=0, WalkFast=1, Run=2, Jump=3
                bool chasingMode = moveMode >= 2;
                if (targetId == 0 && !hasLastEnemy && !chasingMode && !attackCC)
                    return 0L;

                isAlerted = true;
                long sig = (long)entity.ID
                    ^ ((long)targetId * 73856093L)
                    ^ ((long)moveMode * 19349663L)
                    ^ (hasLastEnemy ? 83492791L : 0L)
                    ^ (attackCC ? 2654435761L : 0L);
                return sig != 0L ? sig : 1L;
            }
            catch
            {
                return 0L;
            }
        }

        /// <summary>
        /// Returns true if the entity has significant physics velocity or an active CMovable
        /// movement target, so mid-march player units are not nudged unnecessarily on sub-threshold drift.
        /// </summary>
        public static bool IsEntityActivelyMoving(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return false;
            try
            {
                var body = entity.Body;
                if (body != null && body.Handle != IntPtr.Zero)
                {
                    var v = body.Velocity;
                    if (v.X * v.X + v.Y * v.Y > 0.04f)
                        return true;
                }

                if (_mGetEntityMovable != null && _mGetEntityMovable.DeclaringType.IsInstanceOfType(entity))
                {
                    object movable = _mGetEntityMovable.Invoke(entity, null);
                    if (movable != null)
                    {
                        if (_fieldMovableTargetPos == null)
                            _fieldMovableTargetPos = movable.GetType().GetField(ObfuscatedSymbols.Field_CMovable_TargetPosition, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                        if (_fieldMovableTargetPos != null && _fieldMovableTargetPos.GetValue(movable) != null)
                            return true;
                        if (_fieldMovablePendingPath != null && _fieldMovablePendingPath.GetValue(movable) != null)
                            return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Returns true if the unit currently holds a non-idle command (e.g. Travel, Attack, Patrol,
        /// Chase, Interact) or has shift-queued orders in CCommandable. Used to protect deterministic
        /// player unit orders from being aborted by stale asynchronous PosDriftSync snapshots.
        /// </summary>
        public static bool HasActiveUnitMoveOrActionOrder(DXEntity entity)
        {
            if (entity == null || entity.Disposed) return false;
            try
            {
                object cmdable = GetCommandableObject(entity);
                if (cmdable == null) return false;

                object curCmd = GetCurrentCommandObject(cmdable);
                if (curCmd != null)
                {
                    string cmdName = curCmd.GetType().Name;
                    if (!string.Equals(cmdName, "Stop", StringComparison.Ordinal)
                        && !string.Equals(cmdName, "Hold", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }

                IList orders = GetOrdersQueued(cmdable);
                if (orders != null && orders.Count > 0)
                    return true;
            }
            catch
            {
            }
            return false;
        }

        /// <summary>
        /// Returns the minimum positional drift (in cells) required before async correction snaps an
        /// entity, along with the damping factor applied to sub-2.2-cell nudges.
        /// </summary>
        public static float GetEntityPositionSnapThreshold(DXEntity entity, out float dampingFactor)
        {
            if (entity == null)
            {
                dampingFactor = 0.80f;
                return 0.15f;
            }

            if (IsPlayerEntity(entity))
            {
                if (IsEntityActivelyMoving(entity))
                {
                    dampingFactor = 0.65f;
                    return 1.20f;
                }
                dampingFactor = 0.85f;
                return 0.15f;
            }

            if (IsZombieType(entity.GetType()))
            {
                GetZombieAggroSignature(entity, out bool isAlerted);
                if (isAlerted)
                {
                    dampingFactor = 0.85f;
                    return 0.08f;
                }
                dampingFactor = 0.85f;
                return 0.12f;
            }

            dampingFactor = 0.80f;
            return 0.25f;
        }

        public static object GetCommandableObject(object entity)
        {
            if (entity == null) return null;
            if (_fastGetCmdable != null)
            {
                try { return _fastGetCmdable(entity); } catch { return null; }
            }
            if (_mGetEntityCmd == null || !_mGetEntityCmd.DeclaringType.IsInstanceOfType(entity)) return null;
            try { return _mGetEntityCmd.Invoke(entity, null); } catch { return null; }
        }

        public static IList GetOrdersQueued(object cmdComp)
        {
            if (cmdComp == null) return null;
            if (_fastGetOrdersQueued != null)
            {
                try { return _fastGetOrdersQueued(cmdComp); } catch { return null; }
            }
            Type t = cmdComp.GetType();
            if (!_ordersPropCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("OrdersQueued", BindingFlags.Public | BindingFlags.Instance);
                _ordersPropCache[t] = prop;
            }
            if (prop == null) return null;
            try { return prop.GetValue(cmdComp) as IList; } catch { return null; }
        }

        public static int GetOrderCommandId(object order)
        {
            if (order == null) return 0;
            Type t = order.GetType();
            if (!_idCommandCache.TryGetValue(t, out PropertyInfo prop))
            {
                prop = t.GetProperty("IDCommand", BindingFlags.Public | BindingFlags.Instance);
                _idCommandCache[t] = prop;
            }
            if (prop == null) return 0;
            try { return Convert.ToInt32(prop.GetValue(order)); } catch { return 0; }
        }

        private static readonly Dictionary<Type, PropertyInfo> _idCommandCache = new Dictionary<Type, PropertyInfo>();

        public static object GetCommandGeneric(Type commandType)
        {
            var generic = AccessTools.Method(typeof(ZXCommand), ObfuscatedSymbols.Method_ZXCommand_GetGeneric);
            if (generic == null || !generic.IsGenericMethodDefinition) return null;
            return generic.MakeGenericMethod(commandType).Invoke(null, null);
        }

        private static bool _gateTargetsResolved;
        private static MethodInfo _gateVisualUpdateMethod;
        private static MethodInfo _gateRebuildPhysicsMethod;
        private static FieldInfo _gatePillarAField;
        private static FieldInfo _gatePillarBField;
        private static MethodInfo _gateIsRotatedGetter;
        private static bool _cWallRefreshVisualResolved;
        private static MethodInfo _cWallRefreshVisualMethod;
        private static bool _levelSysSelectCcResolved;
        private static MethodInfo _levelSysSelectCcMethod;

        private static bool TryGetLdcI4(CodeInstruction ins, out int value)
        {
            value = 0;
            if (ins == null) return false;
            OpCode op = ins.opcode;
            if (op == OpCodes.Ldc_I4_M1) { value = -1; return true; }
            if (op == OpCodes.Ldc_I4_0) { value = 0; return true; }
            if (op == OpCodes.Ldc_I4_1) { value = 1; return true; }
            if (op == OpCodes.Ldc_I4_2) { value = 2; return true; }
            if (op == OpCodes.Ldc_I4_3) { value = 3; return true; }
            if (op == OpCodes.Ldc_I4_4) { value = 4; return true; }
            if (op == OpCodes.Ldc_I4_5) { value = 5; return true; }
            if (op == OpCodes.Ldc_I4_6) { value = 6; return true; }
            if (op == OpCodes.Ldc_I4_7) { value = 7; return true; }
            if (op == OpCodes.Ldc_I4_8) { value = 8; return true; }
            if (op == OpCodes.Ldc_I4_S && ins.operand is sbyte sb) { value = sb; return true; }
            if (op == OpCodes.Ldc_I4 && ins.operand is int i32) { value = i32; return true; }
            return false;
        }

        /// <summary>
        /// Structurally resolves ZX.Entities.Gate's DXClip-invoked visual/physics refresh method
        /// (Gate.#=zjW0eE04hU68t() in vanilla) via Gate.set_IsRotated, working identically across
        /// Vanilla and TABModLoader runtimes.
        /// </summary>
        public static MethodInfo ResolveGateVisualUpdateMethod()
        {
            ResolveGatePhysicsRebuildTargets(out _, out _, out _, out _);
            return _gateVisualUpdateMethod;
        }

        /// <summary>
        /// Structurally resolves ZX.Components.CWall's wall-piece visual refresh method
        /// (CWall.#=zeQ_RfOvz5lzF() in vanilla) via CWall.OnEntityAttached -> EventOnUpdate handler,
        /// working identically across Vanilla and TABModLoader runtimes.
        /// </summary>
        public static MethodInfo ResolveCWallRefreshVisualMethod()
        {
            if (!_cWallRefreshVisualResolved)
            {
                _cWallRefreshVisualResolved = true;
                try
                {
                    Type tCWall = GameAssembly?.GetType("ZX.Components.CWall");
                    MethodInfo onAttached = tCWall != null
                        ? AccessTools.DeclaredMethod(tCWall, "OnEntityAttached", Type.EmptyTypes)
                        : null;
                    MethodInfo updateHandler = null;
                    if (onAttached != null)
                    {
                        foreach (var ins in PatchProcessor.GetOriginalInstructions(onAttached))
                        {
                            if (ins.opcode == OpCodes.Ldftn
                                && ins.operand is MethodInfo mi
                                && mi.DeclaringType == tCWall
                                && !mi.IsStatic
                                && mi.GetParameters().Length == 0
                                && mi.ReturnType == typeof(void))
                            {
                                updateHandler = mi;
                                break;
                            }
                        }
                    }

                    if (updateHandler != null)
                    {
                        foreach (var ins in PatchProcessor.GetOriginalInstructions(updateHandler))
                        {
                            if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                                && ins.operand is MethodInfo mi
                                && mi.DeclaringType == tCWall
                                && !mi.IsStatic
                                && mi.GetParameters().Length == 0
                                && mi.ReturnType == typeof(void))
                            {
                                _cWallRefreshVisualMethod = mi;
                                break;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Verbose($"[GameBridge] CWall refresh visual method resolution failed: {ex.Message}");
                }
            }
            return _cWallRefreshVisualMethod;
        }

        /// <summary>
        /// Structurally resolves ZXSystemGameLevel's Select CommandCenter method
        /// (#=zphbOny2NE9iK() in vanilla, invoked by both the bottom-right Select Base button and the
        /// CommandCenter hotkey) via ZXSystemGameLevel.OnKeyDown(DXKeys) IL inspection.
        /// </summary>
        public static MethodInfo ResolveLevelSysSelectCommandCenterMethod()
        {
            if (!_levelSysSelectCcResolved)
            {
                _levelSysSelectCcResolved = true;
                try
                {
                    MethodInfo onKeyDown = TypeZXSystemGameLevel != null
                        ? AccessTools.DeclaredMethod(TypeZXSystemGameLevel, "OnKeyDown", new[] { typeof(DXKeys) })
                        : null;
                    if (onKeyDown != null)
                    {
                        var il = PatchProcessor.GetOriginalInstructions(onKeyDown);
                        int targetCmd = (int)ZXKeyboardCommand.CommandCenter;
                        for (int i = 1; i < il.Count; i++)
                        {
                            if ((il[i].opcode == OpCodes.Call || il[i].opcode == OpCodes.Callvirt)
                                && il[i].operand is MethodInfo keyCheck
                                && keyCheck.IsStatic
                                && keyCheck.ReturnType == typeof(bool))
                            {
                                var ps = keyCheck.GetParameters();
                                if (ps.Length == 2
                                    && ps[0].ParameterType == typeof(DXKeys)
                                    && ps[1].ParameterType == typeof(ZXKeyboardCommand)
                                    && TryGetLdcI4(il[i - 1], out int cmdVal)
                                    && cmdVal == targetCmd)
                                {
                                    int scanEnd = Math.Min(il.Count, i + 8);
                                    for (int j = i + 1; j < scanEnd; j++)
                                    {
                                        if ((il[j].opcode == OpCodes.Call || il[j].opcode == OpCodes.Callvirt)
                                            && il[j].operand is MethodInfo mi
                                            && mi.DeclaringType == TypeZXSystemGameLevel
                                            && !mi.IsStatic
                                            && mi.GetParameters().Length == 0
                                            && mi.ReturnType == typeof(void))
                                        {
                                            _levelSysSelectCcMethod = mi;
                                            break;
                                        }
                                    }
                                    if (_levelSysSelectCcMethod != null)
                                        break;
                                }
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Verbose($"[GameBridge] ZXSystemGameLevel.SelectCommandCenter resolution failed: {ex.Message}");
                }
            }
            return _levelSysSelectCcMethod;
        }

        /// <summary>
        /// Structurally resolves ZX.Entities.Gate's DXClip-invoked physics rebuild callback and its two
        /// pillar DXPhysicBody fields via IL inspection starting from the public Gate.set_IsRotated
        /// property, working identically across Vanilla and TABModLoader runtimes.
        /// </summary>
        public static bool ResolveGatePhysicsRebuildTargets(
            out MethodInfo rebuildPhysicsMethod,
            out FieldInfo pillarAField,
            out FieldInfo pillarBField,
            out MethodInfo isRotatedGetter)
        {
            if (!_gateTargetsResolved)
            {
                _gateTargetsResolved = true;
                try
                {
                    Type tGate = GameAssembly?.GetType("ZX.Entities.Gate");
                    if (tGate != null)
                    {
                        _gateIsRotatedGetter = AccessTools.PropertyGetter(tGate, "IsRotated")
                            ?? (TypeStructure != null ? AccessTools.PropertyGetter(TypeStructure, "IsRotated") : null);

                        MethodInfo setRotated = AccessTools.PropertySetter(tGate, "IsRotated");
                        MethodInfo visualAndPhysMethod = null;
                        if (setRotated != null)
                        {
                            foreach (var ins in PatchProcessor.GetOriginalInstructions(setRotated))
                            {
                                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                                    && ins.operand is MethodInfo mi
                                    && mi.DeclaringType == tGate
                                    && !mi.IsStatic
                                    && mi.GetParameters().Length == 0
                                    && mi.ReturnType == typeof(void))
                                {
                                    visualAndPhysMethod = mi;
                                    break;
                                }
                            }
                        }
                        _gateVisualUpdateMethod = visualAndPhysMethod;

                        MethodInfo rebuildMethod = null;
                        if (visualAndPhysMethod != null)
                        {
                            MethodInfo invokePhys = AccessTools.Method(typeof(DXPhysicWorld), nameof(DXPhysicWorld.Invoke), new[] { typeof(Action) });
                            var ilList = PatchProcessor.GetOriginalInstructions(visualAndPhysMethod);
                            for (int i = 0; i < ilList.Count; i++)
                            {
                                var ins = ilList[i];
                                if (ins.opcode == OpCodes.Ldftn
                                    && ins.operand is MethodInfo mi
                                    && mi.DeclaringType == tGate
                                    && !mi.IsStatic
                                    && mi.GetParameters().Length == 0
                                    && mi.ReturnType == typeof(void))
                                {
                                    bool invokesPhys = invokePhys == null
                                        || (i + 2 < ilList.Count && Equals(ilList[i + 2].operand, invokePhys))
                                        || (i + 3 < ilList.Count && Equals(ilList[i + 3].operand, invokePhys));
                                    if (invokesPhys)
                                    {
                                        rebuildMethod = mi;
                                        break;
                                    }
                                }
                            }
                        }

                        MethodInfo buildPillarsMethod = null;
                        if (rebuildMethod != null)
                        {
                            foreach (var ins in PatchProcessor.GetOriginalInstructions(rebuildMethod))
                            {
                                if ((ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt)
                                    && ins.operand is MethodInfo mi
                                    && mi.DeclaringType == tGate
                                    && !mi.IsStatic
                                    && mi.GetParameters().Length == 0
                                    && mi.ReturnType == typeof(void))
                                {
                                    buildPillarsMethod = mi;
                                    break;
                                }
                            }
                        }

                        var pillarFields = new List<FieldInfo>(2);
                        if (buildPillarsMethod != null)
                        {
                            foreach (var ins in PatchProcessor.GetOriginalInstructions(buildPillarsMethod))
                            {
                                if (ins.opcode == OpCodes.Stfld
                                    && ins.operand is FieldInfo fi
                                    && fi.DeclaringType == tGate
                                    && fi.FieldType == typeof(DXPhysicBody)
                                    && !pillarFields.Contains(fi))
                                {
                                    pillarFields.Add(fi);
                                }
                            }
                        }

                        if (rebuildMethod != null && pillarFields.Count >= 2 && _gateIsRotatedGetter != null)
                        {
                            _gateRebuildPhysicsMethod = rebuildMethod;
                            _gatePillarAField = pillarFields[0];
                            _gatePillarBField = pillarFields[1];
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Verbose($"[GameBridge] Gate physics rebuild target resolution failed: {ex.Message}");
                }
            }

            rebuildPhysicsMethod = _gateRebuildPhysicsMethod;
            pillarAField = _gatePillarAField;
            pillarBField = _gatePillarBField;
            isRotatedGetter = _gateIsRotatedGetter;
            return rebuildPhysicsMethod != null && pillarAField != null && pillarBField != null && isRotatedGetter != null;
        }
    }
}
