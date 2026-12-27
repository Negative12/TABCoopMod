using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using TABCoopMod.Core;

namespace TABCoopMod.AI
{
    /// <summary>
    /// Zero-dependency pure C# float32 inference engine for TacticalMicroPolicyNet v6 (14-dim enemy tokens +
    /// bounded smooth unit-norm SO(2) Equivariant Attention-Vector Head).
    /// Evaluates dynamic-N decentralized unit observations (self_feat [38], enemy_tokens [16, 14],
    /// ally_tokens [8, 8], bldg_tokens [8, 8]) into masked 37-way action_logits with zero steady-state
    /// GC allocations and &lt; 1e-5 numerical parity against ONNX Runtime.
    /// </summary>
    public sealed class TacticalMicroPolicyNet
    {
        public const int SelfFeatDim = 38;
        public const int KEnemy = 16;
        public const int EnemyFeatDim = 14; // v6: +ch12 (is_targeting_me), +ch13 (is_targeting_bldg) for watched enemies
        public const int KAlly = 8;
        public const int AllyFeatDim = 8;
        public const int KBldg = 8;
        public const int BldgFeatDim = 8;

        public const int NumBaseActions = 13;
        public const int ActHoldFire = 0;
        public const int ActAttackNearest = 1;
        public const int ActMove0 = 2; // 2..9 (8 compass directions, 45 deg step)
        public const int ActSetStrongest = 10;
        public const int ActSetNearest = 11;
        public const int ActMoveGoal = 12;
        public const int ActEngageEnemy0 = 13; // 13..28 (16 enemy pointer slots)
        public const int ActGuardBldg0 = 29;   // 29..36 (8 building/sector pointer slots)
        public const int NumMicroActions = 37;

        public const int GoalPatrolDefend = 0;
        public const int GoalClearPush = 1;
        public const int GoalGarrisonChoke = 2;
        public const int GoalRetreatSilence = 3;

        public const int DModel = 96;
        public const int NHeads = 4;
        public const int DHead = DModel / NHeads; // 24
        public const int DVec = DModel / 4;       // 24
        private const float MaskedLogit = -10000f;
        private const float LayerNormEps = 1e-5f;
        private const float InvSqrt2 = 0.7071067811865475f;
        private static readonly float AttnScale = (float)(1.0 / Math.Sqrt(DHead));
        private static readonly float VecScale = (float)(1.0 / Math.Sqrt(DVec));
        private static readonly float PtrScale = (float)(1.0 / Math.Sqrt(DModel));
        private static readonly float[] Dir8Cos = new float[8];
        private static readonly float[] Dir8Sin = new float[8];

        public const string EmbeddedResourceName = "TABCoopMod.Resources.tab_exp_micro_v6_2.tbm";

        static TacticalMicroPolicyNet()
        {
            for (int i = 0; i < 8; i++)
            {
                double ang = i * (Math.PI / 4.0);
                Dir8Cos[i] = (float)Math.Cos(ang);
                Dir8Sin[i] = (float)Math.Sin(ang);
            }
        }

        private static readonly object _singletonLock = new object();
        private static TacticalMicroPolicyNet _defaultInstance;

        public static TacticalMicroPolicyNet Default
        {
            get
            {
                if (_defaultInstance != null) return _defaultInstance;
                lock (_singletonLock)
                {
                    if (_defaultInstance == null)
                        _defaultInstance = LoadFromEmbeddedResource();
                    return _defaultInstance;
                }
            }
        }

        private readonly struct LinearWeights
        {
            public readonly int OutDim;
            public readonly int InDim;
            public readonly float[] Weight; // [OutDim * InDim], row-major
            public readonly float[] Bias;   // [OutDim]

            public LinearWeights(int outDim, int inDim, float[] weight, float[] bias)
            {
                OutDim = outDim;
                InDim = inDim;
                Weight = weight;
                Bias = bias;
            }
        }

        private readonly struct LayerNormWeights
        {
            public readonly int Dim;
            public readonly float[] Gamma;
            public readonly float[] Beta;

            public LayerNormWeights(int dim, float[] gamma, float[] beta)
            {
                Dim = dim;
                Gamma = gamma;
                Beta = beta;
            }
        }

        private readonly struct CrossAttnWeights
        {
            public readonly LinearWeights QProj;
            public readonly LinearWeights KProj;
            public readonly LinearWeights VProj;
            public readonly LinearWeights OutProj;

            public CrossAttnWeights(LinearWeights q, LinearWeights k, LinearWeights v, LinearWeights o)
            {
                QProj = q;
                KProj = k;
                VProj = v;
                OutProj = o;
            }
        }

