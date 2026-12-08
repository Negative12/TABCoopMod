# generate_modloader_symbol_map.ps1
# Precision metadata + IL fingerprint aligner between Vanilla lib/TheyAreBillions.exe and
# TABModLoader's TheyAreBillions.exe. Resolves all ObfuscatedSymbols.cs entries and extra inline
# #=z... symbols using Type signatures, Property->Field IL links, IL constants (ldc.i8/i4/r4),
# and cross-method field/call usage.

param(
    [Parameter(Mandatory=$true)]
    [string]$TmlExePath,
    [string]$VanillaExePath = "",
    [string]$WorkspaceDir = ""
)

$ErrorActionPreference = "Stop"
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

if ([string]::IsNullOrWhiteSpace($WorkspaceDir)) {
    $WorkspaceDir = Split-Path -Parent $PSScriptRoot
}
if ([string]::IsNullOrWhiteSpace($VanillaExePath)) {
    $VanillaExePath = Join-Path $WorkspaceDir "lib\TheyAreBillions.exe"
}

$csharpHelper = @"
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

public static class IlSymbolAligner
{
    private sealed class SigProvider : ISignatureTypeProvider<string, object>
    {
        private readonly Dictionary<string, string> _typeRename;
        public SigProvider(Dictionary<string, string> typeRename) { _typeRename = typeRename; }
        private string Map(string n) => (_typeRename != null && _typeRename.TryGetValue(n, out var m)) ? m : (n.StartsWith("#=") ? "#OBF" : n);
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            var td = reader.GetTypeDefinition(handle);
            string n = reader.GetString(td.Name);
            string ns = reader.GetString(td.Namespace);
            if (!td.GetDeclaringType().IsNil)
            {
                var dt = reader.GetTypeDefinition(td.GetDeclaringType());
                string dn = reader.GetString(dt.Name);
                string dns = reader.GetString(dt.Namespace);
                string df = string.IsNullOrEmpty(dns) ? dn : dns + "." + dn;
                string fullNested = df + "+" + n;
                if (_typeRename != null && _typeRename.TryGetValue(fullNested, out var mn)) return mn;
                return Map(df) + "+" + (n.StartsWith("#=") ? "#OBF" : n);
            }
            string full = string.IsNullOrEmpty(ns) ? n : ns + "." + n;
            return Map(full);
        }
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            string n = reader.GetString(tr.Name);
            string ns = reader.GetString(tr.Namespace);
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var ptr = reader.GetTypeReference((TypeReferenceHandle)tr.ResolutionScope);
                string pn = reader.GetString(ptr.Name);
                string pns = reader.GetString(ptr.Namespace);
                string pf = string.IsNullOrEmpty(pns) ? pn : pns + "." + pn;
                return Map(pf) + "+" + (n.StartsWith("#=") ? "#OBF" : n);
            }
            string full = string.IsNullOrEmpty(ns) ? n : ns + "." + n;
            return Map(full);
        }
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[" + new string(',', shape.Rank - 1) + "]";
        public string GetByReferenceType(string elementType) => elementType + "&";
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetGenericInstantiation(string genericType, System.Collections.Immutable.ImmutableArray<string> typeArguments)
            => genericType + "<" + string.Join(",", typeArguments) + ">";
        public string GetGenericMethodParameter(object genericContext, int index) => "!!" + index;
        public string GetGenericTypeParameter(object genericContext, int index) => "!" + index;
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fnptr";
        public string GetTypeFromSpecification(MetadataReader reader, object genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
            => reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
    }

    public sealed class AsmIndex : IDisposable
    {
        public FileStream Stream;
        public PEReader Pe;
        public MetadataReader Md;
        public Dictionary<string, TypeDefinitionHandle> TypesByFullName = new Dictionary<string, TypeDefinitionHandle>();

        public AsmIndex(string path)
        {
            Stream = File.OpenRead(path);
            Pe = new PEReader(Stream);
            Md = Pe.GetMetadataReader();
            foreach (var th in Md.TypeDefinitions)
            {
                string fn = GetFullName(th);
                if (!TypesByFullName.ContainsKey(fn))
                    TypesByFullName[fn] = th;
            }
        }

        public string GetFullName(TypeDefinitionHandle th)
        {
            var td = Md.GetTypeDefinition(th);
            string n = Md.GetString(td.Name);
            string ns = Md.GetString(td.Namespace);
            if (!td.GetDeclaringType().IsNil)
                return GetFullName(td.GetDeclaringType()) + "+" + n;
            return string.IsNullOrEmpty(ns) ? n : ns + "." + n;
        }

        public string GetBaseName(TypeDefinition td, Dictionary<string, string> map = null)
        {
            if (td.BaseType.IsNil) return "";
            var prov = new SigProvider(map);
            return td.BaseType.Kind switch
            {
                HandleKind.TypeDefinition => prov.GetTypeFromDefinition(Md, (TypeDefinitionHandle)td.BaseType, 0),
                HandleKind.TypeReference => prov.GetTypeFromReference(Md, (TypeReferenceHandle)td.BaseType, 0),
                HandleKind.TypeSpecification => prov.GetTypeFromSpecification(Md, null, (TypeSpecificationHandle)td.BaseType, 0),
                _ => ""
            };
        }

        public HashSet<long> ExtractNumericConstants(MethodDefinition md)
        {
            var set = new HashSet<long>();
            if (md.RelativeVirtualAddress == 0) return set;
            var il = Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes();
            if (il == null) return set;
            int i = 0;
            while (i < il.Length)
            {
                byte op = il[i++];
                if (op == 0xFE)
                {
                    if (i >= il.Length) break;
                    byte op2 = il[i++];
                    switch (op2)
                    {
                        case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E: i += 2; break;
                        case 0x06: case 0x07: case 0x15: case 0x16: case 0x1A: case 0x1C: case 0x1D: case 0x1E: i += 4; break;
                    }
                    continue;
                }
                if (op == 0x20 && i + 4 <= il.Length) { set.Add(BitConverter.ToInt32(il, i)); i += 4; }
                else if (op == 0x21 && i + 8 <= il.Length) { set.Add(BitConverter.ToInt64(il, i)); i += 8; }
                else if (op == 0x22 && i + 4 <= il.Length) { set.Add(BitConverter.ToInt32(il, i)); i += 4; }
                else if (op == 0x23 && i + 8 <= il.Length) { set.Add(BitConverter.ToInt64(il, i)); i += 8; }
                else if (op == 0x1F && i + 1 <= il.Length) { set.Add((sbyte)il[i]); i += 1; }
                else if (op == 0x45 && i + 4 <= il.Length)
                {
                    int n = BitConverter.ToInt32(il, i); i += 4 + n * 4;
                }
                else if ((op >= 0x0E && op <= 0x13) || (op >= 0x2B && op <= 0x37) || op == 0xDE || op == 0xDF) i += 1;
                else if (op == 0x28 || op == 0x29 || op == 0x2A && false || op == 0x6F || op == 0x70 || op == 0x72 || op == 0x73 || op == 0x74 || op == 0x75 || op == 0x79 || op == 0x7B || op == 0x7C || op == 0x7D || op == 0x7E || op == 0x7F || op == 0x80 || op == 0x81 || op == 0x8C || op == 0x8D || op == 0x8F || op == 0xA3 || op == 0xA4 || op == 0xA5 || op == 0xC2 || op == 0xC6 || op == 0xD0 || (op >= 0x38 && op <= 0x44) || op == 0xDD)
                {
                    i += 4;
                }
            }
            return set;
        }

        public List<FieldDefinitionHandle> ExtractAccessedLocalFields(MethodDefinition md)
        {
            var list = new List<FieldDefinitionHandle>();
            if (md.RelativeVirtualAddress == 0) return list;
            var il = Pe.GetMethodBody(md.RelativeVirtualAddress).GetILBytes();
            if (il == null) return list;
            int i = 0;
            while (i < il.Length)
            {
                byte op = il[i++];
                if (op == 0xFE)
                {
                    if (i >= il.Length) break;
                    byte op2 = il[i++];
                    switch (op2)
                    {
                        case 0x09: case 0x0A: case 0x0B: case 0x0C: case 0x0D: case 0x0E: i += 2; break;
                        case 0x06: case 0x07: case 0x15: case 0x16: case 0x1A: case 0x1C: case 0x1D: case 0x1E: i += 4; break;
                    }
                    continue;
                }
                if ((op >= 0x7B && op <= 0x80) && i + 4 <= il.Length)
                {
                    int tok = BitConverter.ToInt32(il, i);
                    var h = MetadataTokens.EntityHandle(tok);
                    if (h.Kind == HandleKind.FieldDefinition)
                        list.Add((FieldDefinitionHandle)h);
                    i += 4;
                }
                else if (op == 0x20 || op == 0x22 || op == 0x28 || op == 0x29 || op == 0x6F || op == 0x70 || op == 0x72 || op == 0x73 || op == 0x74 || op == 0x75 || op == 0x79 || op == 0x81 || op == 0x8C || op == 0x8D || op == 0x8F || op == 0xA3 || op == 0xA4 || op == 0xA5 || op == 0xC2 || op == 0xC6 || op == 0xD0 || (op >= 0x38 && op <= 0x44) || op == 0xDD)
                    i += 4;
                else if (op == 0x21 || op == 0x23) i += 8;
                else if (op == 0x45 && i + 4 <= il.Length) { int n = BitConverter.ToInt32(il, i); i += 4 + n * 4; }
                else if (op == 0x1F || (op >= 0x0E && op <= 0x13) || (op >= 0x2B && op <= 0x37) || op == 0xDE || op == 0xDF) i += 1;
            }
            return list;
        }

        public Dictionary<FieldDefinitionHandle, string> MapPropertyBackingFields(TypeDefinition td)
        {
            var dict = new Dictionary<FieldDefinitionHandle, string>();
            foreach (var ph in td.GetProperties())
            {
                var p = Md.GetPropertyDefinition(ph);
                string pn = Md.GetString(p.Name);
                if (pn.StartsWith("#=")) continue;
                var acc = p.GetAccessors();
                if (!acc.Getter.IsNil)
                {
                    var gm = Md.GetMethodDefinition(acc.Getter);
                    var fl = ExtractAccessedLocalFields(gm);
                    if (fl.Count == 1 && !dict.ContainsKey(fl[0])) dict[fl[0]] = pn;
                }
                if (!acc.Setter.IsNil)
                {
                    var sm = Md.GetMethodDefinition(acc.Setter);
                    var fl = ExtractAccessedLocalFields(sm);
                    if (fl.Count == 1 && !dict.ContainsKey(fl[0])) dict[fl[0]] = pn;
                }
            }
            return dict;
        }

        public void Dispose() { Pe?.Dispose(); Stream?.Dispose(); }
    }

    public static Dictionary<string, string> BuildTypeMap(AsmIndex van, AsmIndex tml)
    {
        var map = new Dictionary<string, string>
        {
            // Verified static catalog containers sharing ulong resource IDs
            ["#=zqZKzsA47yWa6"] = "ZX.TextTemplates",
            ["#=zqZKzsA47yWa6+#=zrtNti8Q="] = "ZX.TextTemplates+Interface",
            ["#=zYLpZK4K9zSHp"] = "ZX.EntityTemplates",
            ["#=zYLpZK4K9zSHp+#=zyx9SpHmg_Pj8YUXUOQ="] = "ZX.EntityTemplates+Buildings",
            ["#=zYLpZK4K9zSHp+#=zwwyTj9$ODjUy"] = "ZX.EntityTemplates+Zombies"
        };

        foreach (var kv in van.TypesByFullName)
        {
            if (!kv.Key.Contains("#=") && tml.TypesByFullName.ContainsKey(kv.Key))
                map[kv.Key] = kv.Key;
        }

        var tmlNonCompiler = tml.TypesByFullName
            .Where(kv => !kv.Key.Contains("<>") && !kv.Key.StartsWith("AX.ModLoader") && !kv.Key.StartsWith("Costura"))
            .ToList();

        var obfTypes = van.TypesByFullName.Keys.Where(k => k.Contains("#=")).OrderBy(k => k.Contains("+") ? 1 : 0).ThenBy(k => k).ToList();
        for (int pass = 0; pass < 3; pass++)
        {
            var provVan = new SigProvider(map);
            var provTml = new SigProvider(null);
            foreach (string vtName in obfTypes)
            {
                if (map.ContainsKey(vtName)) continue;
                var vtd = van.Md.GetTypeDefinition(van.TypesByFullName[vtName]);
                string vBase = van.GetBaseName(vtd, map);
                var vFields = vtd.GetFields().Select(fh => {
                    var f = van.Md.GetFieldDefinition(fh);
                    bool st = (f.Attributes & FieldAttributes.Static) != 0;
                    return (st ? "S:" : "I:") + f.DecodeSignature(provVan, null);
                }).Where(s => !s.Contains("#OBF")).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

                var vMethods = vtd.GetMethods().Select(mh => {
                    var m = van.Md.GetMethodDefinition(mh);
                    string mn = van.Md.GetString(m.Name);
                    if (mn == ".ctor" || mn == ".cctor") return null;
                    bool st = (m.Attributes & MethodAttributes.Static) != 0;
                    var sig = m.DecodeSignature(provVan, null);
                    string s = (st ? "S:" : "I:") + sig.ReturnType + "(" + string.Join(",", sig.ParameterTypes) + ")";
                    return s.Contains("#OBF") ? null : s;
                }).Where(s => s != null).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

                string best = null;
                double bestScore = -1;
                foreach (var tkv in tmlNonCompiler)
                {
                    if (map.ContainsValue(tkv.Key)) continue;
                    var ttd = tml.Md.GetTypeDefinition(tkv.Value);
                    string tBase = tml.GetBaseName(ttd, null);
                    if (!vBase.Contains("#OBF") && vBase != tBase) continue;
                    if (!vtd.GetDeclaringType().IsNil != !ttd.GetDeclaringType().IsNil) continue;
                    if (!vtd.GetDeclaringType().IsNil)
                    {
                        string vd = van.GetFullName(vtd.GetDeclaringType());
                        string td = tml.GetFullName(ttd.GetDeclaringType());
                        if (map.TryGetValue(vd, out var mvd) && mvd != td) continue;
                    }
                    var tFields = ttd.GetFields().Select(fh => {
                        var f = tml.Md.GetFieldDefinition(fh);
                        bool st = (f.Attributes & FieldAttributes.Static) != 0;
                        return (st ? "S:" : "I:") + f.DecodeSignature(provTml, null);
                    }).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());
                    var tMethods = ttd.GetMethods().Select(mh => {
                        var m = tml.Md.GetMethodDefinition(mh);
                        string mn = tml.Md.GetString(m.Name);
                        if (mn == ".ctor" || mn == ".cctor") return null;
                        bool st = (m.Attributes & MethodAttributes.Static) != 0;
                        var sig = m.DecodeSignature(provTml, null);
                        return (st ? "S:" : "I:") + sig.ReturnType + "(" + string.Join(",", sig.ParameterTypes) + ")";
                    }).Where(s => s != null).GroupBy(x => x).ToDictionary(g => g.Key, g => g.Count());

                    double overlap = 0, total = 0;
                    foreach (var fk in vFields) { total += fk.Value * 2; if (tFields.TryGetValue(fk.Key, out int tc)) overlap += Math.Min(fk.Value, tc) * 2; }
                    foreach (var mk in vMethods) { total += mk.Value * 3; if (tMethods.TryGetValue(mk.Key, out int tc)) overlap += Math.Min(mk.Value, tc) * 3; }
                    double denom = Math.Max(1.0, total + tFields.Values.Sum() + tMethods.Values.Sum());
                    double score = overlap / denom;
                    if (score > bestScore) { bestScore = score; best = tkv.Key; }
                }
                if (best != null && bestScore > 0.15)
                    map[vtName] = best;
            }
        }
        return map;
    }

    public static string ResolveMemberDetailed(AsmIndex van, AsmIndex tml, Dictionary<string, string> typeMap, string obfSymbol)
    {
        var provVan = new SigProvider(typeMap);
        var provTml = new SigProvider(null);
        var hits = new List<string>();

        foreach (var kv in van.TypesByFullName)
        {
            var vtd = van.Md.GetTypeDefinition(kv.Value);
            string mappedType = typeMap.TryGetValue(kv.Key, out var mt) ? mt : (tml.TypesByFullName.ContainsKey(kv.Key) ? kv.Key : null);
            if (mappedType == null || !tml.TypesByFullName.TryGetValue(mappedType, out var tth)) continue;
            var ttd = tml.Md.GetTypeDefinition(tth);

            // Property backing field links
            var vPropFields = van.MapPropertyBackingFields(vtd);
            var tPropFields = tml.MapPropertyBackingFields(ttd);
            var tPropToField = new Dictionary<string, string>();
            foreach (var pf in tPropFields)
                tPropToField[pf.Value] = tml.Md.GetString(tml.Md.GetFieldDefinition(pf.Key).Name);

            // Check fields
            var vfList = vtd.GetFields().ToList();
            for (int fi = 0; fi < vfList.Count; fi++)
            {
                var vf = van.Md.GetFieldDefinition(vfList[fi]);
                if (van.Md.GetString(vf.Name) != obfSymbol) continue;
                bool st = (vf.Attributes & FieldAttributes.Static) != 0;
                string fsig = (st ? "S:" : "I:") + vf.DecodeSignature(provVan, null);

                // 1. Exact property getter/setter link!
                if (vPropFields.TryGetValue(vfList[fi], out string propName))
                {
                    if (tPropToField.TryGetValue(propName, out string exactField))
                    {
                        hits.Add($"FIELD {mappedType}::{exactField} [PROP:{propName}]");
                        continue;
                    }
                    // Also check _PropName convention in TML!
                    string convName = "_" + propName;
                    bool hasConv = ttd.GetFields().Any(tfh => tml.Md.GetString(tml.Md.GetFieldDefinition(tfh).Name) == convName);
                    if (hasConv)
                    {
                        hits.Add($"FIELD {mappedType}::{convName} [PROPCONV:{propName}]");
                        continue;
                    }
                }

                // 2. Signature + non-backing-field ordinal match
                int nonBackingOrd = 0;
                for (int k = 0; k < fi; k++)
                {
                    var fk = van.Md.GetFieldDefinition(vfList[k]);
                    string kn = van.Md.GetString(fk.Name);
                    if (kn.Contains("k__BackingField")) continue;
                    bool stk = (fk.Attributes & FieldAttributes.Static) != 0;
                    if (((stk ? "S:" : "I:") + fk.DecodeSignature(provVan, null)) == fsig) nonBackingOrd++;
                }

                var tMatchesAll = ttd.GetFields()
                    .Select(tfh => tml.Md.GetFieldDefinition(tfh))
                    .Where(tf => {
                        bool tst = (tf.Attributes & FieldAttributes.Static) != 0;
                        return ((tst ? "S:" : "I:") + tf.DecodeSignature(provTml, null)) == fsig;
                    })
                    .Select(tf => tml.Md.GetString(tf.Name))
                    .ToList();
                var tMatchesExplicit = tMatchesAll.Where(n => !n.Contains("k__BackingField")).ToList();

                if (tMatchesAll.Count == 1)
                    hits.Add($"FIELD {mappedType}::{tMatchesAll[0]} [UNIQUE]");
                else if (tMatchesExplicit.Count == 1)
                    hits.Add($"FIELD {mappedType}::{tMatchesExplicit[0]} [UNIQUE_EXP]");
                else if (tMatchesExplicit.Count > 1)
                {
                    string pick = nonBackingOrd < tMatchesExplicit.Count ? tMatchesExplicit[nonBackingOrd] : tMatchesExplicit[0];
                    hits.Add($"FIELD {mappedType}::{pick} [ORD {nonBackingOrd}/{tMatchesExplicit.Count}: {string.Join("|", tMatchesExplicit)}]");
                }
                else
                    hits.Add($"FIELD {mappedType}::? ({fsig})");
            }

            // Check methods
            var vmList = vtd.GetMethods().ToList();
            for (int mi = 0; mi < vmList.Count; mi++)
            {
                var vm = van.Md.GetMethodDefinition(vmList[mi]);
                if (van.Md.GetString(vm.Name) != obfSymbol) continue;
                bool st = (vm.Attributes & MethodAttributes.Static) != 0;
                var sig = vm.DecodeSignature(provVan, null);
                string msig = (st ? "S:" : "I:") + sig.ReturnType + "(" + string.Join(",", sig.ParameterTypes) + ")";
                int vIlLen = vm.RelativeVirtualAddress != 0 ? van.Pe.GetMethodBody(vm.RelativeVirtualAddress).GetILBytes().Length : 0;
                var vNums = van.ExtractNumericConstants(vm);

                var tCands = ttd.GetMethods()
                    .Select(tmh => tml.Md.GetMethodDefinition(tmh))
                    .Where(tm => {
                        string tmn = tml.Md.GetString(tm.Name);
                        if (tmn == ".ctor" || tmn == ".cctor") return false;
                        bool tst = (tm.Attributes & MethodAttributes.Static) != 0;
                        var tsig = tm.DecodeSignature(provTml, null);
                        return ((tst ? "S:" : "I:") + tsig.ReturnType + "(" + string.Join(",", tsig.ParameterTypes) + ")") == msig;
                    })
                    .Select(tm => {
                        int til = tm.RelativeVirtualAddress != 0 ? tml.Pe.GetMethodBody(tm.RelativeVirtualAddress).GetILBytes().Length : 0;
                        var tnums = tml.ExtractNumericConstants(tm);
                        int sharedConsts = vNums.Count > 0 ? vNums.Count(c => tnums.Contains(c)) : 0;
                        int ilDiff = Math.Abs(til - vIlLen);
                        return (Name: tml.Md.GetString(tm.Name), IlLen: til, SharedConsts: sharedConsts, TotalVConsts: vNums.Count, IlDiff: ilDiff);
                    })
                    .ToList();

                if (tCands.Count == 1)
                    hits.Add($"METHOD {mappedType}::{tCands[0].Name} [UNIQUE]");
                else if (tCands.Count > 1)
                {
                    var best = tCands
                        .OrderByDescending(c => c.SharedConsts * 1000 - c.IlDiff)
                        .First();
                    var exactConstMatches = vNums.Count > 0 ? tCands.Where(c => c.SharedConsts == vNums.Count && c.SharedConsts > 0).ToList() : new List<(string Name, int IlLen, int SharedConsts, int TotalVConsts, int IlDiff)>();
                    if (exactConstMatches.Count == 1)
                        hits.Add($"METHOD {mappedType}::{exactConstMatches[0].Name} [CONST:{vNums.Count}]");
                    else
                        hits.Add($"METHOD {mappedType}::{best.Name} [CANDS vIL={vIlLen}: {string.Join("|", tCands.Select(c => $"{c.Name}(il={c.IlLen},c={c.SharedConsts})"))}]");
                }
                else
                    hits.Add($"METHOD {mappedType}::? ({msig})");
            }
        }
        return string.Join(" ; ", hits);
    }
}
"@

