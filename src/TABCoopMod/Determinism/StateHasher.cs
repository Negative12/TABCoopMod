using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DXVision;
using TABCoopMod.Core;

namespace TABCoopMod.Determinism
{
    /// <summary>
    /// O(N) FNV-1a 64-bit state checksum, order-independent over DXGame.Current.Entities.
    /// v2 adds projectile, production-queue and reservation sub-checksums so combat and economy
    /// divergence is detected, not just unit movement and HP.
    ///
    /// IMPORTANT: the game's ZXEntity / CCommandable / ZXLevelState classes are internal, so this
    /// hasher only touches the public DXEntity surface directly and reads ZX-specific data through
    /// reflection helpers on GameBridge. Never cast an entity to ZXEntity here (TypeAccessException).
    /// </summary>
    public static class StateHasher
    {
        public const int HashVersion = 3;
        public const int BucketCount = 16;
        public const int EpochTicks = 60;

        private static PropertyInfo[] _reservationProps;
        private static Type _reservationStateType;
        private static bool _reflectionWarned;

        private const byte FlagIgnore = 1;
        private const byte FlagProjectile = 2;
        private const byte FlagZombie = 4;
        private const byte FlagStructure = 8;
        private const byte FlagBuilding = 16;
        private static readonly Dictionary<Type, byte> _entityTypeFlags = new Dictionary<Type, byte>();

        public struct EntityPosSample
        {
            public ulong Id;
            public float X;
            public float Y;
            public int Life;
            public bool IsDynamic;
            public bool IsStructure;
            public bool IsInfected;
            public bool HasTargetMeta;
            public bool IsZombie;
            public ulong TargetEntityId;
            public float MoveX;
            public float MoveY;
        }

        public struct ProdQueueSample
        {
            public ulong EntityId;
            public int[] CommandIds;
        }

        public struct LevelStateSnapshotDigest
        {
            public int SimTick;
            public int GameTimeMs;
            public int Gold, Wood, Stone, Iron, Oil;
            public int EntityCount;
            public int NonZombieEntityCount;
            public long PosChecksum, CoarsePosChecksum, LifeChecksum, ZombieAggroChecksum, ProjectileChecksum, ProductionChecksum, ReservationChecksum;
            public int ProjectileCount, QueuedOrderCount, AggroZombieCount;
            public ulong CommandCenterStateHash;
            public ulong[] PosBuckets;
            public ulong[] LifeBuckets;
            public ulong[] EntityBuckets;
            public ulong HardHash;
            public ulong FullHash;

            public override string ToString()
            {
                return $"Tick={SimTick}, Time={GameTimeMs}ms, Res=({Gold}G/{Wood}W/{Stone}S/{Iron}I/{Oil}O), Entities={EntityCount}(NonZ={NonZombieEntityCount}), " +
                       $"Aggro={AggroZombieCount}, Proj={ProjectileCount}, Queued={QueuedOrderCount}, Hard=0x{HardHash:X16}, Hash=0x{FullHash:X16}";
            }
        }

        private sealed class DigestAccumulators
        {
            public int EntityCount;
            public int NonZombieEntityCount;
            public int ProjectileCount;
            public int QueuedOrderCount;
            public int AggroZombieCount;
            public long PosChecksum;
            public long CoarsePosChecksum;
            public long LifeChecksum;
            public long ZombieAggroChecksum;
            public long ProjectileChecksum;
            public long ProductionChecksum;
            public ulong[] PosBuckets;
            public ulong[] LifeBuckets;
            public ulong[] EntityBuckets;
            public List<EntityPosSample> DynamicPositions;
            public List<ProdQueueSample> ProdQueues;
            public bool SampleTargetMeta;