        /// <summary>
        /// Preallocated scratchpad buffers for zero-allocation single-unit or batched inference.
        /// Not shared across threads; allocate one Workspace per caller thread.
        /// </summary>
        public sealed class Workspace
        {
            internal readonly float[] Tmp96A = new float[DModel];
            internal readonly float[] Tmp96B = new float[DModel];
            internal readonly float[] HSelf = new float[DModel];
            internal readonly float[] HE = new float[DModel];
            internal readonly float[] HA = new float[DModel];
            internal readonly float[] HB = new float[DModel];

            internal readonly float[] EKv = new float[KEnemy * DModel];
            internal readonly float[] AKv = new float[KAlly * DModel];
            internal readonly float[] BKv = new float[KBldg * DModel];

            internal readonly float[] AttnQ = new float[DModel];
            internal readonly float[] AttnK = new float[KEnemy * DModel];
            internal readonly float[] AttnV = new float[KEnemy * DModel];
            internal readonly float[] AttnScores = new float[KEnemy];
            internal readonly float[] AttnOut = new float[DModel];

            internal readonly float[] Fused384 = new float[DModel * 4];
            internal readonly float[] Trunk192 = new float[DModel * 2];
            internal readonly float[] Emb96 = new float[DModel];

            internal readonly float[] Scalar5 = new float[5];
            internal readonly float[] Tmp1 = new float[1];
            internal readonly float[] MoveSelf5 = new float[5];
            internal readonly float[] MoveQ72 = new float[DVec * 3];
            internal readonly float[] MoveK72 = new float[DVec * 3];
            internal readonly float[] MoveRadRaw = new float[KEnemy];
            internal readonly float[] MoveTanRaw = new float[KEnemy];

            internal readonly float[] PtrQ = new float[DModel];
            internal readonly float[] PtrK = new float[DModel];
        }

        private readonly LinearWeights _selfEnc0;
        private readonly LayerNormWeights _selfEnc1;
        private readonly LinearWeights _selfEnc3;
        private readonly LayerNormWeights _selfEnc4;

        private readonly LinearWeights _enemyEnc0;
        private readonly LinearWeights _enemyEnc2;
        private readonly LinearWeights _allyEnc0;
        private readonly LinearWeights _allyEnc2;
        private readonly LinearWeights _bldgEnc0;
        private readonly LinearWeights _bldgEnc2;

        private readonly CrossAttnWeights _enemyAttn;
        private readonly CrossAttnWeights _allyAttn;
        private readonly CrossAttnWeights _bldgAttn;

        private readonly LayerNormWeights _fuseNorm;
        private readonly LinearWeights _trunk0;
        private readonly LinearWeights _trunk2;
        private readonly LayerNormWeights _trunk3;

        // Legacy v1 flat linear actor head (retained for backward binary stream compatibility)
        private readonly bool _useEquivariantHead;
        private readonly bool _useBoundedEquivariantHead;
        private readonly LinearWeights _legacyActorHead;

        // Micro v4/v6 SO(2) Equivariant Attention-Vector Head
        private readonly LinearWeights _scalarHead;
        private readonly LinearWeights _moveGateHead;
        private readonly LinearWeights _movePassHead;
        private readonly LinearWeights _moveEQ;
        private readonly LinearWeights _moveEK;
        private readonly LinearWeights _moveAQ;
        private readonly LinearWeights _moveAK;
        private readonly LinearWeights _moveBQ;
        private readonly LinearWeights _moveBK;
        private readonly LinearWeights _moveSelfCoef;

        private readonly LinearWeights _enemyPtrQ;
        private readonly LinearWeights _enemyPtrK;
        private readonly LinearWeights _bldgPtrQ;
        private readonly LinearWeights _bldgPtrK;

        public int ParameterCount { get; }
        public uint BinaryFormatVersion { get; }
        public int EnemyFeatureDim { get; }

