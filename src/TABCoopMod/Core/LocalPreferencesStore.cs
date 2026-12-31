using System;
using System.IO;
using System.Text;
using DXVision;
using TABCoopMod.Patches;
using TABCoopMod.Sync;

namespace TABCoopMod.Core
{
    /// <summary>
    /// Persistent local-only player preferences stored in My Games\They Are Billions\TABCoopMod_Prefs.txt.
    /// These settings affect strictly local UI/audio presentation and never alter lockstep simulation state.
    /// </summary>
    public static class LocalPreferencesStore
    {
        private static readonly object _ioLock = new object();
        private static volatile bool _loaded;
        private static volatile bool _muteAllyAlerts = true; // Default: mute teammate under-attack/production alerts
        private static volatile DXKeys _towerGarrisonKey = DXKeys.F;
        private static volatile DXKeys _towerUngarrisonKey = DXKeys.V;
        private static float _towerGarrisonRadius = 40f;
        private static volatile int _languagePref; // 0 = Auto (follow game), 1 = Zh, 2 = En
        private static volatile bool _experimentalPhysicsOverride = true; // Enabled by default; host preference synced to clients via LobbyRoster/SessionStart
        private static volatile bool _experimentalParallelLogic = true; // Enabled by default; host preference synced to clients via LobbyRoster/SessionStart
        private static volatile DXKeys _adjutantPanelToggleKey = DXKeys.F8;
        private static volatile bool _adjutantPermanentReleaseOnRightClick; // Default false: right-click suspends 6s then auto-resumes

        // Pure-visual local performance & display toggles (100% local, zero lockstep/determinism impact)
        private static volatile bool _hideCosmeticColonists;
        private static volatile bool _reducedCombatVfx;
        private static volatile bool _smartLifeMeters;
        private static volatile bool _hideUnitRings;
        private static volatile bool _toggleLifeMetersMode;

        // Optional environment overrides for automated A/B benchmarks & asymmetric replay verification
        // (never written back to TABCoopMod_Prefs.txt).
        private static readonly bool? _envPerfAll = ReadEnvBool("TABCOOP_PERF_OPT_ALL");
        private static readonly bool? _envHideColonists = ReadEnvBool("TABCOOP_PERF_HIDE_COLONISTS");
        private static readonly bool? _envReducedVfx = ReadEnvBool("TABCOOP_PERF_REDUCED_VFX");
        private static readonly bool? _envSmartLifeMeters = ReadEnvBool("TABCOOP_PERF_SMART_LIFE_METERS");
        private static readonly bool? _envHideUnitRings = ReadEnvBool("TABCOOP_PERF_HIDE_UNIT_RINGS");
        private static readonly bool? _envToggleLifeMeters = ReadEnvBool("TABCOOP_TOGGLE_LIFE_METERS");

        private static bool? ReadEnvBool(string name)
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable(name);
                if (string.IsNullOrWhiteSpace(raw)) return null;
                raw = raw.Trim();
                if (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
                if (raw == "0" || raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
            }
            catch { }
            return null;
        }

        public enum ModLanguagePref
        {
            Auto = 0,
            Zh = 1,
            En = 2
        }

        // Local-only diagnostic counters for automated verification (never read by simulation logic).
        private static long _suppressedAttackAlerts;
        private static long _suppressedInfectedAlerts;
        private static long _suppressedCompletionAlerts;
        private static long _suppressedDeathVoices;
        private static long _suppressedMinimapBlinks;

        public static long SuppressedAttackAlerts => System.Threading.Interlocked.Read(ref _suppressedAttackAlerts);
        public static long SuppressedInfectedAlerts => System.Threading.Interlocked.Read(ref _suppressedInfectedAlerts);
        public static long SuppressedCompletionAlerts => System.Threading.Interlocked.Read(ref _suppressedCompletionAlerts);
        public static long SuppressedDeathVoices => System.Threading.Interlocked.Read(ref _suppressedDeathVoices);
        public static long SuppressedMinimapBlinks => System.Threading.Interlocked.Read(ref _suppressedMinimapBlinks);