            public void Reset(bool allocateBuckets, List<EntityPosSample> dynamicOut, List<ProdQueueSample> prodQueuesOut = null, bool sampleTargetMeta = false)
            {
                EntityCount = 0;
                NonZombieEntityCount = 0;
                ProjectileCount = 0;
                QueuedOrderCount = 0;
                AggroZombieCount = 0;
                PosChecksum = 0;
                CoarsePosChecksum = 0;
                LifeChecksum = 0;
                ZombieAggroChecksum = 0;
                ProjectileChecksum = 0;
                ProductionChecksum = 0;
                PosBuckets = allocateBuckets ? new ulong[BucketCount] : null;
                LifeBuckets = allocateBuckets ? new ulong[BucketCount] : null;
                EntityBuckets = allocateBuckets ? new ulong[BucketCount] : null;
                DynamicPositions = dynamicOut;
                ProdQueues = prodQueuesOut;
                SampleTargetMeta = sampleTargetMeta;
            }
        }

        /// <summary>
        /// Splits the per-epoch entity hashing, reflection inspection and position sampling evenly
        /// across 60 consecutive simulation ticks (1/60 of entities per tick by ID % 60), so Host
        /// and Client eliminate periodic 60-tick CPU spikes while remaining lockstep-identical.
        /// </summary>
        public sealed class IncrementalEpochHasher
        {
            private readonly DigestAccumulators _acc = new DigestAccumulators();
            private readonly List<DXEntity>[] _slotBuckets = new List<DXEntity>[EpochTicks];
            private int _lastSteppedTick = -1;
            private bool _inEpoch;

            public void Reset()
            {
                _inEpoch = false;
                _lastSteppedTick = -1;
                _acc.Reset(allocateBuckets: false, dynamicOut: null);
                for (int i = 0; i < EpochTicks; i++)
                    _slotBuckets[i]?.Clear();
            }

            public bool Step(int curTick, out LevelStateSnapshotDigest digest, out List<EntityPosSample> dynamicPositions, out List<ProdQueueSample> prodQueues)
            {
                digest = default;
                dynamicPositions = null;
                prodQueues = null;

                var game = DXGame.Current;
                object ls = GameBridge.CurrentLevelState;
                if (game == null || ls == null || curTick <= 0 || curTick == _lastSteppedTick)
                    return false;

                if (_inEpoch && curTick != _lastSteppedTick + 1)
                    _inEpoch = false;

                _lastSteppedTick = curTick;
                int slot = (curTick - 1) % EpochTicks;

                if (!_inEpoch)
                {
                    if (slot != 0)
                        return false;
                    bool sampleTargets = Sync.CoopSessionManager.IsInSyncedLevel
                        && !Sync.CoopSessionManager.IsStrictMode
                        && Sync.CoopSessionManager.EnableAsyncPosAlign
                        && Sync.CoopSessionManager.Transport != null
                        && Sync.CoopSessionManager.Transport.IsHost;
                    _acc.Reset(
                        allocateBuckets: true,
                        dynamicOut: new List<EntityPosSample>(2048),
                        prodQueuesOut: new List<ProdQueueSample>(16),
                        sampleTargetMeta: sampleTargets);
                    PartitionEntitiesForEpoch(game);
                    _inEpoch = true;
                }

                List<DXEntity> bucket = _slotBuckets[slot];
                if (bucket != null)
                {
                    int n = bucket.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var entity = bucket[i];
                        if (entity == null || entity.Disposed)
                            continue;
                        AccumulateEntity(entity, _acc);
                    }
                    bucket.Clear();
                }

                if (slot != EpochTicks - 1)
                    return false;

                _inEpoch = false;
                digest = FinalizeDigest(game, ls, curTick, _acc);
                dynamicPositions = _acc.DynamicPositions;
                prodQueues = _acc.ProdQueues;
                _acc.DynamicPositions = null;
                _acc.ProdQueues = null;
                _acc.PosBuckets = null;
                return true;
            }