        private TacticalMicroPolicyNet(Dictionary<string, (int[] Shape, float[] Data)> tensors, int paramCount, uint formatVersion)
        {
            ParameterCount = paramCount;
            BinaryFormatVersion = formatVersion;
            _useEquivariantHead = formatVersion >= 2;
            _useBoundedEquivariantHead = formatVersion >= 3;

            int enemyInDim = tensors.TryGetValue("enemy_enc.0.weight", out var ew) && ew.Shape.Length == 2
                ? ew.Shape[1]
                : (formatVersion >= 3 ? EnemyFeatDim : 12);
            EnemyFeatureDim = enemyInDim;

            _selfEnc0 = GetLinear(tensors, "self_enc.0", DModel, SelfFeatDim);
            _selfEnc1 = GetLayerNorm(tensors, "self_enc.1", DModel);
            _selfEnc3 = GetLinear(tensors, "self_enc.3", DModel, DModel);
            _selfEnc4 = GetLayerNorm(tensors, "self_enc.4", DModel);

            _enemyEnc0 = GetLinear(tensors, "enemy_enc.0", DModel, enemyInDim);
            _enemyEnc2 = GetLinear(tensors, "enemy_enc.2", DModel, DModel);
            _allyEnc0 = GetLinear(tensors, "ally_enc.0", DModel, AllyFeatDim);
            _allyEnc2 = GetLinear(tensors, "ally_enc.2", DModel, DModel);
            _bldgEnc0 = GetLinear(tensors, "bldg_enc.0", DModel, BldgFeatDim);
            _bldgEnc2 = GetLinear(tensors, "bldg_enc.2", DModel, DModel);

            _enemyAttn = GetCrossAttn(tensors, "enemy_attn");
            _allyAttn = GetCrossAttn(tensors, "ally_attn");
            _bldgAttn = GetCrossAttn(tensors, "bldg_attn");

            _fuseNorm = GetLayerNorm(tensors, "fuse_norm", DModel * 4);
            _trunk0 = GetLinear(tensors, "trunk.0", DModel * 2, DModel * 4);
            _trunk2 = GetLinear(tensors, "trunk.2", DModel, DModel * 2);
            _trunk3 = GetLayerNorm(tensors, "trunk.3", DModel);

            if (_useEquivariantHead)
            {
                int vec3 = DVec * 3;
                _scalarHead = GetLinear(tensors, "scalar_head", 5, DModel);
                _moveGateHead = GetLinear(tensors, "move_gate_head", 1, DModel);
                _movePassHead = GetLinear(tensors, "move_pass_head", 1, DModel);
                _moveEQ = GetLinear(tensors, "move_e_q", vec3, DModel);
                _moveEK = GetLinear(tensors, "move_e_k", vec3, DModel);
                _moveAQ = GetLinear(tensors, "move_a_q", vec3, DModel);
                _moveAK = GetLinear(tensors, "move_a_k", vec3, DModel);
                _moveBQ = GetLinear(tensors, "move_b_q", vec3, DModel);
                _moveBK = GetLinear(tensors, "move_b_k", vec3, DModel);
                _moveSelfCoef = GetLinear(tensors, "move_self_coef", 5, DModel);
            }
            else
            {
                _legacyActorHead = GetLinear(tensors, "actor_head", NumBaseActions, DModel);
            }

            _enemyPtrQ = GetLinear(tensors, "enemy_ptr_q", DModel, DModel);
            _enemyPtrK = GetLinear(tensors, "enemy_ptr_k", DModel, DModel);
            _bldgPtrQ = GetLinear(tensors, "bldg_ptr_q", DModel, DModel);
            _bldgPtrK = GetLinear(tensors, "bldg_ptr_k", DModel, DModel);
        }

        public static TacticalMicroPolicyNet LoadFromEmbeddedResource()
        {
            Assembly asm = typeof(TacticalMicroPolicyNet).Assembly;
            Stream raw = asm.GetManifestResourceStream(EmbeddedResourceName);
            if (raw == null)
            {
                foreach (string rn in asm.GetManifestResourceNames())
                {
                    if (rn.EndsWith(".tbm", StringComparison.OrdinalIgnoreCase))
                    {
                        raw = asm.GetManifestResourceStream(rn);
                        break;
                    }
                }
            }

            using (raw)
            {
                if (raw == null)
                    throw new FileNotFoundException($"Missing embedded neural micro weights '{EmbeddedResourceName}'.");
                using (var gz = new GZipStream(raw, CompressionMode.Decompress))
                {
                    return LoadFromBinaryStream(gz);
                }
            }
        }

        public static TacticalMicroPolicyNet LoadFromGzipFile(string filePath)
        {
            using (var fs = File.OpenRead(filePath))
            using (var gz = new GZipStream(fs, CompressionMode.Decompress))
            {
                return LoadFromBinaryStream(gz);
            }
        }

