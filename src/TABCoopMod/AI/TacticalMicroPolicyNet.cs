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
    /// Zero-dependency pure C# float32 inference engine for Micro v11f (55-dim <c>MicroV7PolicyNet</c>
    /// pure-vanilla architecture with Lucifer/Titan/Veteran channels &amp; <c>DeffensesLife</c> scaling,
    /// <c>triage_head</c> stripped for Tactical Adjutant unit-micro assist; backward-compatible with 52-dim weights).
    ///
    /// Evaluates dynamic-N decentralized unit observations:
    ///   - <c>self_feat [55]</c> (16-ray passability, per-unit deconflicted alert, UI-honest wave cues, next-shot wake risk, Lucifer/Titan/Veteran)
    ///   - <c>enemy_tokens [16, 14]</c> (watched aggro-target channels ch12/ch13)
    ///   - <c>ally_tokens [8, 12]</c> (parallel teammate order intent &amp; combat status)
    ///   - <c>bldg_tokens [16, 8]</c> (objective top-16 structures with 360-deg octant coverage)
    /// into:
    ///   - flat-focus 21-way <c>cmd_logits</c> (<c>0=Stop, 1=MoveTo, 2=AttackMove, 3=Strongest, 4=Nearest, 5..20=FocusEnemy</c>)
    ///   - precision continuous <c>(dx, dy)</c> coordinates via 4-mode SO(2)-equivariant von Mises mixture (24 angles)
    ///     + directional-cone-conditioned radial bin (12 bins, 0.4c..32.5c) + continuous sub-bin residual (0.01c precision).
    ///
    /// Achieves zero steady-state GC allocations and &lt; 1e-4 float32 parity against ONNX Runtime.
    /// </summary>
    public sealed class TacticalMicroPolicyNet
    {
        public const int SelfFeatDim = 52;
        public const int SelfFeatDim55 = 55;
        public const int KEnemy = 16;
        public const int EnemyFeatDim = 14;
        public const int KAlly = 8;
        public const int AllyFeatDim = 12;
        public const int KBldg = 16;
        public const int BldgFeatDim = 8;

        public const int NRays = 16;
        public const int NModes = 4;
        public const int NTheta = 24;
        public const int NRad = 12;

        public const int CmdStop = 0;
        public const int CmdMoveTo = 1;
        public const int CmdAttackMove = 2;
        public const int CmdSetStrongest = 3;
        public const int CmdSetNearest = 4;
        public const int CmdFocusEnemy0 = 5; // 5..20 (16 enemy pointer slots)
        public const int NumCommands = CmdFocusEnemy0 + KEnemy; // 21

        public const int GoalPatrolDefend = 0;
        public const int GoalClearPush = 1;
        public const int GoalGarrisonChoke = 2;
        public const int GoalRetreatSilence = 3;

        public const int DModel = 128;
        public const int NHeads = 4;
        public const int DHead = DModel / NHeads; // 32
        public const int DVec = DModel / 4;       // 32
        public const int DirCtxDim = 12;

        private const float MaskedLogit = -10000f;
        private const float LayerNormEps = 1e-5f;
        private const float InvSqrt2 = 0.7071067811865475f;
        private const float ThetaHalfRad = (float)(Math.PI / NTheta);

        private static readonly float AttnScale = (float)(1.0 / Math.Sqrt(DHead));
        private static readonly float VecScale = (float)(1.0 / Math.Sqrt(DVec));
        private static readonly float PtrScale = (float)(1.0 / Math.Sqrt(DModel));

        private static readonly float[] Angles24 = new float[NTheta];
        private static readonly float[] Dir24Cos = new float[NTheta];
        private static readonly float[] Dir24Sin = new float[NTheta];
        private static readonly int[] InterpI0 = new int[NTheta];
        private static readonly int[] InterpI1 = new int[NTheta];
        private static readonly float[] InterpW0 = new float[NTheta];
        private static readonly float[] InterpW1 = new float[NTheta];

        private static readonly float[] RadCenters =
        {
            0.75f, 1.50f, 2.50f, 3.80f, 5.50f, 7.50f, 10.0f, 13.0f, 16.5f, 20.5f, 25.0f, 30.0f
        };

        private static readonly float[] RadHalves =
        {
            0.35f, 0.40f, 0.55f, 0.70f, 0.90f, 1.10f, 1.35f, 1.60f, 1.85f, 2.10f, 2.35f, 2.50f
        };

        public const string EmbeddedResourceName = "TABCoopMod.Resources.tab_exp_micro_v11f.tbm";

        static TacticalMicroPolicyNet()
        {
            for (int k = 0; k < NTheta; k++)
            {
                double ang = k * (2.0 * Math.PI / NTheta);
                Angles24[k] = (float)ang;
                Dir24Cos[k] = (float)Math.Cos(ang);
                Dir24Sin[k] = (float)Math.Sin(ang);

                double pos = (double)(k * NRays) / NTheta;
                int i0 = ((int)Math.Floor(pos)) % NRays;
                int i1 = (i0 + 1) % NRays;
                float frac = (float)(pos - Math.Floor(pos));
                InterpI0[k] = i0;
                InterpI1[k] = i1;
                InterpW0[k] = 1.0f - frac;
                InterpW1[k] = frac;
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
        /// Also caches encoded unit/token embeddings from <see cref="EncodeUnit"/> so
        /// <see cref="DecodePrecisionCoordinate"/> can run lazily only for MoveTo / AttackMove.
        /// </summary>
        public sealed class Workspace
        {
            internal readonly float[] Tmp128A = new float[DModel];
            internal readonly float[] Tmp128B = new float[DModel];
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

            internal readonly float[] Fused512 = new float[DModel * 4];
            internal readonly float[] Trunk256 = new float[DModel * 2];
            internal readonly float[] Emb128 = new float[DModel];

            internal readonly float[] BaseLg5 = new float[CmdFocusEnemy0];
            internal readonly float[] PtrQ = new float[DModel];
            internal readonly float[] PtrK = new float[DModel];

            // Coordinate head buffers
            internal readonly float[] HC = new float[DModel];
            internal readonly float[] Ray24 = new float[NTheta];
            internal readonly float[] DirCtx12 = new float[DirCtxDim];
            internal readonly float[] ThQ384 = new float[NModes * 3 * DVec];
            internal readonly float[] ThK384 = new float[NModes * 3 * DVec];
            internal readonly float[] ThScores0 = new float[KEnemy * NModes];
            internal readonly float[] ThRadRaw = new float[KEnemy * NModes];
            internal readonly float[] ThTanRaw = new float[KEnemy * NModes];
            internal readonly float[] ThSelf24 = new float[NModes * 6];
            internal readonly float[] ThKappa4 = new float[NModes];
            internal readonly float[] ThBias4 = new float[NModes];
            internal readonly float[] ThTmp1 = new float[1];
            internal readonly float[] ThLogits24 = new float[NTheta];
            internal readonly float[] VecEX = new float[NModes];
            internal readonly float[] VecEY = new float[NModes];
            internal readonly float[] VecAX = new float[NModes];
            internal readonly float[] VecAY = new float[NModes];
            internal readonly float[] VecBX = new float[NModes];
            internal readonly float[] VecBY = new float[NModes];
            internal readonly float[] VUnitX = new float[NModes];
            internal readonly float[] VUnitY = new float[NModes];

            internal readonly float[] RadIn140 = new float[DModel + DirCtxDim];
            internal readonly float[] RadHidden128 = new float[DModel];
            internal readonly float[] RadLogits12 = new float[NRad];

            internal readonly float[] ResIn152 = new float[DModel + DirCtxDim + NRad];
            internal readonly float[] ResHidden64 = new float[DModel / 2];
            internal readonly float[] ResMu2 = new float[2];

            internal bool AnyEnemy;
            internal bool AnyAlly;
            internal bool AnyBldg;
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

        private readonly LinearWeights _cmdBaseHead;
        private readonly LinearWeights _enemyPtrQ;
        private readonly LinearWeights _enemyPtrK;

        private readonly float[] _cmdCondEmb; // [2 * DModel]: row 0 = MoveTo, row 1 = AttackMove
        private readonly LinearWeights _coordCtx0;
        private readonly LayerNormWeights _coordCtx1;

        private readonly LinearWeights _thEQ;
        private readonly LinearWeights _thEK;
        private readonly LinearWeights _thAQ;
        private readonly LinearWeights _thAK;
        private readonly LinearWeights _thBQ;
        private readonly LinearWeights _thBK;
        private readonly LinearWeights _thSelfCoef;
        private readonly LinearWeights _thModeKappa;
        private readonly LinearWeights _thModeBias;
        private readonly LinearWeights _thPassScale;

        private readonly LinearWeights _radMlp0;
        private readonly LinearWeights _radMlp2;
        private readonly LinearWeights _resMlp0;
        private readonly LinearWeights _resMlp2;

        public int ParameterCount { get; }
        public uint BinaryFormatVersion { get; }
        public int SelfFeatureDim { get; }
        public bool SupportsVanilla55 => SelfFeatureDim >= SelfFeatDim55;

        private TacticalMicroPolicyNet(Dictionary<string, (int[] Shape, float[] Data)> tensors, int paramCount, uint formatVersion)
        {
            ParameterCount = paramCount;
            BinaryFormatVersion = formatVersion;

            int selfInDim = tensors.TryGetValue("self_enc.0.weight", out var sw) && sw.Shape.Length == 2
                ? sw.Shape[1]
                : SelfFeatDim;
            if (selfInDim != SelfFeatDim && selfInDim != SelfFeatDim55)
                throw new InvalidDataException($"Unsupported micro policy self_feat dim={selfInDim} (expected 52 or 55).");
            SelfFeatureDim = selfInDim;

            _selfEnc0 = GetLinear(tensors, "self_enc.0", DModel, selfInDim);
            _selfEnc1 = GetLayerNorm(tensors, "self_enc.1", DModel);
            _selfEnc3 = GetLinear(tensors, "self_enc.3", DModel, DModel);
            _selfEnc4 = GetLayerNorm(tensors, "self_enc.4", DModel);

            _enemyEnc0 = GetLinear(tensors, "enemy_enc.0", DModel, EnemyFeatDim);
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

            _cmdBaseHead = GetLinear(tensors, "cmd_base_head", CmdFocusEnemy0, DModel);
            _enemyPtrQ = GetLinear(tensors, "enemy_ptr_q", DModel, DModel);
            _enemyPtrK = GetLinear(tensors, "enemy_ptr_k", DModel, DModel);

            if (!tensors.TryGetValue("cmd_cond_emb.weight", out var cce)
                || cce.Shape.Length != 2 || cce.Shape[0] != 2 || cce.Shape[1] != DModel)
                throw new InvalidDataException("Missing or mismatched 'cmd_cond_emb.weight' [2, 128].");
            _cmdCondEmb = cce.Data;

            _coordCtx0 = GetLinear(tensors, "coord_ctx.0", DModel, DModel);
            _coordCtx1 = GetLayerNorm(tensors, "coord_ctx.1", DModel);

            int vecProjOut = NModes * 3 * DVec; // 384
            _thEQ = GetLinear(tensors, "th_e_q", vecProjOut, DModel);
            _thEK = GetLinear(tensors, "th_e_k", vecProjOut, DModel);
            _thAQ = GetLinear(tensors, "th_a_q", vecProjOut, DModel);
            _thAK = GetLinear(tensors, "th_a_k", vecProjOut, DModel);
            _thBQ = GetLinear(tensors, "th_b_q", vecProjOut, DModel);
            _thBK = GetLinear(tensors, "th_b_k", vecProjOut, DModel);
            _thSelfCoef = GetLinear(tensors, "th_self_coef", NModes * 6, DModel);
            _thModeKappa = GetLinear(tensors, "th_mode_kappa", NModes, DModel);
            _thModeBias = GetLinear(tensors, "th_mode_bias", NModes, DModel);
            _thPassScale = GetLinear(tensors, "th_pass_scale", 1, DModel);

            _radMlp0 = GetLinear(tensors, "rad_mlp.0", DModel, DModel + DirCtxDim);
            _radMlp2 = GetLinear(tensors, "rad_mlp.2", NRad, DModel);
            _resMlp0 = GetLinear(tensors, "res_mlp.0", DModel / 2, DModel + DirCtxDim + NRad);
            _resMlp2 = GetLinear(tensors, "res_mlp.2", 2, DModel / 2);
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
                if (magic.Length != 4 || magic[0] != (byte)'T' || magic[1] != (byte)'B' || magic[2] != (byte)'M' || magic[3] != (byte)'4')
                    throw new InvalidDataException("Invalid TacticalMicroPolicyNet v9 (TBM4) binary header magic.");

                uint version = br.ReadUInt32();
                uint dModel = br.ReadUInt32();
                uint count = br.ReadUInt32();
                if (version != 4u || dModel != DModel)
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

                var net = new TacticalMicroPolicyNet(dict, totalParams, version);
                ModLogger.Info($"[TacticalMicroPolicyNet] Loaded Micro v11f neural policy (fmt=TBM4 v{version}, d={dModel}, sf={net.SelfFeatureDim}, {count} tensors, {totalParams} params).");
                return net;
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
        /// Runs the Micro v9b entity-attention encoder and command head for a single unit, writing
        /// 21-way <paramref name="cmdLogitsOut"/> (with native TAB priority &amp; watched-focus legality masks)
        /// and caching encoded embeddings in <paramref name="ws"/> for optional lazy
        /// <see cref="DecodePrecisionCoordinate"/> calls.
        /// </summary>
        public void EncodeUnit(
            float[] selfFeat, int selfOffset,
            float[] enemyTokens, int enemyTokOffset,
            bool[] enemyMask, int enemyMaskOffset,
            float[] allyTokens, int allyTokOffset,
            bool[] allyMask, int allyMaskOffset,
            float[] bldgTokens, int bldgTokOffset,
            bool[] bldgMask, int bldgMaskOffset,
            float[] cmdLogitsOut, int logitsOffset,
            Workspace ws)
        {
            if (ws == null) ws = new Workspace();

            // 1. self_enc: Linear(52->128) -> LN -> GELU -> Linear(128->128) -> LN -> GELU
            Linear1D(_selfEnc0, selfFeat, selfOffset, ws.Tmp128A, 0);
            LayerNormInPlace(_selfEnc1, ws.Tmp128A, 0);
            GeluInPlace(ws.Tmp128A, 0, DModel);

            Linear1D(_selfEnc3, ws.Tmp128A, 0, ws.HSelf, 0);
            LayerNormInPlace(_selfEnc4, ws.HSelf, 0);
            GeluInPlace(ws.HSelf, 0, DModel);

            // 2. Sparse token encoders (only unmasked slots need encoding; all-masked paths zero out cleanly)
            ws.AnyEnemy = EncodeTokensSparse(_enemyEnc0, _enemyEnc2, enemyTokens, enemyTokOffset, EnemyFeatDim, enemyMask, enemyMaskOffset, KEnemy, ws.EKv, ws.Tmp128A);
            ws.AnyAlly = EncodeTokensSparse(_allyEnc0, _allyEnc2, allyTokens, allyTokOffset, AllyFeatDim, allyMask, allyMaskOffset, KAlly, ws.AKv, ws.Tmp128A);
            ws.AnyBldg = EncodeTokensSparse(_bldgEnc0, _bldgEnc2, bldgTokens, bldgTokOffset, BldgFeatDim, bldgMask, bldgMaskOffset, KBldg, ws.BKv, ws.Tmp128A);

            // 3. 4-head single-query Cross-Attention
            CrossAttentionSingle(_enemyAttn, ws.HSelf, ws.EKv, enemyMask, enemyMaskOffset, KEnemy, ws.AnyEnemy, ws.HE, ws);
            CrossAttentionSingle(_allyAttn, ws.HSelf, ws.AKv, allyMask, allyMaskOffset, KAlly, ws.AnyAlly, ws.HA, ws);
            CrossAttentionSingle(_bldgAttn, ws.HSelf, ws.BKv, bldgMask, bldgMaskOffset, KBldg, ws.AnyBldg, ws.HB, ws);

            // 4. Fuse [h_self, h_e, h_a, h_b] -> LN(512) -> Trunk(512->256->128)
            Array.Copy(ws.HSelf, 0, ws.Fused512, 0, DModel);
            Array.Copy(ws.HE, 0, ws.Fused512, DModel, DModel);
            Array.Copy(ws.HA, 0, ws.Fused512, DModel * 2, DModel);
            Array.Copy(ws.HB, 0, ws.Fused512, DModel * 3, DModel);
            LayerNormInPlace(_fuseNorm, ws.Fused512, 0);

            Linear1D(_trunk0, ws.Fused512, 0, ws.Trunk256, 0);
            GeluInPlace(ws.Trunk256, 0, DModel * 2);

            Linear1D(_trunk2, ws.Trunk256, 0, ws.Emb128, 0);
            LayerNormInPlace(_trunk3, ws.Emb128, 0);
            GeluInPlace(ws.Emb128, 0, DModel);

            // 5. Flat-focus 21-way command logits (native sf[7] priority legality + watched focus mask)
            Linear1D(_cmdBaseHead, ws.Emb128, 0, ws.BaseLg5, 0);
            bool isStrong = selfFeat[selfOffset + 7] > 0.5f;
            cmdLogitsOut[logitsOffset + CmdStop] = ws.BaseLg5[0];
            cmdLogitsOut[logitsOffset + CmdMoveTo] = ws.BaseLg5[1];
            cmdLogitsOut[logitsOffset + CmdAttackMove] = ws.BaseLg5[2];
            cmdLogitsOut[logitsOffset + CmdSetStrongest] = isStrong ? MaskedLogit : ws.BaseLg5[3];
            cmdLogitsOut[logitsOffset + CmdSetNearest] = isStrong ? ws.BaseLg5[4] : MaskedLogit;

            if (ws.AnyEnemy)
            {
                Linear1D(_enemyPtrQ, ws.Emb128, 0, ws.PtrQ, 0);
                for (int k = 0; k < KEnemy; k++)
                {
                    bool validFoc = enemyMask[enemyMaskOffset + k]
                                 && enemyTokens[enemyTokOffset + k * EnemyFeatDim + 6] > 0.5f;
                    if (!validFoc)
                    {
                        cmdLogitsOut[logitsOffset + CmdFocusEnemy0 + k] = MaskedLogit;
                        continue;
                    }
                    Linear1D(_enemyPtrK, ws.EKv, k * DModel, ws.PtrK, 0);
                    float dot = 0f;
                    for (int d = 0; d < DModel; d++)
                        dot += ws.PtrQ[d] * ws.PtrK[d];
                    cmdLogitsOut[logitsOffset + CmdFocusEnemy0 + k] = dot * PtrScale;
                }
            }
            else
            {
                for (int k = 0; k < KEnemy; k++)
                    cmdLogitsOut[logitsOffset + CmdFocusEnemy0 + k] = MaskedLogit;
            }
        }

        /// <summary>
        /// Decodes continuous relative world-cell displacement <c>(dx, dy)</c> using the embeddings cached
        /// in <paramref name="ws"/> by an immediately preceding <see cref="EncodeUnit"/> call.
        /// <paramref name="cmdKindIdx"/>: <c>0 = MoveTo</c>, <c>1 = AttackMove</c>.
        /// </summary>
        public void DecodePrecisionCoordinate(
            int cmdKindIdx,
            float[] selfFeat, int selfOffset,
            float[] enemyTokens, int enemyTokOffset,
            bool[] enemyMask, int enemyMaskOffset,
            float[] allyTokens, int allyTokOffset,
            bool[] allyMask, int allyMaskOffset,
            float[] bldgTokens, int bldgTokOffset,
            bool[] bldgMask, int bldgMaskOffset,
            Workspace ws,
            out float dx,
            out float dy)
        {
            // 1. Conditioned coordinate context h_c = GELU(LN(Linear(emb + cmd_cond_emb[cmdKindIdx])))
            int condOff = (cmdKindIdx == 0 ? 0 : 1) * DModel;
            for (int d = 0; d < DModel; d++)
                ws.Tmp128A[d] = ws.Emb128[d] + _cmdCondEmb[condOff + d];

            Linear1D(_coordCtx0, ws.Tmp128A, 0, ws.HC, 0);
            LayerNormInPlace(_coordCtx1, ws.HC, 0);
            GeluInPlace(ws.HC, 0, DModel);

            // 2. 4-mode SO(2)-equivariant vector pooling over enemies, allies, buildings & global unit vectors
            MultimodeVecPool(_thEQ, _thEK, ws.HC, ws.EKv, enemyTokens, enemyTokOffset, EnemyFeatDim, enemyMask, enemyMaskOffset, KEnemy, ws.AnyEnemy, ws, ws.VecEX, ws.VecEY);
            MultimodeVecPool(_thAQ, _thAK, ws.HC, ws.AKv, allyTokens, allyTokOffset, AllyFeatDim, allyMask, allyMaskOffset, KAlly, ws.AnyAlly, ws, ws.VecAX, ws.VecAY);
            MultimodeVecPool(_thBQ, _thBK, ws.HC, ws.BKv, bldgTokens, bldgTokOffset, BldgFeatDim, bldgMask, bldgMaskOffset, KBldg, ws.AnyBldg, ws, ws.VecBX, ws.VecBY);

            UnitAndPerp(selfFeat[selfOffset + 10], selfFeat[selfOffset + 11], out float rCcX, out float rCcY, out float pCcX, out float pCcY);
            UnitAndPerp(selfFeat[selfOffset + 33], selfFeat[selfOffset + 34], out float rGlX, out float rGlY, out float pGlX, out float pGlY);
            UnitAndPerp(selfFeat[selfOffset + 37], selfFeat[selfOffset + 38], out float rAlX, out float rAlY, out _, out _);
            float wvMask = selfFeat[selfOffset + 48];
            float rWvX = selfFeat[selfOffset + 46] * wvMask;
            float rWvY = selfFeat[selfOffset + 47] * wvMask;

            Linear1D(_thSelfCoef, ws.HC, 0, ws.ThSelf24, 0);
            Linear1D(_thModeKappa, ws.HC, 0, ws.ThKappa4, 0);
            Linear1D(_thModeBias, ws.HC, 0, ws.ThBias4, 0);
            Linear1D(_thPassScale, ws.HC, 0, ws.ThTmp1, 0);
            float passScale = Softplus(ws.ThTmp1[0]);

            for (int m = 0; m < NModes; m++)
            {
                int sOff = m * 6;
                float w0 = (float)Math.Tanh(ws.ThSelf24[sOff + 0]) * 3.0f;
                float w1 = (float)Math.Tanh(ws.ThSelf24[sOff + 1]) * 3.0f;
                float w2 = (float)Math.Tanh(ws.ThSelf24[sOff + 2]) * 3.0f;
                float w3 = (float)Math.Tanh(ws.ThSelf24[sOff + 3]) * 3.0f;
                float w4 = (float)Math.Tanh(ws.ThSelf24[sOff + 4]) * 3.0f;
                float w5 = (float)Math.Tanh(ws.ThSelf24[sOff + 5]) * 3.0f;

                float vx = ws.VecEX[m] + ws.VecAX[m] + ws.VecBX[m]
                         + w0 * rCcX + w1 * pCcX + w2 * rGlX + w3 * pGlX + w4 * rAlX + w5 * rWvX;
                float vy = ws.VecEY[m] + ws.VecAY[m] + ws.VecBY[m]
                         + w0 * rCcY + w1 * pCcY + w2 * rGlY + w3 * pGlY + w4 * rAlY + w5 * rWvY;

                float invNorm = (float)(1.0 / Math.Sqrt((double)(vx * vx + vy * vy) + 1.0));
                ws.VUnitX[m] = vx * invNorm;
                ws.VUnitY[m] = vy * invNorm;

                float kVal = 0.5f + Softplus(ws.ThKappa4[m]);
                ws.ThKappa4[m] = kVal > 6.0f ? 6.0f : kVal;
            }

            // 3. 16->24 passability interpolation & 4-component von Mises logsumexp -> theta argmax
            int rayBase = selfOffset + 13;
            int thBest = 0;
            float thBestLg = float.NegativeInfinity;
            for (int k = 0; k < NTheta; k++)
            {
                float rayK = selfFeat[rayBase + InterpI0[k]] * InterpW0[k]
                           + selfFeat[rayBase + InterpI1[k]] * InterpW1[k];
                ws.Ray24[k] = rayK;

                float cK = Dir24Cos[k];
                float sK = Dir24Sin[k];

                float lg0 = (ws.VUnitX[0] * cK + ws.VUnitY[0] * sK) * ws.ThKappa4[0] + ws.ThBias4[0];
                float lg1 = (ws.VUnitX[1] * cK + ws.VUnitY[1] * sK) * ws.ThKappa4[1] + ws.ThBias4[1];
                float lg2 = (ws.VUnitX[2] * cK + ws.VUnitY[2] * sK) * ws.ThKappa4[2] + ws.ThBias4[2];
                float lg3 = (ws.VUnitX[3] * cK + ws.VUnitY[3] * sK) * ws.ThKappa4[3] + ws.ThBias4[3];

                float maxM = lg0;
                if (lg1 > maxM) maxM = lg1;
                if (lg2 > maxM) maxM = lg2;
                if (lg3 > maxM) maxM = lg3;

                double sumExp = Math.Exp(lg0 - maxM) + Math.Exp(lg1 - maxM)
                              + Math.Exp(lg2 - maxM) + Math.Exp(lg3 - maxM);
                float thLg = (float)(maxM + Math.Log(sumExp)) + passScale * (rayK - 1.0f);
                ws.ThLogits24[k] = thLg;
                if (thLg > thBestLg)
                {
                    thBestLg = thLg;
                    thBest = k;
                }
            }

            // 4. 12-dim SO(2)-invariant directional cone features along chosen u_th = dir24[thBest]
            float uThX = Dir24Cos[thBest];
            float uThY = Dir24Sin[thBest];
            float pThX = -uThY;
            float pThY = uThX;

            ConeMin(enemyTokens, enemyTokOffset, EnemyFeatDim, enemyMask, enemyMaskOffset, KEnemy, uThX, uThY, out float eMinD, out int eMinI);
            float eAwC = eMinD < 1.49f ? enemyTokens[enemyTokOffset + eMinI * EnemyFeatDim + 5] : 0f;

            ConeMin(bldgTokens, bldgTokOffset, BldgFeatDim, bldgMask, bldgMaskOffset, KBldg, uThX, uThY, out float bMinD, out int bMinI);
            float bUaC = bMinD < 1.49f ? bldgTokens[bldgTokOffset + bMinI * BldgFeatDim + 4] : 0f;

            ConeMin(allyTokens, allyTokOffset, AllyFeatDim, allyMask, allyMaskOffset, KAlly, uThX, uThY, out float aMinD, out _);

            ws.DirCtx12[0] = ws.Ray24[thBest];
            ws.DirCtx12[1] = eMinD;
            ws.DirCtx12[2] = eAwC;
            ws.DirCtx12[3] = bMinD;
            ws.DirCtx12[4] = bUaC;
            ws.DirCtx12[5] = aMinD;
            ws.DirCtx12[6] = selfFeat[selfOffset + 10] * uThX + selfFeat[selfOffset + 11] * uThY;
            ws.DirCtx12[7] = selfFeat[selfOffset + 10] * pThX + selfFeat[selfOffset + 11] * pThY;
            ws.DirCtx12[8] = selfFeat[selfOffset + 33] * uThX + selfFeat[selfOffset + 34] * uThY;
            ws.DirCtx12[9] = selfFeat[selfOffset + 33] * pThX + selfFeat[selfOffset + 34] * pThY;
            ws.DirCtx12[10] = selfFeat[selfOffset + 37] * uThX + selfFeat[selfOffset + 38] * uThY;
            ws.DirCtx12[11] = selfFeat[selfOffset + 37] * pThX + selfFeat[selfOffset + 38] * pThY;

            // 5. Radial bin MLP: [h_c (128), dir_ctx (12)] -> 128 -> GELU -> 12
            Array.Copy(ws.HC, 0, ws.RadIn140, 0, DModel);
            Array.Copy(ws.DirCtx12, 0, ws.RadIn140, DModel, DirCtxDim);
            Linear1D(_radMlp0, ws.RadIn140, 0, ws.RadHidden128, 0);
            GeluInPlace(ws.RadHidden128, 0, DModel);
            Linear1D(_radMlp2, ws.RadHidden128, 0, ws.RadLogits12, 0);

            int rBest = 0;
            float rBestLg = ws.RadLogits12[0];
            for (int r = 1; r < NRad; r++)
            {
                if (ws.RadLogits12[r] > rBestLg)
                {
                    rBestLg = ws.RadLogits12[r];
                    rBest = r;
                }
            }

            // 6. Sub-bin residual MLP: [h_c (128), dir_ctx (12), one_hot(rBest, 12)] -> 64 -> GELU -> 2
            Array.Copy(ws.RadIn140, 0, ws.ResIn152, 0, DModel + DirCtxDim);
            Array.Clear(ws.ResIn152, DModel + DirCtxDim, NRad);
            ws.ResIn152[DModel + DirCtxDim + rBest] = 1.0f;

            Linear1D(_resMlp0, ws.ResIn152, 0, ws.ResHidden64, 0);
            GeluInPlace(ws.ResHidden64, 0, DModel / 2);
            Linear1D(_resMlp2, ws.ResHidden64, 0, ws.ResMu2, 0);

            float mu0 = ws.ResMu2[0];
            float mu1 = ws.ResMu2[1];
            if (mu0 < -2.5f) mu0 = -2.5f; else if (mu0 > 2.5f) mu0 = 2.5f;
            if (mu1 < -2.5f) mu1 = -2.5f; else if (mu1 > 2.5f) mu1 = 2.5f;

            float resTanh0 = (float)Math.Tanh(mu0);
            float resTanh1 = (float)Math.Tanh(mu1);

            double thExact = Angles24[thBest] + resTanh0 * ThetaHalfRad;
            float rExact = RadCenters[rBest] + resTanh1 * RadHalves[rBest];
            if (rExact < 0.35f) rExact = 0.35f;

            dx = rExact * (float)Math.Cos(thExact);
            dy = rExact * (float)Math.Sin(thExact);
        }

        /// <summary>
        /// Evaluates all three ONNX actor outputs (<c>cmd_logits [21]</c>, <c>move_dxdy [2]</c>,
        /// <c>atk_dxdy [2]</c>) for a single unit. Used by golden parity verification tests.
        /// </summary>
        public void EvaluateUnitAllOutputs(
            float[] selfFeat, int selfOffset,
            float[] enemyTokens, int enemyTokOffset,
            bool[] enemyMask, int enemyMaskOffset,
            float[] allyTokens, int allyTokOffset,
            bool[] allyMask, int allyMaskOffset,
            float[] bldgTokens, int bldgTokOffset,
            bool[] bldgMask, int bldgMaskOffset,
            float[] cmdLogitsOut, int logitsOffset,
            out float moveDx, out float moveDy,
            out float atkDx, out float atkDy,
            Workspace ws)
        {
            if (ws == null) ws = new Workspace();
            EncodeUnit(
                selfFeat, selfOffset,
                enemyTokens, enemyTokOffset, enemyMask, enemyMaskOffset,
                allyTokens, allyTokOffset, allyMask, allyMaskOffset,
                bldgTokens, bldgTokOffset, bldgMask, bldgMaskOffset,
                cmdLogitsOut, logitsOffset, ws);

            DecodePrecisionCoordinate(
                0,
                selfFeat, selfOffset,
                enemyTokens, enemyTokOffset, enemyMask, enemyMaskOffset,
                allyTokens, allyTokOffset, allyMask, allyMaskOffset,
                bldgTokens, bldgTokOffset, bldgMask, bldgMaskOffset,
                ws, out moveDx, out moveDy);

            DecodePrecisionCoordinate(
                1,
                selfFeat, selfOffset,
                enemyTokens, enemyTokOffset, enemyMask, enemyMaskOffset,
                allyTokens, allyTokOffset, allyMask, allyMaskOffset,
                bldgTokens, bldgTokOffset, bldgMask, bldgMaskOffset,
                ws, out atkDx, out atkDy);
        }

        /// <summary>
        /// Evaluates all three ONNX actor outputs across a full batch of <paramref name="numUnits"/> units.
        /// </summary>
        public void EvaluateBatchAllOutputs(
            int numUnits,
            float[] selfFeat,
            float[] enemyTokens,
            bool[] enemyMask,
            float[] allyTokens,
            bool[] allyMask,
            float[] bldgTokens,
            bool[] bldgMask,
            float[] cmdLogitsOut,
            float[] moveDxDyOut,
            float[] atkDxDyOut,
            Workspace ws = null)
        {
            if (numUnits <= 0) return;
            if (ws == null) ws = new Workspace();
            for (int i = 0; i < numUnits; i++)
            {
                EvaluateUnitAllOutputs(
                    selfFeat, i * SelfFeatureDim,
                    enemyTokens, i * KEnemy * EnemyFeatDim,
                    enemyMask, i * KEnemy,
                    allyTokens, i * KAlly * AllyFeatDim,
                    allyMask, i * KAlly,
                    bldgTokens, i * KBldg * BldgFeatDim,
                    bldgMask, i * KBldg,
                    cmdLogitsOut, i * NumCommands,
                    out float mvX, out float mvY,
                    out float atkX, out float atkY,
                    ws);
                moveDxDyOut[i * 2] = mvX;
                moveDxDyOut[i * 2 + 1] = mvY;
                atkDxDyOut[i * 2] = atkX;
                atkDxDyOut[i * 2 + 1] = atkY;
            }
        }

        /// <summary>
        /// Exact Hierarchical-6 MAP command decoder matching <c>MicroV7PolicyNet.act_and_value(deterministic=True)</c>:
        /// sums all valid FocusEnemy slot probabilities via <c>logsumexp(cmdLogits[5..20])</c> before comparing
        /// against the 5 base classes (<c>Stop / MoveTo / AttackMove / Strongest / Nearest</c>), eliminating
        /// flat-21 argmax dilution in crowded swarms.
        /// </summary>
        public static int DecodeHierarchical6MapCommand(float[] cmdLogits, int offset)
        {
            bool hasFoc = false;
            float maxFoc = float.NegativeInfinity;
            int bestFocSlot = 0;
            for (int sl = 0; sl < KEnemy; sl++)
            {
                float v = cmdLogits[offset + CmdFocusEnemy0 + sl];
                if (v > -500f)
                {
                    if (!hasFoc || v > maxFoc)
                    {
                        hasFoc = true;
                        maxFoc = v;
                        bestFocSlot = sl;
                    }
                }
            }

            float focLse = -1e9f;
            if (hasFoc)
            {
                double sumExp = 0.0;
                for (int sl = 0; sl < KEnemy; sl++)
                {
                    float v = cmdLogits[offset + CmdFocusEnemy0 + sl];
                    if (v > -500f)
                    {
                        double diff = v - maxFoc;
                        if (diff > -60.0)
                            sumExp += Math.Exp(diff);
                    }
                }
                focLse = (float)(maxFoc + Math.Log(Math.Max(sumExp, 1e-30)));
            }

            int bestCls = 0;
            float bestVal = cmdLogits[offset];
            for (int c = 1; c < CmdFocusEnemy0; c++)
            {
                float v = cmdLogits[offset + c];
                if (v > bestVal)
                {
                    bestVal = v;
                    bestCls = c;
                }
            }

            if (focLse > bestVal)
                return CmdFocusEnemy0 + bestFocSlot;
            return bestCls;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void ConeMin(
            float[] tokens, int tokOffset, int featDim,
            bool[] mask, int maskOffset, int kCount,
            float uThX, float uThY,
            out float minD, out int minIdx)
        {
            float bestD = 2.0f;
            int bestI = 0;
            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k]) continue;
                int rawOff = tokOffset + k * featDim;
                float distN = tokens[rawOff + 2];
                if (distN <= 1e-4f) continue;
                float dotU = tokens[rawOff] * uThX + tokens[rawOff + 1] * uThY;
                float cosU = dotU / distN;
                if (cosU >= 0.82f && distN < bestD)
                {
                    bestD = distN;
                    bestI = k;
                }
            }
            minD = bestD > 1.5f ? 1.5f : bestD;
            minIdx = bestI;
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

        private static void MultimodeVecPool(
            in LinearWeights qProj,
            in LinearWeights kProj,
            float[] hc128,
            float[] kvTokens,
            float[] rawTokens,
            int tokOffset,
            int featDim,
            bool[] mask,
            int maskOffset,
            int kCount,
            bool anyValid,
            Workspace ws,
            float[] outX,
            float[] outY)
        {
            for (int m = 0; m < NModes; m++)
            {
                outX[m] = 0f;
                outY[m] = 0f;
            }
            if (!anyValid)
                return;

            Linear1D(qProj, hc128, 0, ws.ThQ384, 0);

            // Compute [K, M, 3] scores for valid tokens
            for (int k = 0; k < kCount; k++)
            {
                int kmBase = k * NModes;
                if (!mask[maskOffset + k])
                {
                    for (int m = 0; m < NModes; m++)
                        ws.ThScores0[kmBase + m] = MaskedLogit;
                    continue;
                }

                Linear1D(kProj, kvTokens, k * DModel, ws.ThK384, 0);
                for (int m = 0; m < NModes; m++)
                {
                    int mBase = m * (3 * DVec);
                    int b0 = mBase;
                    int b1 = mBase + DVec;
                    int b2 = mBase + 2 * DVec;
                    float s0 = 0f, s1 = 0f, s2 = 0f;
                    for (int d = 0; d < DVec; d++)
                    {
                        s0 += ws.ThQ384[b0 + d] * ws.ThK384[b0 + d];
                        s1 += ws.ThQ384[b1 + d] * ws.ThK384[b1 + d];
                        s2 += ws.ThQ384[b2 + d] * ws.ThK384[b2 + d];
                    }
                    ws.ThScores0[kmBase + m] = s0 * VecScale;
                    ws.ThRadRaw[kmBase + m] = s1 * VecScale;
                    ws.ThTanRaw[kmBase + m] = s2 * VecScale;
                }
            }

            // Softmax over k per mode m, then pool radial/tangential vectors
            for (int m = 0; m < NModes; m++)
            {
                float maxS = float.NegativeInfinity;
                for (int k = 0; k < kCount; k++)
                {
                    float sc = ws.ThScores0[k * NModes + m];
                    if (sc > maxS) maxS = sc;
                }

                float sumExp = 0f;
                for (int k = 0; k < kCount; k++)
                {
                    float e = (float)Math.Exp(ws.ThScores0[k * NModes + m] - maxS);
                    ws.AttnScores[k] = e;
                    sumExp += e;
                }
                float invSum = sumExp > 0f ? 1f / sumExp : 0f;

                float vx = 0f, vy = 0f;
                for (int k = 0; k < kCount; k++)
                {
                    if (!mask[maskOffset + k]) continue;
                    float att = ws.AttnScores[k] * invSum;
                    if (att <= 1e-12f) continue;

                    int km = k * NModes + m;
                    float wRad = att * (float)Math.Tanh(ws.ThRadRaw[km]) * 3.5f;
                    float wTan = att * (float)Math.Tanh(ws.ThTanRaw[km]) * 3.5f;
                    int rawOff = tokOffset + k * featDim;
                    UnitAndPerp(rawTokens[rawOff], rawTokens[rawOff + 1], out float ux, out float uy, out float px, out float py);
                    vx += wRad * ux + wTan * px;
                    vy += wRad * uy + wTan * py;
                }
                outX[m] = vx;
                outY[m] = vy;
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
            float[] tmp128)
        {
            bool anyValid = false;
            for (int k = 0; k < kCount; k++)
            {
                if (!mask[maskOffset + k])
                    continue;
                anyValid = true;
                Linear1D(enc0, tokens, tokOffset + k * featDim, tmp128, 0);
                GeluInPlace(tmp128, 0, DModel);
                Linear1D(enc2, tmp128, 0, kvOut, k * DModel);
            }
            return anyValid;
        }

        private static void CrossAttentionSingle(
            in CrossAttnWeights attn,
            float[] query128,
            float[] kvTokens,
            bool[] mask,
            int maskOffset,
            int kCount,
            bool anyValid,
            float[] dst128,
            Workspace ws)
        {
            if (!anyValid)
            {
                Array.Copy(attn.OutProj.Bias, 0, dst128, 0, DModel);
                return;
            }

            Linear1D(attn.QProj, query128, 0, ws.AttnQ, 0);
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

            Linear1D(attn.OutProj, ws.AttnOut, 0, dst128, 0);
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