            private void PartitionEntitiesForEpoch(DXGame game)
            {
                for (int i = 0; i < EpochTicks; i++)
                {
                    if (_slotBuckets[i] == null)
                        _slotBuckets[i] = new List<DXEntity>(256);
                    else
                        _slotBuckets[i].Clear();
                }

                // Single full-list partition pass at slot 0 filters out ~100k ignored ambient/visual bare DXEntities
                // once per 60-tick epoch instead of modulo-checking 128k entities on every single tick.
                var fastEntities = GameBridge.GetEntitiesList(game);
                if (fastEntities != null)
                {
                    int n = fastEntities.Count;
                    for (int i = 0; i < n; i++)
                    {
                        var entity = fastEntities[i];
                        if (entity == null || entity.Disposed) continue;
                        if ((entity.ID & 0x8000000000000000UL) != 0) continue;
                        int targetSlot = ResolveEpochBucketSlot(entity);
                        if (targetSlot < 0) continue;
                        _slotBuckets[targetSlot].Add(entity);
                    }
                }
                else if (game.Entities != null)
                {
                    foreach (var entity in game.Entities)
                    {
                        if (entity == null || entity.Disposed) continue;
                        if ((entity.ID & 0x8000000000000000UL) != 0) continue;
                        int targetSlot = ResolveEpochBucketSlot(entity);
                        if (targetSlot < 0) continue;
                        _slotBuckets[targetSlot].Add(entity);
                    }
                }
            }

            private static int ResolveEpochBucketSlot(DXEntity entity)
            {
                byte flags = GetOrClassifyEntityType(entity);
                if ((flags & FlagIgnore) != 0)
                    return -1;

                // Sample dynamic non-zombie units (player combat/worker units) on the final tick of the
                // 60-tick epoch so their sampled (X, Y) matches digest.SimTick with zero phase skew
                // against deterministic commands and HasUnitOrderSinceTick.
                if ((flags & (FlagZombie | FlagStructure | FlagProjectile)) == 0
                    && entity.PhysicalType == DXBodyType.Dynamic)
                {
                    return EpochTicks - 1;
                }

                return (int)(entity.ID % (ulong)EpochTicks);
            }
        }

        public static LevelStateSnapshotDigest ComputeDigest(List<EntityPosSample> outDynamicPositions = null, List<ProdQueueSample> outProdQueues = null)
        {
            var game = DXGame.Current;
            object ls = GameBridge.CurrentLevelState;
            if (game == null || ls == null)
                return new LevelStateSnapshotDigest();

            var acc = new DigestAccumulators();
            acc.Reset(allocateBuckets: true, dynamicOut: outDynamicPositions, prodQueuesOut: outProdQueues);

            if (game.Entities != null)
            {
                foreach (var entity in game.Entities)
                {
                    if (entity == null || entity.Disposed)
                        continue;
                    if ((entity.ID & 0x8000000000000000UL) != 0)
                        continue;
                    AccumulateEntity(entity, acc);
                }
            }

            return FinalizeDigest(game, ls, game.IAIterationInt, acc);
        }

        private static byte GetOrClassifyEntityType(DXEntity entity)
        {
            Type entityType = entity.GetType();
            if (!_entityTypeFlags.TryGetValue(entityType, out byte flags))
            {
                string typeName = entityType.Name;
                if (entityType == typeof(DXEntity)
                    || string.Equals(typeName, "Raven", StringComparison.Ordinal)
                    || string.Equals(typeName, "Rat", StringComparison.Ordinal)
                    || GameBridge.IsColonistType(entityType))
                    flags = FlagIgnore;
                else if (IsProjectileName(typeName)
                    || string.Equals(typeName, "ZXExplosion", StringComparison.Ordinal)
                    || string.Equals(typeName, "Fire", StringComparison.Ordinal))
                    flags = FlagProjectile;
                else if (GameBridge.IsZombieType(entityType))
                    flags = FlagZombie;
                else if (GameBridge.IsStructureType(entityType))
                {
                    flags = FlagStructure;
                    if (GameBridge.TypeBuilding != null && GameBridge.TypeBuilding.IsAssignableFrom(entityType))
                        flags |= FlagBuilding;
                }
                _entityTypeFlags[entityType] = flags;
            }
            return flags;
        }