        public static TacticalMicroPolicyNet LoadFromBinaryStream(Stream stream)
        {
            using (var br = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                byte[] magic = br.ReadBytes(4);
                if (magic.Length != 4 || magic[0] != (byte)'T' || magic[1] != (byte)'B' || magic[2] != (byte)'M' || magic[3] != (byte)'2')
                    throw new InvalidDataException("Invalid TacticalMicroPolicyNet binary header magic.");

                uint version = br.ReadUInt32();
                uint dModel = br.ReadUInt32();
                uint count = br.ReadUInt32();
                if ((version != 1 && version != 2 && version != 3) || dModel != DModel)
                    throw new InvalidDataException($"Unsupported micro model binary version={version}, dModel={dModel}.");

                var dict = new Dictionary<string, (int[] Shape, float[] Data)>((int)count, StringComparer.Ordinal);
                int totalParams = 0;

                for (uint i = 0; i < count; i++)
                {
                    ushort nameLen = br.ReadUInt16();
                    string name = Encoding.UTF8.GetString(br.ReadBytes(nameLen));
                    byte rank = br.ReadByte();
                    int[] shape = new int[rank];
                    int elems = 1;
                    for (int r = 0; r < rank; r++)
                    {
                        shape[r] = (int)br.ReadUInt32();
                        elems *= shape[r];
                    }

                    byte[] bytes = br.ReadBytes(elems * sizeof(float));
                    if (bytes.Length != elems * sizeof(float))
                        throw new EndOfStreamException($"Truncated tensor '{name}'.");

                    float[] data = new float[elems];
                    Buffer.BlockCopy(bytes, 0, data, 0, bytes.Length);
                    dict[name] = (shape, data);
                    totalParams += elems;
                }

                ModLogger.Info($"[TacticalMicroPolicyNet] Loaded neural micro policy (fmt=v{version}, {count} tensors, {totalParams} params).");
                return new TacticalMicroPolicyNet(dict, totalParams, version);
            }
        }

        private static LinearWeights GetLinear(Dictionary<string, (int[] Shape, float[] Data)> dict, string prefix, int expectedOut, int expectedIn)
        {
            if (!dict.TryGetValue(prefix + ".weight", out var w) || !dict.TryGetValue(prefix + ".bias", out var b))
                throw new KeyNotFoundException($"Missing linear weights for '{prefix}'.");
            if (w.Shape.Length != 2 || w.Shape[0] != expectedOut || w.Shape[1] != expectedIn)
                throw new InvalidDataException($"Shape mismatch on '{prefix}.weight': expected [{expectedOut},{expectedIn}].");
            if (b.Shape.Length != 1 || b.Shape[0] != expectedOut)
                throw new InvalidDataException($"Shape mismatch on '{prefix}.bias': expected [{expectedOut}].");
            return new LinearWeights(expectedOut, expectedIn, w.Data, b.Data);
        }

        private static LayerNormWeights GetLayerNorm(Dictionary<string, (int[] Shape, float[] Data)> dict, string prefix, int expectedDim)
        {
            if (!dict.TryGetValue(prefix + ".weight", out var w) || !dict.TryGetValue(prefix + ".bias", out var b))
                throw new KeyNotFoundException($"Missing layernorm weights for '{prefix}'.");
            if (w.Shape.Length != 1 || w.Shape[0] != expectedDim || b.Shape.Length != 1 || b.Shape[0] != expectedDim)
                throw new InvalidDataException($"Shape mismatch on '{prefix}' LayerNorm.");
            return new LayerNormWeights(expectedDim, w.Data, b.Data);
        }

        private static CrossAttnWeights GetCrossAttn(Dictionary<string, (int[] Shape, float[] Data)> dict, string prefix)
        {
            return new CrossAttnWeights(
                GetLinear(dict, prefix + ".q_proj", DModel, DModel),
                GetLinear(dict, prefix + ".k_proj", DModel, DModel),
                GetLinear(dict, prefix + ".v_proj", DModel, DModel),
                GetLinear(dict, prefix + ".out_proj", DModel, DModel));
        }