        internal static void RecordSuppressedAttackAlert() => System.Threading.Interlocked.Increment(ref _suppressedAttackAlerts);
        internal static void RecordSuppressedInfectedAlert() => System.Threading.Interlocked.Increment(ref _suppressedInfectedAlerts);
        internal static void RecordSuppressedCompletionAlert() => System.Threading.Interlocked.Increment(ref _suppressedCompletionAlerts);
        internal static void RecordSuppressedDeathVoice() => System.Threading.Interlocked.Increment(ref _suppressedDeathVoices);
        internal static void RecordSuppressedMinimapBlink() => System.Threading.Interlocked.Increment(ref _suppressedMinimapBlinks);

        /// <summary>
        /// When true (default), suppresses teammate under-attack warnings, ordinary building infection alerts,
        /// teammate unit death voices, teammate ordinary building/unit completion notifications, and teammate
        /// 2-second minimap red attack blinking in Multi-Faction mode (CommandCenter infection still alerts all).
        /// </summary>
        public static bool MuteAllyAlerts
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _muteAllyAlerts;
            }
        }

        public static DXKeys TowerGarrisonKey
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _towerGarrisonKey;
            }
        }

        public static DXKeys TowerUngarrisonKey
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _towerUngarrisonKey;
            }
        }

        public static float TowerGarrisonRadius
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _towerGarrisonRadius;
            }
        }

        public static ModLanguagePref LanguagePreference
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return (ModLanguagePref)_languagePref;
            }
        }

        /// <summary>
        /// Persistent Host default preference for the fixed-point deterministic physics engine
        /// (default true). Can be disabled via TABCoopMod_Prefs.txt (deterministic_physics_engine=0)
        /// or TABCOOP_DET_PHYSICS=0 for legacy Chipmunk2D fallback. Synchronized via LobbyRosterSync &amp; SessionStart.
        /// </summary>
        public static bool ExperimentalPhysicsOverride
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _experimentalPhysicsOverride;
            }
        }

        /// <summary>
        /// Persistent Host default preference for the two-phase parallel logic executor
        /// (default true). Can be disabled via TABCoopMod_Prefs.txt (parallel_logic_engine=0)
        /// or TABCOOP_EXP_PAR_LOGIC=0 for legacy sequential fallback. Synchronized via LobbyRosterSync &amp; SessionStart.
        /// </summary>
        public static bool ExperimentalParallelLogic
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _experimentalParallelLogic;
            }
        }

        public static DXKeys AdjutantPanelToggleKey
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _adjutantPanelToggleKey;
            }
        }

        public static bool AdjutantPermanentReleaseOnRightClick
        {
            get
            {
                if (!_loaded) EnsureLoaded();
                return _adjutantPermanentReleaseOnRightClick;
            }
        }

        /// <summary>
        /// Local pure-visual toggle: suppress spawning new street colonists and hide existing
        /// cosmetic street colonists (0x8000... local colonists also skip logic update).
        /// </summary>
        public static bool HideCosmeticColonists
        {
            get
            {
                if (_envHideColonists.HasValue) return _envHideColonists.Value;
                if (_envPerfAll.HasValue) return _envPerfAll.Value;
                if (!_loaded) EnsureLoaded();
                return _hideCosmeticColonists;
            }
        }

        /// <summary>
        /// Local pure-visual toggle: skip pure-visual blood splatter, hit sparks, explosion sprites,
        /// muzzle flashes, and smoke puffs (projectile &amp; damage simulation remain 100% untouched).
        /// </summary>
        public static bool ReducedCombatVfx
        {
            get
            {
                if (_envReducedVfx.HasValue) return _envReducedVfx.Value;
                if (_envPerfAll.HasValue) return _envPerfAll.Value;
                if (!_loaded) EnsureLoaded();
                return _reducedCombatVfx;
            }
        }

        /// <summary>
        /// Local pure-visual toggle: hide full-HP unit/building health bars even when Alt
        /// (DisplayAllLifeMeters) is active, while keeping damaged, selected, and hovered bars visible.
        /// </summary>
        public static bool SmartLifeMeters
        {
            get
            {
                if (_envSmartLifeMeters.HasValue) return _envSmartLifeMeters.Value;
                if (_envPerfAll.HasValue) return _envPerfAll.Value;
                if (!_loaded) EnsureLoaded();
                return _smartLifeMeters;
            }
        }

        /// <summary>
        /// Local pure-visual toggle: hide ally/faction ownership circles drawn under units.
        /// </summary>
        public static bool HideUnitRings
        {
            get
            {
                if (_envHideUnitRings.HasValue) return _envHideUnitRings.Value;
                if (_envPerfAll.HasValue) return _envPerfAll.Value;
                if (!_loaded) EnsureLoaded();
                return _hideUnitRings;
            }
        }

        /// <summary>
        /// Local display toggle: turns the native ShowLifeMeters key (default Alt, or any custom
        /// binding in Configuration.txt) from hold-to-show into single-press toggle ON/OFF.
        /// </summary>
        public static bool ToggleLifeMetersMode
        {
            get
            {
                if (_envToggleLifeMeters.HasValue) return _envToggleLifeMeters.Value;
                if (!_loaded) EnsureLoaded();
                return _toggleLifeMetersMode;
            }
        }

        public static int GetActiveLocalPerfOptCount(bool includeCoopOnly)
        {
            int c = 0;
            if (HideCosmeticColonists) c++;
            if (ReducedCombatVfx) c++;
            if (SmartLifeMeters) c++;
            if (includeCoopOnly && HideUnitRings) c++;
            return c;
        }

        public static void EnsureLoaded()
        {
            if (_loaded) return;
            lock (_ioLock)
            {
                if (_loaded) return;
                try
                {
                    string path = GetFilePath();
                    if (!File.Exists(path)) return;

                    foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
                    {
                        string line = (raw ?? string.Empty).Trim();
                        if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                            continue;

                        int eq = line.IndexOf('=');
                        if (eq <= 0) continue;

                        string key = line.Substring(0, eq).Trim();
                        string value = line.Substring(eq + 1).Trim();
                        if (key.Equals("mute_ally_alerts", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _muteAllyAlerts = false;
                            else if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _muteAllyAlerts = true;
                        }
                        else if (key.Equals("tower_garrison_key", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Enum.TryParse<DXKeys>(value, true, out var parsedGarrisonKey))
                                _towerGarrisonKey = parsedGarrisonKey;
                        }
                        else if (key.Equals("tower_ungarrison_key", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Enum.TryParse<DXKeys>(value, true, out var parsedUngarrisonKey))
                                _towerUngarrisonKey = parsedUngarrisonKey;
                        }
                        else if (key.Equals("tower_garrison_radius", StringComparison.OrdinalIgnoreCase))
                        {
                            if (float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float parsedRadius))
                                _towerGarrisonRadius = Math.Max(0f, Math.Min(512f, parsedRadius));
                        }
                        else if (key.Equals("language", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value.Equals("zh", StringComparison.OrdinalIgnoreCase) || value.Equals("chs", StringComparison.OrdinalIgnoreCase))
                                _languagePref = (int)ModLanguagePref.Zh;
                            else if (value.Equals("en", StringComparison.OrdinalIgnoreCase))
                                _languagePref = (int)ModLanguagePref.En;
                            else
                                _languagePref = (int)ModLanguagePref.Auto;
                        }
                        else if (key.Equals("deterministic_physics_engine", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _experimentalPhysicsOverride = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _experimentalPhysicsOverride = false;
                        }
                        else if (key.Equals("parallel_logic_engine", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _experimentalParallelLogic = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _experimentalParallelLogic = false;
                        }
                        // Legacy experimental_physics_override / experimental_parallel_logic keys are intentionally
                        // ignored on upgrade because pre-graduation versions persisted =0 automatically whenever
                        // any unrelated preference was saved.
                        else if (key.Equals("adjutant_panel_key", StringComparison.OrdinalIgnoreCase))
                        {
                            if (Enum.TryParse<DXKeys>(value, true, out var parsedAdjKey))
                                _adjutantPanelToggleKey = parsedAdjKey;
                        }
                        else if (key.Equals("adjutant_perm_release_right_click", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _adjutantPermanentReleaseOnRightClick = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _adjutantPermanentReleaseOnRightClick = false;
                        }
                        else if (key.Equals("perf_hide_colonists", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _hideCosmeticColonists = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _hideCosmeticColonists = false;
                        }
                        else if (key.Equals("perf_reduced_vfx", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _reducedCombatVfx = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _reducedCombatVfx = false;
                        }
                        else if (key.Equals("perf_smart_life_meters", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _smartLifeMeters = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _smartLifeMeters = false;
                        }
                        else if (key.Equals("perf_hide_unit_rings", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _hideUnitRings = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _hideUnitRings = false;
                        }
                        else if (key.Equals("toggle_life_meters", StringComparison.OrdinalIgnoreCase))
                        {
                            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase))
                                _toggleLifeMetersMode = true;
                            else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase))
                                _toggleLifeMetersMode = false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalPreferencesStore] Load failed: {ex.Message}");
                }
                finally
                {
                    _loaded = true;
                }
            }
        }

        public static void SetMuteAllyAlerts(bool mute)
        {
            EnsureLoaded();
            if (_muteAllyAlerts == mute) return;
            _muteAllyAlerts = mute;
            Save();
            ModLogger.Info($"[LocalPreferencesStore] MuteAllyAlerts set to {mute} (local player P{CommandInterceptor.LocalPlayerId}).");
        }

        public static bool ToggleMuteAllyAlerts()
        {
            bool next = !MuteAllyAlerts;
            SetMuteAllyAlerts(next);
            return next;
        }

        public static void SetTowerGarrisonPreferences(DXKeys? garrisonKey = null, DXKeys? ungarrisonKey = null, float? radius = null)
        {
            EnsureLoaded();
            bool changed = false;
            if (garrisonKey.HasValue && _towerGarrisonKey != garrisonKey.Value)
            {
                _towerGarrisonKey = garrisonKey.Value;
                changed = true;
            }
            if (ungarrisonKey.HasValue && _towerUngarrisonKey != ungarrisonKey.Value)
            {
                _towerUngarrisonKey = ungarrisonKey.Value;
                changed = true;
            }
            if (radius.HasValue)
            {
                float clamped = Math.Max(0f, Math.Min(512f, radius.Value));
                if (Math.Abs(_towerGarrisonRadius - clamped) > 0.001f)
                {
                    _towerGarrisonRadius = clamped;
                    changed = true;
                }
            }
            if (changed)
            {
                Save();
                ModLogger.Info($"[LocalPreferencesStore] Updated tower garrison prefs: garrisonKey={_towerGarrisonKey}, ungarrisonKey={_towerUngarrisonKey}, radius={_towerGarrisonRadius:0.#}");
            }
        }

        public static void SetLanguagePreference(ModLanguagePref pref)
        {
            EnsureLoaded();
            int next = (int)pref;
            if (_languagePref == next) return;
            _languagePref = next;
            Save();
            ModLogger.Info($"[LocalPreferencesStore] Language preference set to {pref}.");
        }

        public static ModLanguagePref CycleLanguagePreference()
        {
            ModLanguagePref cur = LanguagePreference;
            ModLanguagePref next = cur == ModLanguagePref.Auto
                ? ModLanguagePref.Zh
                : (cur == ModLanguagePref.Zh ? ModLanguagePref.En : ModLanguagePref.Auto);
            SetLanguagePreference(next);
            return next;
        }

        public static void SetExperimentalPhysicsOverride(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_experimentalPhysicsOverride == enabled) return;
            _experimentalPhysicsOverride = enabled;
            if (persist) Save();
            ModLogger.Info($"[LocalPreferencesStore] ExperimentalPhysicsOverride set to {enabled}.");
        }

        public static bool ToggleExperimentalPhysicsOverride()
        {
            bool next = !ExperimentalPhysicsOverride;
            SetExperimentalPhysicsOverride(next);
            return next;
        }

        public static void SetExperimentalParallelLogic(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_experimentalParallelLogic == enabled) return;
            _experimentalParallelLogic = enabled;
            if (persist) Save();
            ModLogger.Info($"[LocalPreferencesStore] ExperimentalParallelLogic set to {enabled}.");
        }

        public static bool ToggleExperimentalParallelLogic()
        {
            bool next = !ExperimentalParallelLogic;
            SetExperimentalParallelLogic(next);
            return next;
        }

        /// <summary>
        /// Pure parser helper for engine compatibility fallback preferences (used by unit tests
        /// to verify legacy key migration and explicit opt-out keys without touching user disk files).
        /// </summary>
        internal static (bool DetPhysics, bool ParLogic) ParseEngineFallbackPrefs(System.Collections.Generic.IEnumerable<string> lines)
        {
            bool detPhys = true;
            bool parLogic = true;
            if (lines == null) return (detPhys, parLogic);

            foreach (string raw in lines)
            {
                string line = (raw ?? string.Empty).Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                if (key.Equals("deterministic_physics_engine", StringComparison.OrdinalIgnoreCase))
                {
                    if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) detPhys = true;
                    else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)) detPhys = false;
                }
                else if (key.Equals("parallel_logic_engine", StringComparison.OrdinalIgnoreCase))
                {
                    if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) parLogic = true;
                    else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)) parLogic = false;
                }
            }
            return (detPhys, parLogic);
        }

        public static void SetAdjutantPermanentReleaseOnRightClick(bool permanentRelease, bool persist = true)
        {
            EnsureLoaded();
            if (_adjutantPermanentReleaseOnRightClick == permanentRelease) return;
            _adjutantPermanentReleaseOnRightClick = permanentRelease;
            if (persist) Save();
            ModLogger.Info($"[LocalPreferencesStore] AdjutantPermanentReleaseOnRightClick set to {permanentRelease}.");
        }

        public static bool ToggleAdjutantPermanentReleaseOnRightClick()
        {
            bool next = !AdjutantPermanentReleaseOnRightClick;
            SetAdjutantPermanentReleaseOnRightClick(next);
            return next;
        }

        public static void SetHideCosmeticColonists(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_hideCosmeticColonists == enabled) return;
            _hideCosmeticColonists = enabled;
            if (persist) Save();
            Patches.LocalPerfColonistVisualPatch.ApplyColonistVisibilityNow(HideCosmeticColonists);
            ModLogger.Info($"[LocalPreferencesStore] HideCosmeticColonists set to {enabled}.");
        }

        public static bool ToggleHideCosmeticColonists()
        {
            bool next = !HideCosmeticColonists;
            SetHideCosmeticColonists(next);
            return next;
        }

        public static void SetReducedCombatVfx(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_reducedCombatVfx == enabled) return;
            _reducedCombatVfx = enabled;
            if (persist) Save();
            ModLogger.Info($"[LocalPreferencesStore] ReducedCombatVfx set to {enabled}.");
        }

        public static bool ToggleReducedCombatVfx()
        {
            bool next = !ReducedCombatVfx;
            SetReducedCombatVfx(next);
            return next;
        }

        public static void SetSmartLifeMeters(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_smartLifeMeters == enabled) return;
            _smartLifeMeters = enabled;
            if (persist) Save();
            ModLogger.Info($"[LocalPreferencesStore] SmartLifeMeters set to {enabled}.");
        }

        public static bool ToggleSmartLifeMeters()
        {
            bool next = !SmartLifeMeters;
            SetSmartLifeMeters(next);
            return next;
        }

        public static void SetHideUnitRings(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_hideUnitRings == enabled) return;
            _hideUnitRings = enabled;
            if (persist) Save();
            if (HideUnitRings)
                UI.AllyOverlayRenderer.ClearUnitFactionRings();
            ModLogger.Info($"[LocalPreferencesStore] HideUnitRings set to {enabled}.");
        }

        public static bool ToggleHideUnitRings()
        {
            bool next = !HideUnitRings;
            SetHideUnitRings(next);
            return next;
        }

        public static void SetToggleLifeMetersMode(bool enabled, bool persist = true)
        {
            EnsureLoaded();
            if (_toggleLifeMetersMode == enabled) return;
            _toggleLifeMetersMode = enabled;
            if (persist) Save();
            Determinism.CLifeSetShowAllMetersTestPatch.OnToggleModeChanged(ToggleLifeMetersMode);
            ModLogger.Info($"[LocalPreferencesStore] ToggleLifeMetersMode set to {enabled}.");
        }

        public static bool ToggleToggleLifeMetersMode()
        {
            bool next = !ToggleLifeMetersMode;
            SetToggleLifeMetersMode(next);
            return next;
        }

        /// <summary>
        /// Pure parser helper for local pure-visual performance &amp; display preferences (used by unit tests
        /// without touching user disk files).
        /// </summary>
        internal static (bool HideColonists, bool ReducedVfx, bool SmartLifeMeters, bool HideUnitRings, bool ToggleLifeMeters)
            ParseLocalPerfPrefs(System.Collections.Generic.IEnumerable<string> lines)
        {
            bool hideCol = false, redVfx = false, smartHp = false, hideRings = false, toggleHp = false;
            if (lines == null) return (hideCol, redVfx, smartHp, hideRings, toggleHp);
            foreach (string raw in lines)
            {
                string line = (raw ?? string.Empty).Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string value = line.Substring(eq + 1).Trim();
                bool? parsed = null;
                if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase)) parsed = true;
                else if (value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)) parsed = false;
                if (!parsed.HasValue) continue;

                if (key.Equals("perf_hide_colonists", StringComparison.OrdinalIgnoreCase)) hideCol = parsed.Value;
                else if (key.Equals("perf_reduced_vfx", StringComparison.OrdinalIgnoreCase)) redVfx = parsed.Value;
                else if (key.Equals("perf_smart_life_meters", StringComparison.OrdinalIgnoreCase)) smartHp = parsed.Value;
                else if (key.Equals("perf_hide_unit_rings", StringComparison.OrdinalIgnoreCase)) hideRings = parsed.Value;
                else if (key.Equals("toggle_life_meters", StringComparison.OrdinalIgnoreCase)) toggleHp = parsed.Value;
            }
            return (hideCol, redVfx, smartHp, hideRings, toggleHp);
        }

        /// <summary>
        /// Pure read-only check whether local alerts/voices/blinks for <paramref name="entity"/> should be suppressed.
        /// Never mutates FactionOwnershipTracker state so asymmetric toggle settings across peers remain 100% lockstep-safe.
        /// </summary>
        public static bool ShouldMuteAllyEntity(DXEntity entity, bool keepCommandCenter = false)
        {
            if (entity == null || !CoopSessionManager.IsMultiFactionActive || !FactionOwnershipTracker.IsInitialized || !MuteAllyAlerts)
                return false;

            if (keepCommandCenter && GameBridge.IsCommandCenter(entity))
                return false;

            byte owner = FactionOwnershipTracker.PeekOwnerReadOnly(entity);
            return owner >= 1 && owner <= 3 && owner != CommandInterceptor.LocalPlayerId;
        }

        private static void Save()
        {
            lock (_ioLock)
            {
                try
                {
                    string path = GetFilePath();
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var sb = new StringBuilder();
                    sb.AppendLine("# TABCoopMod local player preferences");
                    sb.AppendLine("mute_ally_alerts=" + (_muteAllyAlerts ? "1" : "0"));
                    sb.AppendLine("# Native one-click tower garrison / ungarrison (DXKeys enum name, e.g. F, V, None; radius 0 = unlimited)");
                    sb.AppendLine("tower_garrison_key=" + _towerGarrisonKey);
                    sb.AppendLine("tower_ungarrison_key=" + _towerUngarrisonKey);
                    sb.AppendLine("tower_garrison_radius=" + _towerGarrisonRadius.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
                    string langStr = _languagePref == (int)ModLanguagePref.Zh
                        ? "zh"
                        : (_languagePref == (int)ModLanguagePref.En ? "en" : "auto");
                    sb.AppendLine("# Mod UI language: auto (follow game), zh, en");
                    sb.AppendLine("language=" + langStr);
                    sb.AppendLine("# Sync engine compatibility fallback (default 1 = enabled; set 0 only if a rare custom map/mod hits an engine issue)");
                    sb.AppendLine("deterministic_physics_engine=" + (_experimentalPhysicsOverride ? "1" : "0"));
                    sb.AppendLine("parallel_logic_engine=" + (_experimentalParallelLogic ? "1" : "0"));
                    sb.AppendLine("# Tactical Adjutant unit micro-assist HUDhotkey (e.g. F8, None) & right-click release mode (0 = 6s temp suspend, 1 = permanent)");
                    sb.AppendLine("adjutant_panel_key=" + _adjutantPanelToggleKey);
                    sb.AppendLine("adjutant_perm_release_right_click=" + (_adjutantPermanentReleaseOnRightClick ? "1" : "0"));
                    sb.AppendLine("# Local pure-visual performance & display options (100% client-side, never affects co-op lockstep sync)");
                    sb.AppendLine("perf_hide_colonists=" + (_hideCosmeticColonists ? "1" : "0"));
                    sb.AppendLine("perf_reduced_vfx=" + (_reducedCombatVfx ? "1" : "0"));
                    sb.AppendLine("perf_smart_life_meters=" + (_smartLifeMeters ? "1" : "0"));
                    sb.AppendLine("perf_hide_unit_rings=" + (_hideUnitRings ? "1" : "0"));
                    sb.AppendLine("toggle_life_meters=" + (_toggleLifeMetersMode ? "1" : "0"));
                    File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
                }
                catch (Exception ex)
                {
                    ModLogger.Warn($"[LocalPreferencesStore] Save failed: {ex.Message}");
                }
            }
        }

        private static string GetFilePath()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "My Games",
                "They Are Billions",
                "TABCoopMod_Prefs.txt");
        }
    }
}