        private static void AccumulateEntity(DXEntity entity, DigestAccumulators acc)
        {
            // Bare DXEntity instances (e.g. blood/hit sprites) and non-interactive ambient birds
            // (Raven) are purely visual/ambient and do not affect simulation state.
            byte flags = GetOrClassifyEntityType(entity);
            if ((flags & FlagIgnore) != 0)
                return;

            float px = entity.Position.X;
            float py = entity.Position.Y;
            long qx = (long)Math.Round(px * 100f);
            long qy = (long)Math.Round(py * 100f);

            int lifeValue = GameBridge.GetLifeValue(entity);

            if ((flags & FlagProjectile) != 0)
            {
                acc.ProjectileCount++;
                acc.ProjectileChecksum += (long)entity.ID ^ (qx * 92837111L) ^ (qy * 689287499L) ^ (lifeValue * 283923481L);
                return;
            }

            bool isDynamic = entity.PhysicalType == DXBodyType.Dynamic;
            bool isStructure = (flags & FlagStructure) != 0;
            bool isZombie = (flags & FlagZombie) != 0;
            bool isInfected = (flags & FlagBuilding) != 0 && GameBridge.IsBuildingInfected(entity);
            // Dynamic bodies carry position + HP (and amortized host target metadata) for async alignment;
            // static structures / HP entities are sampled too so host-authoritative HP and static structure correction cover them.
            // Dead zombie corpses (lifeValue <= 0) are still included in DynamicPositions so AsyncPosAlign can
            // propagate immediate death/favor-kill fixes, but excluded from EntityCount and checksums below so
            // 6-second corpse fade-out timing differences never inflate entityDelta or trigger false reloads.
            if (acc.DynamicPositions != null && (isDynamic || isStructure || lifeValue > 0))
            {
                bool hasTgt = isDynamic && acc.SampleTargetMeta && (!isZombie || lifeValue > 0);
                ulong targetId = 0UL;
                float moveX = float.NaN;
                float moveY = float.NaN;
                if (hasTgt)
                    GameBridge.GetEntityCombatAndMoveTargets(entity, out targetId, out moveX, out moveY);
                acc.DynamicPositions.Add(new EntityPosSample
                {
                    Id = entity.ID,
                    X = px,
                    Y = py,
                    Life = lifeValue,
                    IsDynamic = isDynamic,
                    IsStructure = isStructure,
                    IsInfected = isInfected,
                    HasTargetMeta = hasTgt,
                    IsZombie = isZombie,
                    TargetEntityId = targetId,
                    MoveX = moveX,
                    MoveY = moveY
                });
            }

            if (isZombie && lifeValue <= 0)
                return;

            // Projectiles and fading dead zombie corpses are transient effects and excluded from EntityCount
            // so arrow flight or 6s corpse pool-return timing never triggers structural EntityCount reloads.
            acc.EntityCount++;
            if (!isZombie)
                acc.NonZombieEntityCount++;

            int bucketIdx = (int)(entity.ID & (ulong)(BucketCount - 1));
            long posMix = (long)entity.ID ^ (qx * 73856093L) ^ (qy * 19349663L);
            acc.PosChecksum += posMix;
            if (acc.PosBuckets != null)
                acc.PosBuckets[bucketIdx] += unchecked((ulong)posMix);

            long cx = (long)Math.Floor(px * 0.5f);
            long cy = (long)Math.Floor(py * 0.5f);
            acc.CoarsePosChecksum += (long)entity.ID ^ (cx * 73856093L) ^ (cy * 19349663L);
            bool isInsideBuilding = isDynamic && !isZombie && !isStructure && GameBridge.HasInsideBuildingComponent(entity);
            long lifeMix = (long)entity.ID
                ^ (lifeValue * 83492791L)
                ^ (isInfected ? 0x517CC1B727220A95L : 0L)
                ^ (isInsideBuilding ? 0x243F6A8885A308D3L : 0L);
            acc.LifeChecksum += lifeMix;
            if (acc.LifeBuckets != null)
                acc.LifeBuckets[bucketIdx] += unchecked((ulong)lifeMix);
            if (acc.EntityBuckets != null)
                acc.EntityBuckets[bucketIdx] += unchecked((ulong)((long)entity.ID * 2654435761L) ^ 0x9E3779B97F4A7C15UL);

            if (isDynamic && (flags & FlagZombie) != 0)
            {
                long aggroSig = GameBridge.GetZombieAggroSignature(entity, out bool isAlerted);
                if (isAlerted)
                {
                    acc.AggroZombieCount++;
                    acc.ZombieAggroChecksum += aggroSig;
                }
            }

            if ((flags & FlagZombie) == 0)
                acc.QueuedOrderCount += MixQueue(entity, ref acc.ProductionChecksum, acc.ProdQueues);
        }