        /// <summary>
        /// Evaluates a single unit's observation slice inside flat batch arrays into 37 action logits.
        /// Zero heap allocations when given a reusable <see cref="Workspace"/>.
        /// </summary>
        public void EvaluateUnit(
            float[] selfFeat, int selfOffset,
            float[] enemyTokens, int enemyTokOffset,
            bool[] enemyMask, int enemyMaskOffset,
            float[] allyTokens, int allyTokOffset,
            bool[] allyMask, int allyMaskOffset,
            float[] bldgTokens, int bldgTokOffset,
            bool[] bldgMask, int bldgMaskOffset,
            float[] logitsOut, int logitsOffset,
            Workspace ws)
        {
            if (ws == null) ws = new Workspace();

            // 1. self_enc: Linear(38->96) -> LN -> GELU -> Linear(96->96) -> LN -> GELU
            Linear1D(_selfEnc0, selfFeat, selfOffset, ws.Tmp96A, 0);
            LayerNormInPlace(_selfEnc1, ws.Tmp96A, 0);
            GeluInPlace(ws.Tmp96A, 0, DModel);

            Linear1D(_selfEnc3, ws.Tmp96A, 0, ws.HSelf, 0);
            LayerNormInPlace(_selfEnc4, ws.HSelf, 0);
            GeluInPlace(ws.HSelf, 0, DModel);

            // 2. Token encoders (only active unmasked slots need encoding since all-masked CrossAttn & VecPool zero out!)
            bool anyEnemy = EncodeTokensSparse(_enemyEnc0, _enemyEnc2, enemyTokens, enemyTokOffset, EnemyFeatureDim, enemyMask, enemyMaskOffset, KEnemy, ws.EKv, ws.Tmp96A);
            bool anyAlly = EncodeTokensSparse(_allyEnc0, _allyEnc2, allyTokens, allyTokOffset, AllyFeatDim, allyMask, allyMaskOffset, KAlly, ws.AKv, ws.Tmp96A);
            bool anyBldg = EncodeTokensSparse(_bldgEnc0, _bldgEnc2, bldgTokens, bldgTokOffset, BldgFeatDim, bldgMask, bldgMaskOffset, KBldg, ws.BKv, ws.Tmp96A);

            // 3. 4-head single-query Cross-Attention
            CrossAttentionSingle(_enemyAttn, ws.HSelf, ws.EKv, enemyMask, enemyMaskOffset, KEnemy, anyEnemy, ws.HE, ws);
            CrossAttentionSingle(_allyAttn, ws.HSelf, ws.AKv, allyMask, allyMaskOffset, KAlly, anyAlly, ws.HA, ws);
            CrossAttentionSingle(_bldgAttn, ws.HSelf, ws.BKv, bldgMask, bldgMaskOffset, KBldg, anyBldg, ws.HB, ws);

            // 4. Concatenate [h_self, h_e, h_a, h_b] -> Fuse LayerNorm(384) -> Trunk(384->192->96)
            Array.Copy(ws.HSelf, 0, ws.Fused384, 0, DModel);
            Array.Copy(ws.HE, 0, ws.Fused384, DModel, DModel);
            Array.Copy(ws.HA, 0, ws.Fused384, DModel * 2, DModel);
            Array.Copy(ws.HB, 0, ws.Fused384, DModel * 3, DModel);
            LayerNormInPlace(_fuseNorm, ws.Fused384, 0);

            Linear1D(_trunk0, ws.Fused384, 0, ws.Trunk192, 0);
            GeluInPlace(ws.Trunk192, 0, DModel * 2);

            Linear1D(_trunk2, ws.Trunk192, 0, ws.Emb96, 0);
            LayerNormInPlace(_trunk3, ws.Emb96, 0);
            GeluInPlace(ws.Emb96, 0, DModel);

            // 5. Base 13 action logits: SO(2) Equivariant Attention-Vector Head (v4) or legacy linear head (v2)
            if (_useEquivariantHead)
            {
                Linear1D(_scalarHead, ws.Emb96, 0, ws.Scalar5, 0);
                logitsOut[logitsOffset + ActHoldFire] = ws.Scalar5[0];
                logitsOut[logitsOffset + ActAttackNearest] = ws.Scalar5[1];
                logitsOut[logitsOffset + ActSetStrongest] = ws.Scalar5[2];
                logitsOut[logitsOffset + ActSetNearest] = ws.Scalar5[3];
                logitsOut[logitsOffset + ActMoveGoal] = ws.Scalar5[4];

                EquivariantVecPool(_moveEQ, _moveEK, ws.Emb96, ws.EKv, enemyTokens, enemyTokOffset, EnemyFeatureDim, enemyMask, enemyMaskOffset, KEnemy, anyEnemy, ws, out float vEx, out float vEy);
                EquivariantVecPool(_moveAQ, _moveAK, ws.Emb96, ws.AKv, allyTokens, allyTokOffset, AllyFeatDim, allyMask, allyMaskOffset, KAlly, anyAlly, ws, out float vAx, out float vAy);
                EquivariantVecPool(_moveBQ, _moveBK, ws.Emb96, ws.BKv, bldgTokens, bldgTokOffset, BldgFeatDim, bldgMask, bldgMaskOffset, KBldg, anyBldg, ws, out float vBx, out float vBy);

                UnitAndPerp(selfFeat[selfOffset + 10], selfFeat[selfOffset + 11], out float rCcX, out float rCcY, out float pCcX, out float pCcY);
                UnitAndPerp(selfFeat[selfOffset + 25], selfFeat[selfOffset + 26], out float rGlX, out float rGlY, out float pGlX, out float pGlY);
                UnitAndPerp(selfFeat[selfOffset + 29], selfFeat[selfOffset + 30], out float rAlX, out float rAlY, out _, out _);

                Linear1D(_moveSelfCoef, ws.Emb96, 0, ws.MoveSelf5, 0);
                float ws0 = (float)Math.Tanh(ws.MoveSelf5[0]) * 4.0f;
                float ws1 = (float)Math.Tanh(ws.MoveSelf5[1]) * 4.0f;
                float ws2 = (float)Math.Tanh(ws.MoveSelf5[2]) * 4.0f;
                float ws3 = (float)Math.Tanh(ws.MoveSelf5[3]) * 4.0f;
                float ws4 = (float)Math.Tanh(ws.MoveSelf5[4]) * 4.0f;

                float vMoveX = vEx + vAx + vBx + ws0 * rCcX + ws1 * pCcX + ws2 * rGlX + ws3 * pGlX + ws4 * rAlX;
                float vMoveY = vEy + vAy + vBy + ws0 * rCcY + ws1 * pCcY + ws2 * rGlY + ws3 * pGlY + ws4 * rAlY;

                // Micro v6_1+ smooth unit-norm SO(2) bound: v_unit = v_move * rsqrt(||v_move||^2 + 1.0), dir_pref = (v_unit . dir8) * 2.8
                // Prevents aligned multi-entity movement vectors from overpowering AttackMove/FocusEnemy logits!
                if (_useBoundedEquivariantHead)
                {
                    float invNorm = (float)(1.0 / Math.Sqrt((double)(vMoveX * vMoveX + vMoveY * vMoveY) + 1.0));
                    vMoveX = vMoveX * invNorm * 2.8f;
                    vMoveY = vMoveY * invNorm * 2.8f;
                }

                Linear1D(_moveGateHead, ws.Emb96, 0, ws.Tmp1, 0);
                float moveGate = ws.Tmp1[0];
                Linear1D(_movePassHead, ws.Emb96, 0, ws.Tmp1, 0);
                float passScale = Softplus(ws.Tmp1[0]);

                for (int dir = 0; dir < 8; dir++)
                {
                    float rayPass = selfFeat[selfOffset + 13 + dir];
                    float proj = vMoveX * Dir8Cos[dir] + vMoveY * Dir8Sin[dir];
                    logitsOut[logitsOffset + ActMove0 + dir] = moveGate + proj + passScale * (rayPass - 1.0f);
                }
            }
            else
            {
                Linear1D(_legacyActorHead, ws.Emb96, 0, logitsOut, logitsOffset);
            }

            // 6. Enemy pointer logits (13..28)
            if (anyEnemy)
            {
                Linear1D(_enemyPtrQ, ws.Emb96, 0, ws.PtrQ, 0);
                for (int k = 0; k < KEnemy; k++)
                {
                    if (!enemyMask[enemyMaskOffset + k])
                    {
                        logitsOut[logitsOffset + ActEngageEnemy0 + k] = MaskedLogit;
                        continue;
                    }
                    Linear1D(_enemyPtrK, ws.EKv, k * DModel, ws.PtrK, 0);
                    float dot = 0f;
                    for (int d = 0; d < DModel; d++)
                        dot += ws.PtrQ[d] * ws.PtrK[d];
                    logitsOut[logitsOffset + ActEngageEnemy0 + k] = dot * PtrScale;
                }
            }
            else
            {
                for (int k = 0; k < KEnemy; k++)
                    logitsOut[logitsOffset + ActEngageEnemy0 + k] = MaskedLogit;
            }

            // 7. Building pointer logits (29..36)
            if (anyBldg)
            {
                Linear1D(_bldgPtrQ, ws.Emb96, 0, ws.PtrQ, 0);
                for (int k = 0; k < KBldg; k++)
                {
                    if (!bldgMask[bldgMaskOffset + k])
                    {
                        logitsOut[logitsOffset + ActGuardBldg0 + k] = MaskedLogit;
                        continue;
                    }
                    Linear1D(_bldgPtrK, ws.BKv, k * DModel, ws.PtrK, 0);
                    float dot = 0f;
                    for (int d = 0; d < DModel; d++)
                        dot += ws.PtrQ[d] * ws.PtrK[d];
                    logitsOut[logitsOffset + ActGuardBldg0 + k] = dot * PtrScale;
                }
            }
            else
            {
                for (int k = 0; k < KBldg; k++)
                    logitsOut[logitsOffset + ActGuardBldg0 + k] = MaskedLogit;
            }
        }