Add-Type -TypeDefinition $csharpHelper -ReferencedAssemblies @(
    "netstandard",
    "System.Runtime",
    "System.Collections",
    "System.Linq",
    "System.Reflection.Metadata",
    "System.Collections.Immutable"
)

$van = [IlSymbolAligner+AsmIndex]::new($VanillaExePath)
$tml = [IlSymbolAligner+AsmIndex]::new($TmlExePath)

try {
    $typeMap = [IlSymbolAligner]::BuildTypeMap($van, $tml)

    $srcRoot = Join-Path $WorkspaceDir "src\TABCoopMod"
    $obfFile = Join-Path $srcRoot "Core\ObfuscatedSymbols.cs"
    $obfLines = [System.IO.File]::ReadAllLines($obfFile)

    Write-Output "=== ObfuscatedSymbols.cs Entries ==="
    foreach ($ln in $obfLines) {
        if ($ln -match 'public\s+(?:const|static)\s+string\s+(\w+)\s*=\s*"(#=[^"]+)"') {
            $constName = $Matches[1]
            $sym = $Matches[2]
            if ($typeMap.ContainsKey($sym)) {
                Write-Output ("{0,-48} = {1}  ==> TYPE {2}" -f $constName, $sym, $typeMap[$sym])
            } else {
                $res = [IlSymbolAligner]::ResolveMemberDetailed($van, $tml, $typeMap, $sym)
                Write-Output ("{0,-48} = {1}  ==> {2}" -f $constName, $sym, $res)
            }
        }
    }

    Write-Output ""
    Write-Output "=== Extra Inline #= Symbols Outside ObfuscatedSymbols.cs ==="
    $knownInObfFile = [System.Collections.Generic.HashSet[string]]::new()
    foreach ($ln in $obfLines) {
        if ($ln -match '"(#=[^"]+)"') { [void]$knownInObfFile.Add($Matches[1]) }
    }

    $extraSyms = [System.Collections.Generic.HashSet[string]]::new()
    Get-ChildItem $srcRoot -Filter "*.cs" -Recurse | Where-Object { $_.Name -ne "ObfuscatedSymbols.cs" } | ForEach-Object {
        foreach ($ln in [System.IO.File]::ReadAllLines($_.FullName)) {
            if ($ln.TrimStart().StartsWith("//")) { continue }
            foreach ($m in [regex]::Matches($ln, '"(#=[^"]+)"')) {
                $s = $m.Groups[1].Value
                if (-not $knownInObfFile.Contains($s)) { [void]$extraSyms.Add($s) }
            }
        }
    }

    foreach ($sym in ($extraSyms | Sort-Object)) {
        if ($typeMap.ContainsKey($sym)) {
            Write-Output ("EXTRA {0,-38} ==> TYPE {1}" -f $sym, $typeMap[$sym])
        } else {
            $res = [IlSymbolAligner]::ResolveMemberDetailed($van, $tml, $typeMap, $sym)
            Write-Output ("EXTRA {0,-38} ==> {1}" -f $sym, $res)
        }
    }
}
finally {
    $van.Dispose()
    $tml.Dispose()
}