        private static LevelStateSnapshotDigest FinalizeDigest(DXGame game, object ls, int simTick, DigestAccumulators acc)
        {
            var digest = new LevelStateSnapshotDigest();
            ulong hash = 14695981039346656037UL;
            void Mix(long val)
            {
                hash ^= (ulong)val;
                hash *= 1099511628211UL;
            }

            bool swappedToP1 = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                && TABCoopMod.Sync.FactionContextManager.IsInitialized;
            if (swappedToP1)
            {
                if (simTick > 0)
                    TABCoopMod.Sync.FactionContextManager.RecalculateAllFactions();
                TABCoopMod.Sync.FactionContextManager.PushContext(1);
            }
            else if (simTick > 0
                && LockstepClock.IsDeterministicModeActive
                && !LockstepClock.LoadingLevel)
            {
                GameBridge.CallLevelStateRecalculate();
            }

            long reservationChecksum;
            long fullSupplyAndReservationChecksum;
            try
            {
                digest.SimTick = simTick;
                digest.GameTimeMs = game.GameTimeInt;
                if (swappedToP1)
                {
                    TABCoopMod.Sync.FactionContextManager.GetTotalResourceStocks(
                        out digest.Gold, out digest.Wood, out digest.Stone, out digest.Iron, out digest.Oil);
                }
                else
                {
                    digest.Gold = GameBridge.GetLevelInt("Gold");
                    digest.Wood = GameBridge.GetLevelInt("Wood");
                    digest.Stone = GameBridge.GetLevelInt("Stone");
                    digest.Iron = GameBridge.GetLevelInt("Iron");
                    digest.Oil = GameBridge.GetLevelInt("Oil");
                }

                Mix(HashVersion);
                Mix(digest.SimTick);
                Mix(digest.GameTimeMs);
                Mix(digest.Gold);
                Mix(digest.Wood);
                Mix(digest.Stone);
                Mix(digest.Iron);
                Mix(digest.Oil);

                reservationChecksum = MixLedgerReservationsOnly(ls);
                fullSupplyAndReservationChecksum = MixReservations(ls);
            }
            finally
            {
                if (swappedToP1)
                    TABCoopMod.Sync.FactionContextManager.PopContext();
            }
            ulong mfEconHash = 0UL;
            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive)
            {
                mfEconHash = TABCoopMod.Sync.FactionContextManager.ComputeEconomyHash(includeStock: true, includeDerivedSupplyNeed: true);
                ulong mfResvHash = TABCoopMod.Sync.FactionContextManager.ComputeEconomyHash(includeStock: false, includeDerivedSupplyNeed: false);
                // Fold only ledger reservations/tech (excluding live-entity-derived Food/Workers/Energy
                // Supply & Needed, which already track NonZombieEntityCount under nonZombieTol = 16) into
                // ReservationChecksum so a 1-unit combat death timing delta never falsely triggers a 12s
                // L2:asyncEconFallback full snapshot reload.
                reservationChecksum ^= unchecked((long)mfResvHash);
            }
            else
            {
                var techs = GameBridge.GetLevelOnlyOneCommandsDict();
                if (techs != null && techs.Count > 0)
                {
                    ulong techMix = 0UL;
                    foreach (var kv in techs)
                    {
                        if (kv.Value <= 0) continue;
                        ulong pair = ((ulong)(uint)kv.Key * 0x9E3779B97F4A7C15UL) ^ ((ulong)(uint)kv.Value * 0xBF58476D1CE4E5B9UL);
                        pair ^= pair >> 30;
                        techMix = unchecked(techMix + pair);
                    }
                    reservationChecksum ^= unchecked((long)techMix);
                }
                if (TABCoopMod.Sync.CoopTechManager.IsFeatureEnabled)
                    reservationChecksum ^= unchecked((long)TABCoopMod.Sync.CoopTechManager.GetAuthorityDigestU64());
            }
            digest.ReservationChecksum = reservationChecksum;
            digest.EntityCount = acc.EntityCount;
            digest.NonZombieEntityCount = acc.NonZombieEntityCount;
            digest.ProjectileCount = acc.ProjectileCount;
            digest.QueuedOrderCount = acc.QueuedOrderCount;
            digest.AggroZombieCount = acc.AggroZombieCount;
            digest.PosChecksum = acc.PosChecksum;
            digest.CoarsePosChecksum = acc.CoarsePosChecksum;
            digest.LifeChecksum = acc.LifeChecksum;
            digest.ZombieAggroChecksum = acc.ZombieAggroChecksum;
            digest.ProjectileChecksum = acc.ProjectileChecksum;
            digest.ProductionChecksum = acc.ProductionChecksum;
            digest.CommandCenterStateHash = ComputeCommandCenterStateHash();
            digest.PosBuckets = acc.PosBuckets;
            digest.LifeBuckets = acc.LifeBuckets;
            digest.EntityBuckets = acc.EntityBuckets;