        /// <summary>
        /// Evaluates a full batch of <paramref name="numUnits"/> units into <paramref name="logitsOut"/> ([N * 37]).
        /// </summary>
        public void EvaluateBatch(
            int numUnits,
            float[] selfFeat,
            float[] enemyTokens,
            bool[] enemyMask,
            float[] allyTokens,
            bool[] allyMask,
            float[] bldgTokens,
            bool[] bldgMask,
            float[] logitsOut,
            Workspace ws = null)
        {
            if (numUnits <= 0) return;
            if (ws == null) ws = new Workspace();
            for (int i = 0; i < numUnits; i++)
            {
                EvaluateUnit(
                    selfFeat, i * SelfFeatDim,
                    enemyTokens, i * KEnemy * EnemyFeatureDim,
                    enemyMask, i * KEnemy,
                    allyTokens, i * KAlly * AllyFeatDim,
                    allyMask, i * KAlly,
                    bldgTokens, i * KBldg * BldgFeatDim,
                    bldgMask, i * KBldg,
                    logitsOut, i * NumMicroActions,
                    ws);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void UnitAndPerp(float rx, float ry, out float ux, out float uy, out float px, out float py)
        {
            float invR = (float)(1.0 / Math.Sqrt((double)(rx * rx + ry * ry) + 1e-6));
            ux = rx * invR;
            uy = ry * invR;
            px = -uy;
            py = ux;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float Softplus(float x)
        {
            if (x > 20f) return x;
            if (x < -20f) return (float)Math.Exp(x);
            return (float)Math.Log(1.0 + Math.Exp(x));
        }

        private static void EquivariantVecPool(
            in LinearWeights qProj,
            in LinearWeights kProj,
            float[] emb96,
            float[] kvTokens,
            float[] rawTokens,
            int tokOffset,
            int featDim,
            bool[] mask,
            int maskOffset,
            int kCount,
            bool anyValid,
            Workspace ws,
            out float vx,
            out float vy)
        {
            vx = 0f;
            vy = 0f;
            // Critical all-False mask guard: zero out pooled vector when 0 valid tokens exist!
            if (!anyValid)
                return;

            Linear1D(qProj, emb96, 0, ws.MoveQ72, 0);
            float maxScore = float.NegativeInfinity;

            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k])
                {
                    ws.AttnScores[k] = MaskedLogit;
                    if (MaskedLogit > maxScore) maxScore = MaskedLogit;
                    continue;
                }

                Linear1D(kProj, kvTokens, k * DModel, ws.MoveK72, 0);
                float s0 = 0f, s1 = 0f, s2 = 0f;
                for (int d = 0; d < DVec; d++)
                {
                    s0 += ws.MoveQ72[d] * ws.MoveK72[d];
                    s1 += ws.MoveQ72[DVec + d] * ws.MoveK72[DVec + d];
                    s2 += ws.MoveQ72[DVec * 2 + d] * ws.MoveK72[DVec * 2 + d];
                }
                s0 *= VecScale;
                ws.AttnScores[k] = s0;
                ws.MoveRadRaw[k] = s1 * VecScale;
                ws.MoveTanRaw[k] = s2 * VecScale;
                if (s0 > maxScore) maxScore = s0;
            }

            float sumExp = 0f;
            for (int k = 0; k < kCount; k++)
            {
                float e = (float)Math.Exp(ws.AttnScores[k] - maxScore);
                ws.AttnScores[k] = e;
                sumExp += e;
            }
            float invSum = sumExp > 0f ? 1f / sumExp : 0f;

            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k]) continue;
                float att = ws.AttnScores[k] * invSum;
                if (att <= 1e-12f) continue;