            Mix(acc.EntityCount);
            Mix(acc.ProjectileCount);
            Mix(acc.QueuedOrderCount);
            Mix(acc.AggroZombieCount);
            Mix(acc.LifeChecksum);
            Mix(acc.ZombieAggroChecksum);
            Mix(acc.ProjectileChecksum);
            Mix(acc.ProductionChecksum);
            Mix(reservationChecksum);
            Mix(fullSupplyAndReservationChecksum);
            Mix(unchecked((long)digest.CommandCenterStateHash));
            if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive)
            {
                Mix(unchecked((long)TABCoopMod.Sync.FactionOwnershipTracker.ComputeOwnershipHash()));
                Mix(unchecked((long)mfEconHash));
                Mix(unchecked((long)TABCoopMod.Sync.WonderCrowdfundManager.ComputeHash()));
                Mix(unchecked((long)TABCoopMod.Sync.CoopSharedInnStore.ComputeHash()));
            }
            if (TABCoopMod.Sync.CoopTechManager.IsFeatureEnabled)
            {
                Mix(unchecked((long)TABCoopMod.Sync.CoopTechManager.ComputeHash()));
            }
            if (TABCoopMod.Sync.OneSixTwoZeroZeroManager.IsActive)
            {
                Mix(unchecked((long)TABCoopMod.Sync.OneSixTwoZeroZeroManager.ComputeSynced16200StateHash()));
            }
            if (GameBridge.IsInCampaignLevel() && GameBridge.GetCampaignEmpirePointsInfo(out _, out int empirePointsUsed, out _))
            {
                Mix(empirePointsUsed);
                Mix(GameBridge.IsCampaignSwarmDeploymentMode() ? 1L : 0L);
            }
            ulong scriptVarsHash = ComputeScriptVariablesHash(GameBridge.GetCurrentLevelScriptVariables());
            if (scriptVarsHash != 0UL)
            {
                Mix(unchecked((long)scriptVarsHash));
            }
            digest.HardHash = hash;

            Mix(acc.PosChecksum);
            digest.FullHash = hash;
            return digest;
        }

        private static ulong ComputeCommandCenterStateHash()
        {
            ulong h = 14695981039346656037UL;
            try
            {
                var ccs = GameBridge.GetAllCommandCenters(aliveOnly: false);
                if (ccs != null && ccs.Count > 0)
                {
                    var ordered = new List<DXEntity>(ccs.Count);
                    for (int i = 0; i < ccs.Count; i++)
                    {
                        var cc = ccs[i];
                        if (cc != null && !cc.Disposed)
                            ordered.Add(cc);
                    }
                    ordered.Sort((a, b) => a.ID.CompareTo(b.ID));
                    for (int i = 0; i < ordered.Count; i++)
                    {
                        var cc = ordered[i];
                        bool alive = GameBridge.IsEntityAlive(cc);
                        bool inf = GameBridge.IsBuildingInfected(cc);
                        byte owner = TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive
                            ? TABCoopMod.Sync.FactionOwnershipTracker.GetOwner(cc.ID)
                            : (byte)1;
                        h ^= cc.ID;
                        h *= 1099511628211UL;
                        h ^= (ulong)((alive ? 1 : 0) | (inf ? 2 : 0) | (owner << 4));
                        h *= 1099511628211UL;
                    }
                }
                if (TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive)
                {
                    int exiledMask = 0;
                    for (byte pid = 1; pid <= 3; pid++)
                    {
                        if (TABCoopMod.Sync.FactionOwnershipTracker.IsExiled(pid))
                            exiledMask |= 1 << pid;
                    }
                    h ^= (ulong)(uint)exiledMask;
                    h *= 1099511628211UL;
                }
                ulong mayorBonusHash = GameBridge.ComputeMayorAndBonusStateHash(
                    includeBonusTemplates: !TABCoopMod.Sync.CoopSessionManager.IsMultiFactionActive);
                if (mayorBonusHash != 0UL)
                {
                    h ^= mayorBonusHash;
                    h *= 1099511628211UL;
                }
            }
            catch { }
            return h;
        }

        /// <summary>
        /// Order-independent 64-bit hash over map-authored ZXLevelState.ScriptVariables
        /// (excluding TABCoop internal metadata / local UI probe keys prefixed with TABCoop / __TABCoop).
        /// Detects custom-campaign quest/flag divergence immediately.
        /// </summary>
        public static ulong ComputeScriptVariablesHash(IDictionary<string, object> vars)
        {
            if (vars == null || vars.Count == 0)
                return 0UL;

            ulong acc = 0UL;
            int count = 0;
            try
            {
                foreach (var kv in vars)
                {
                    string key = kv.Key;
                    if (string.IsNullOrEmpty(key)) continue;
                    if (key.StartsWith("__TABCoop", StringComparison.OrdinalIgnoreCase)
                        || key.StartsWith("TABCoop", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ulong entryHash = HashStringFnv1a(key);
                    entryHash ^= 0x9E3779B97F4A7C15UL;
                    entryHash *= 1099511628211UL;
                    entryHash ^= HashScriptVarValue(kv.Value);
                    entryHash *= 1099511628211UL;
                    entryHash ^= entryHash >> 31;

                    // Additive mixing across entries makes the hash independent of Dictionary iteration order.
                    acc = unchecked(acc + entryHash);
                    count++;
                }
            }
            catch { }

            if (count == 0) return 0UL;
            return unchecked(acc ^ ((ulong)(uint)count * 0xBF58476D1CE4E5B9UL));
        }

        private static ulong HashStringFnv1a(string s)
        {
            ulong h = 14695981039346656037UL;
            if (s == null) return h;
            for (int i = 0; i < s.Length; i++)
            {
                h ^= s[i];
                h *= 1099511628211UL;
            }
            return h;
        }

        private static ulong HashScriptVarValue(object val)
        {
            if (val == null) return 0x1111111111111111UL;
            if (val is bool b) return b ? 0x2222222222222223UL : 0x2222222222222222UL;
            if (val is int iv) return unchecked((ulong)(long)iv ^ 0x3333333333333333UL);
            if (val is long lv) return unchecked((ulong)lv ^ 0x4444444444444444UL);
            if (val is float fv) return unchecked((ulong)(long)Math.Round(fv * 1000.0) ^ 0x5555555555555555UL);
            if (val is double dv) return unchecked((ulong)(long)Math.Round(dv * 1000.0) ^ 0x6666666666666666UL);
            if (val is string sv) return HashStringFnv1a(sv) ^ 0x7777777777777777UL;
            try { return HashStringFnv1a(Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture)); }
            catch { return 0x8888888888888888UL; }
        }

        private static bool IsProjectileName(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return false;
            return typeName.IndexOf("Projectile", StringComparison.OrdinalIgnoreCase) >= 0
                || typeName.IndexOf("Proyectile", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static int MixQueue(DXEntity entity, ref long productionChecksum, List<ProdQueueSample> prodQueuesOut)
        {
            IList orders;
            try { orders = GameBridge.GetOrdersQueued(GameBridge.GetCommandableObject(entity)); }
            catch (Exception ex)
            {
                if (!_reflectionWarned) { _reflectionWarned = true; ModLogger.Warn($"[StateHasher] production queue unavailable: {ex.Message}"); }
                return 0;
            }
            if (orders == null || orders.Count == 0) return 0;

            int count = 0;
            int[] captured = prodQueuesOut != null ? new int[orders.Count] : null;
            for (int slot = 0; slot < orders.Count; slot++)
            {
                object item = orders[slot];
                if (item == null) continue;
                int commandId = GameBridge.GetOrderCommandId(item);
                if (captured != null && count < captured.Length)
                    captured[count] = commandId;
                count++;
                // Keyed by owner entity ID + slot + command id; deterministic and order-independent.
                productionChecksum += (long)entity.ID
                    ^ ((long)(slot + 1) * 2654435761L)
                    ^ ((long)commandId * 2246822519L);
            }
            if (prodQueuesOut != null && count > 0)
            {
                if (count < captured.Length)
                    Array.Resize(ref captured, count);
                prodQueuesOut.Add(new ProdQueueSample { EntityId = entity.ID, CommandIds = captured });
            }
            return count;
        }

        private static PropertyInfo[] _ledgerOnlyReservationProps;

        private static long MixLedgerReservationsOnly(object ls)
        {
            Type stateType = GameBridge.LevelStateType;
            if (stateType == null || ls == null) return 0;

            if (_ledgerOnlyReservationProps == null || _reservationStateType != stateType)
            {
                var list = new List<PropertyInfo>();
                foreach (var p in stateType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.PropertyType != typeof(int)) continue;
                    string n = p.Name;
                    if (n.IndexOf("Reserv", StringComparison.OrdinalIgnoreCase) >= 0)
                        list.Add(p);
                }
                list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                _ledgerOnlyReservationProps = list.ToArray();
            }

            long sum = 0;
            for (int i = 0; i < _ledgerOnlyReservationProps.Length; i++)
            {
                try
                {
                    int v = Convert.ToInt32(_ledgerOnlyReservationProps[i].GetValue(ls));
                    sum += ((long)(i + 1) * 1000003L) ^ v;
                }
                catch { }
            }
            return sum;
        }

        private static long MixReservations(object ls)
        {
            Type stateType = GameBridge.LevelStateType;
            if (stateType == null) return 0;

            if (_reservationProps == null || _reservationStateType != stateType)
            {
                var list = new List<PropertyInfo>();
                foreach (var p in stateType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (p.PropertyType != typeof(int)) continue;
                    string n = p.Name;
                    if (n.IndexOf("Reserv", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Worker", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("House", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Food", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Energy", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        list.Add(p);
                    }
                }
                list.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                _reservationProps = list.ToArray();
                _reservationStateType = stateType;
            }

            long sum = 0;
            for (int i = 0; i < _reservationProps.Length; i++)
            {
                try
                {
                    int v = Convert.ToInt32(_reservationProps[i].GetValue(ls));
                    sum += ((long)(i + 1) * 1000003L) ^ v;
                }
                catch { }
            }
            return sum;
        }
    }
}