                float wRad = att * (float)Math.Tanh(ws.MoveRadRaw[k]) * 4.0f;
                float wTan = att * (float)Math.Tanh(ws.MoveTanRaw[k]) * 4.0f;
                int rawOff = tokOffset + k * featDim;
                UnitAndPerp(rawTokens[rawOff], rawTokens[rawOff + 1], out float ux, out float uy, out float px, out float py);
                vx += wRad * ux + wTan * px;
                vy += wRad * uy + wTan * py;
            }
        }

        private static bool EncodeTokensSparse(
            in LinearWeights enc0,
            in LinearWeights enc2,
            float[] tokens,
            int tokOffset,
            int featDim,
            bool[] mask,
            int maskOffset,
            int kCount,
            float[] kvOut,
            float[] tmp96)
        {
            bool anyValid = false;
            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k])
                    continue;
                anyValid = true;
                Linear1D(enc0, tokens, tokOffset + k * featDim, tmp96, 0);
                GeluInPlace(tmp96, 0, DModel);
                Linear1D(enc2, tmp96, 0, kvOut, k * DModel);
            }
            return anyValid;
        }

        private static void CrossAttentionSingle(
            in CrossAttnWeights attn,
            float[] query96,
            float[] kvTokens,
            bool[] mask,
            int maskOffset,
            int kCount,
            bool anyValid,
            float[] dst96,
            Workspace ws)
        {
            if (!anyValid)
            {
                // In micro_policy.py: out = out * any_valid.float(); return self.out_proj(out)
                // When any_valid == false, out is all zeros, so out_proj(0) == out_proj.Bias!
                Array.Copy(attn.OutProj.Bias, 0, dst96, 0, DModel);
                return;
            }

            Linear1D(attn.QProj, query96, 0, ws.AttnQ, 0);
            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k]) continue;
                int off = k * DModel;
                Linear1D(attn.KProj, kvTokens, off, ws.AttnK, off);
                Linear1D(attn.VProj, kvTokens, off, ws.AttnV, off);
            }

            for (int h = 0; h < NHeads; h++)
            {
                int hOff = h * DHead;
                float maxScore = float.NegativeInfinity;

                for (int k = 0; k < kCount; k++)
                {
                    if (!mask[maskOffset + k])
                    {
                        ws.AttnScores[k] = MaskedLogit;
                        if (MaskedLogit > maxScore) maxScore = MaskedLogit;
                        continue;
                    }

                    int kOff = k * DModel + hOff;
                    float dot = 0f;
                    for (int d = 0; d < DHead; d++)
                        dot += ws.AttnQ[hOff + d] * ws.AttnK[kOff + d];
                    float sc = dot * AttnScale;
                    ws.AttnScores[k] = sc;
                    if (sc > maxScore) maxScore = sc;
                }

                float sumExp = 0f;
                for (int k = 0; k < kCount; k++)
                {
                    float e = (float)Math.Exp(ws.AttnScores[k] - maxScore);
                    ws.AttnScores[k] = e;
                    sumExp += e;
                }

                float invSum = sumExp > 0f ? 1f / sumExp : 0f;
                for (int d = 0; d < DHead; d++)
                    ws.AttnOut[hOff + d] = 0f;

                for (int k = 0; k < kCount; k++)
                {
                    float w = ws.AttnScores[k] * invSum;
                    if (w <= 1e-12f || !mask[maskOffset + k]) continue;
                    int vOff = k * DModel + hOff;
                    for (int d = 0; d < DHead; d++)
                        ws.AttnOut[hOff + d] += w * ws.AttnV[vOff + d];
                }
            }

            Linear1D(attn.OutProj, ws.AttnOut, 0, dst96, 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void Linear1D(in LinearWeights layer, float[] src, int srcOffset, float[] dst, int dstOffset)
        {
            int outDim = layer.OutDim;
            int inDim = layer.InDim;
            float[] w = layer.Weight;
            float[] b = layer.Bias;
            int wRow = 0;
            for (int o = 0; o < outDim; o++)
            {
                float sum = b[o];
                int i = 0;
                int unrollEnd = inDim - 3;
                for (; i < unrollEnd; i += 4)
                {
                    sum += w[wRow + i] * src[srcOffset + i]
                         + w[wRow + i + 1] * src[srcOffset + i + 1]
                         + w[wRow + i + 2] * src[srcOffset + i + 2]
                         + w[wRow + i + 3] * src[srcOffset + i + 3];
                }
                for (; i < inDim; i++)
                {
                    sum += w[wRow + i] * src[srcOffset + i];
                }
                dst[dstOffset + o] = sum;
                wRow += inDim;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LayerNormInPlace(in LayerNormWeights ln, float[] buf, int offset)
        {
            int dim = ln.Dim;
            float sum = 0f;
            for (int i = 0; i < dim; i++)
                sum += buf[offset + i];
            float mean = sum / dim;

            float varSum = 0f;
            for (int i = 0; i < dim; i++)
            {
                float d = buf[offset + i] - mean;
                varSum += d * d;
            }
            float invStd = (float)(1.0 / Math.Sqrt(varSum / dim + LayerNormEps));
            float[] gamma = ln.Gamma;
            float[] beta = ln.Beta;
            for (int i = 0; i < dim; i++)
            {
                buf[offset + i] = (buf[offset + i] - mean) * invStd * gamma[i] + beta[i];
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void GeluInPlace(float[] buf, int offset, int count)
        {
            for (int i = 0; i < count; i++)
            {
                float x = buf[offset + i];
                double z = x * InvSqrt2;
                double sign = z >= 0.0 ? 1.0 : -1.0;
                double az = z >= 0.0 ? z : -z;
                double t = 1.0 / (1.0 + 0.3275911 * az);
                double poly = (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t;
                double erf = sign * (1.0 - poly * Math.Exp(-az * az));
                buf[offset + i] = (float)(0.5 * x * (1.0 + erf));
            }
        }
    }
}
