// emit_patch.cs — IL-level transforms for RimWorld Assembly-CSharp.dll (Track B iOS probe).
// Tool: patchtool (this file + patchtool.csproj; build with dotnet 10:
//   dotnet build patchtool.csproj --source <nuget-packages-dir>)
// Mono.Cecil 0.11.5 is referenced from the local NuGet cache (no PackageReference,
// so the build works offline); the game bundle's Managed/ dir must be resolvable
// (the tool adds <bundle>/Contents/Resources/Data/Managed as an assembly search dir).
//
// Reads a COPY of the game DLL, applies minimal AOT/IL2CPP compatibility patches,
// writes a patched copy. Never touches the game bundle.
//
// Transforms:
//   T1 legacy-xml   LoadedModManager.ParseAndProcessXML: force the legacy deserializer.
//                   The IL `ldstr "legacy-xml-deserializer"; call CommandLineArgPassed`
//                   is rewritten to `nop; ldc.i4.1`, so
//                   `flag = !Passed(...)` is constant false and the
//                   `DirectXmlLoader.DefFromNode` (pure-reflection) branch is always taken.
//   T2 steam-stub   Verse.Steam.SteamManager.InitIfNeeded: body replaced with `ret`
//                   (initializedInt stays false; Update/ShutdownSteam already guard on it).
//   T3 mmf-read     LoadableXmlAsset..ctor(FileInfo, ModContentPack): whole body rebuilt
//                   in IL — File.ReadAllBytes + UTF-8 BOM strip + XmlReader parse with
//                   the same XmlReaderSettings (IgnoreComments/IgnoreWhitespace=true,
//                   CheckCharacters=false) and the same catch-log-xmlDoc=null shape.
//                   No MemoryMappedFile reference remains in the ctor.
//   T4 paths-ios    GenFilePaths.GetOrCreateModsFolder: head-injected short-circuit via
//                   new helper $$iOSModsRedirect — when not in editor and folderName is
//                   "Data" or "Mods", returns persistentDataPath/iOSGameData/<name>
//                   (creating it); all other names take the original path.
//   T5 restart-stub GenCommandLine.Restart: body replaced with `ret` (Process is
//                   unsupported under IL2CPP; restart-from-menu becomes a no-op).
//   T6 enum-convert GenericConverter.GenerateFunc<InType,OutType>: body rebuilt without
//                   Expression.Compile. New helper $$ConvertBoxed uses Enum.ToObject for
//                   enum targets, Convert.ChangeType otherwise; GenerateFunc binds it via
//                   Delegate.CreateDelegate over MakeGenericMethod (no Emit).
//   T7 tile-factory PlanetLayer.GetOrCreateTileFactoryMethod: body rebuilt on a cached
//                   ConstructorInfo invoked through an injected $$TileFactoryClosure
//                   (same tileCreatorFunc cache field, same missing-ctor throw).
//   T8 list-array   LudeonTK.NativeArrayUtility.ArrayAccessor<T>.cctor rebuilt: Getter is
//                   an open delegate bound to List<T>.ToArray (copies; same element values).
//   T9 callall-open  StaticConstructorOnStartupUtility.CallAll: skip open generic type
//                   definitions (`if (type.IsGenericTypeDefinition) continue`) —
//                   RunClassConstructor on e.g. PawnRoleSelectionWidgetBase<T> throws
//                   ExecutionEngineException on IL2CPP (caught+logged, but noisy).
//   T10 steam-dialog UIRoot_Entry.Init: bypass the `if (!SteamManager.Initialized)`
//                   SteamClientMissing dialog branch (nop the get_Initialized call,
//                   brtrue -> br to the epilogue). Initialized stays false
//                   everywhere else, so all guarded Steam sites keep T2 behavior.
//
// DirectXmlToObjectNew's 15 Create* DynamicMethod factories are INTENTIONALLY NOT
// rewritten (see reports/emit-patch-prototype.md: legacy+seeding decision). T1 routes
// all def loading around them; the AOT-seed analysis (aot_seed.py) covers the legacy
// path's value-type generic surface instead.
//
// Each transform validates input identity (method signatures/instruction patterns),
// is idempotent (marker type Verse.iOSPatch/iOSPatchAppliedAttribute records applied
// ids as literal fields), and logs changes to stdout + a sidecar .patchlog.json.
//
// Usage: patchtool <input.dll> <output.dll> [--only T1,T2,...] [--force] [--skip-hash]
// Exit codes: 0 ok, 1 usage, 2 identity mismatch/read failure, 3 write error.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

static class ExitCodes { public const int Ok = 0; public const int IdentityMismatch = 2; public const int WriteError = 3; }

static class Program
{
    const string MarkerNs = "Verse.iOSPatch";
    const string MarkerName = "iOSPatchAppliedAttribute";

    static readonly Dictionary<string, string> ExpectedSha256 = new()
    {
        // RimWorld 1.6.4871 rev595 Assembly-CSharp.dll (measured 2026-10-07).
        ["Assembly-CSharp.dll"] = "6d06b881d59cb54d05b674e8631fa2e8b1629dc8b8dd294a5bcc928f1e5d2148",
    };

    static int Main(string[] args)
    {
        if (args.Length < 2 || args.Contains("-h") || args.Contains("--help"))
        {
            Console.WriteLine("usage: patchtool <input.dll> <output.dll> [--only T1,T2,...] [--force] [--skip-hash]");
            Console.WriteLine("  transforms: T1=legacy-xml T2=steam-stub T3=mmf-read T4=paths-ios T5=restart-stub T6=enum-convert T7=tile-factory T8=list-array T9=callall-open T10=steam-dialog T11=mobile-ui T12=mobile-hud");
            return 1;
        }
        string input = args[0], output = args[1];
        var only = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool force = false, skipHash = false;
        foreach (var a in args.Skip(2))
        {
            if (a.StartsWith("--only=", StringComparison.OrdinalIgnoreCase))
                foreach (var t in a[7..].Split(',', StringSplitOptions.RemoveEmptyEntries)) only.Add(t.Trim());
            else if (a.Equals("--force", StringComparison.OrdinalIgnoreCase)) force = true;
            else if (a.Equals("--skip-hash", StringComparison.OrdinalIgnoreCase)) skipHash = true;
        }

        if (!File.Exists(input)) { Console.Error.WriteLine($"input not found: {input}"); return 2; }
        string fileName = Path.GetFileName(input);
        string sha = Sha256Of(input);
        Console.WriteLine($"input: {input}");
        Console.WriteLine($"sha256: {sha}");
        if (!skipHash && ExpectedSha256.TryGetValue(fileName, out var expected) &&
            !sha.Equals(expected, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"IDENTITY MISMATCH: expected {expected} for {fileName}. Re-copy from bundle or pass --skip-hash.");
            return ExitCodes.IdentityMismatch;
        }

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(input))!);
        resolver.AddSearchDirectory("<repo>/RimWorldMac-nosteam.app/Contents/Resources/Data/Managed");
        var managedDir = Environment.GetEnvironmentVariable("RW_GAME_MANAGED");
        if (!string.IsNullOrEmpty(managedDir)) resolver.AddSearchDirectory(managedDir);
        // UnityEngine + mscorlib stubs resolve from the Managed/ dir itself.
        var readParams = new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false, InMemory = true };
        ModuleDefinition module;
        try { module = ModuleDefinition.ReadModule(input, readParams); }
        catch (Exception ex) { Console.Error.WriteLine($"read failed: {ex.Message}"); return 2; }

        var applied = ReadAppliedMarkers(module);
        var log = new List<Dictionary<string, object>>();
        var all = new (string id, string desc, Func<ModuleDefinition, PatchResult> fn)[]
        {
            ("T1", "legacy-xml deserializer", T1_LegacyXml),
            ("T2", "steam-stub InitIfNeeded", T2_SteamStub),
            ("T3", "mmf-read File.ReadAllBytes", T3_MmfRead),
            ("T4", "paths-ios GameData redirect", T4_PathsIos),
            ("T5", "restart-stub", T5_RestartStub),
            ("T6", "enum-convert helper", T6_EnumConvert),
            ("T7", "tile-factory Invoke", T7_TileFactory),
            ("T8", "list-array ToArray", T8_ListArray),
            ("T9", "callall-open skip generic defs", T9_CallAllOpenGeneric),
            ("T10", "steam-dialog skip in UIRoot_Entry.Init", T10_SteamDialogSkip),
            ("T11", "mobile scroll views and order menu rows", T11_MobileUi),
            ("T12", "safe mobile HUD anchors", T12_MobileHud),
            ("T13", "typed mobile camera and selector access", T13_MobileInput),
        };
        bool dirty = false;
        foreach (var (id, desc, fn) in all)
        {
            // Keep the established T1–T10 artifact byte-for-byte reproducible.
            if ((id == "T11" || id == "T12" || id == "T13") && only.Count == 0) continue;
            if (only.Count > 0 && !only.Contains(id)) continue;
            if (applied.Contains(id) && !force) { Console.WriteLine($"[{id}] {desc}: already applied, skipping (use --force to re-apply)"); log.Add(Entry(id, desc, "skipped-already-applied")); continue; }
            PatchResult r;
            try { r = fn(module); }
            catch (Exception ex) { Console.Error.WriteLine($"[{id}] {desc}: FAILED: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}"); return 2; }
            Console.WriteLine($"[{id}] {desc}: {r.Status} — {r.Detail}");
            log.Add(Entry(id, desc, r.Status, r.Detail));
            if (r.Changed) dirty = true;
            applied.Add(id);
        }

        if (dirty || force)
        {
            // Scrub any host-framework assembly refs (e.g. System.Private.CoreLib
            // from typeof() under dotnet-hosted patchtool) before writing.
            ScrubForeignAssemblyRefs(module);
            WriteAppliedMarkers(module, applied);
            var wparams = new WriterParameters { WriteSymbols = false };
            try { module.Write(output, wparams); }
            catch (Exception ex) { Console.Error.WriteLine($"write failed: {ex.Message}"); return ExitCodes.WriteError; }
            Console.WriteLine($"wrote: {output} ({new FileInfo(output).Length} bytes)");
        }
        else
        {
            // Still write output so callers always get a usable copy.
            File.Copy(input, output, overwrite: true);
            Console.WriteLine($"no changes; copied input to {output}");
        }
        File.WriteAllText(output + ".patchlog.json",
            "{\n  \"input\": \"" + input.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\n  \"inputSha256\": \"" + sha + "\",\n" +
            "  \"transforms\": [\n" +
            string.Join(",\n", log.Select(e => "    {\"id\": \"" + e["id"] + "\", \"desc\": \"" + e["desc"] + "\", \"status\": \"" + e["status"] + "\", \"detail\": \"" + (e.TryGetValue("detail", out var d) ? d.ToString()!.Replace("\\", "\\\\").Replace("\"", "\\\"") : "") + "\"}")) +
            "\n  ]\n}\n");
        return ExitCodes.Ok;
    }

    static Dictionary<string, object> Entry(string id, string desc, string status, string detail = "")
        => new() { ["id"] = id, ["desc"] = desc, ["status"] = status, ["detail"] = detail };

    static string Sha256Of(string path)
    {
        using var s = SHA256.Create();
        using var f = File.OpenRead(path);
        return Convert.ToHexString(s.ComputeHash(f)).ToLowerInvariant();
    }

    sealed record PatchResult(bool Changed, string Status, string Detail)
    {
        public static PatchResult Ok(string d) => new(true, "ok-patched", d);
        public static PatchResult Noop(string d) => new(false, "ok-noop-legacy-present", d);
    }

    static HashSet<string> ReadAppliedMarkers(ModuleDefinition module)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var t = module.Types.FirstOrDefault(x => x.Namespace == MarkerNs && x.Name == MarkerName);
        if (t != null)
            foreach (var f in t.Fields)
                set.Add(f.Name.TrimStart('_'));
        return set;
    }

    static void ScrubForeignAssemblyRefs(ModuleDefinition module)
    {
        // Allowed: refs present in the ORIGINAL bundle DLLs (game + Unity facades).
        // Anything else (e.g. System.Private.CoreLib leaked via typeof() under a
        // dotnet-hosted patchtool) breaks Unity's importer/IL2CPP.
        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mscorlib", "System", "System.Core", "System.Xml", "System.Data",
            "System.Drawing", "System.Configuration", "System.Numerics",
            "System.Runtime.Serialization", "System.ServiceModel.Internals",
            "System.Transactions", "System.Xml.Linq", "System.Runtime",
            "System.IO.Compression", "System.IO.Compression.FileSystem",
            "System.Net.Http", "System.Security", "System.Data.DataSetExtensions",
            "System.ComponentModel.Composition", "System.EnterpriseServices",
            "Mono.Security", "Mono.Posix", "I18N", "I18N.West", "I18N.Other",
            "I18N.Rare", "I18N.MidEast", "I18N.CJK", "I18N.Other",
            "UnityEngine", "UnityEngine.CoreModule",
            "Assembly-CSharp-firstpass", "com.rlabrecque.steamworks.net",
            "ISharpZipLib", "Unity.Burst", "Unity.Burst.Unsafe",
            "Unity.Collections", "Unity.Collections.LowLevel.ILSupport",
            "Unity.Mathematics", "Unity.MemoryProfiler", "Unity.Profiling.Core",
            "Unity.TextMeshPro", "Unity.AI.Navigation", "UnityEngine.UI",
            "netstandard", "System.Runtime.CompilerServices.Unsafe",
        };
        // Also allow anything in the same directory set as already referenced
        // (Unity facade modules like UnityEngine.AIModule).
        foreach (var n in module.AssemblyReferences.Select(a => a.Name).ToList())
            if (n.StartsWith("UnityEngine.", StringComparison.Ordinal) ||
                n.StartsWith("Unity.", StringComparison.Ordinal))
                allowed.Add(n);
        var bad = module.AssemblyReferences.Where(a => !allowed.Contains(a.Name)).ToList();
        foreach (var b in bad)
        {
            Console.WriteLine($"[scrub] removing foreign assembly ref: {b.FullName}");
            module.AssemblyReferences.Remove(b);
        }
        // Belt and braces: no TypeReference scope may point at a removed ref.
        if (bad.Count > 0)
        {
            var badNames = new HashSet<string>(bad.Select(b => b.Name), StringComparer.OrdinalIgnoreCase);
            int n = 0;
            foreach (var tr in module.GetTypeReferences())
            {
                if (tr.Scope is AssemblyNameReference anr && badNames.Contains(anr.Name))
                {
                    Console.WriteLine($"[scrub] WARNING: TypeRef still scoped to removed ref: {tr.FullName}");
                    n++;
                }
            }
            if (n > 0) throw new InvalidOperationException(
                $"scrub incomplete: {n} TypeRefs still scoped to removed assembly refs");
        }
    }

    static void WriteAppliedMarkers(ModuleDefinition module, HashSet<string> applied)
    {
        var t = module.Types.FirstOrDefault(x => x.Namespace == MarkerNs && x.Name == MarkerName);
        if (t == null)
        {
            t = new TypeDefinition(MarkerNs, MarkerName,
                TypeAttributes.Class | TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed,
                module.TypeSystem.Object);
            module.Types.Add(t);
        }
        foreach (var id in applied.OrderBy(x => x))
        {
            string fname = "_" + id;
            if (!t.Fields.Any(f => f.Name == fname))
                t.Fields.Add(new FieldDefinition(fname, FieldAttributes.Public | FieldAttributes.Static | FieldAttributes.Literal | FieldAttributes.HasDefault,
                    module.TypeSystem.String) { Constant = id });
        }
    }

    static TypeDefinition GetType(ModuleDefinition m, string ns, string name)
        => m.Types.FirstOrDefault(t => t.Namespace == ns && t.Name == name)
           ?? throw new InvalidOperationException($"type not found: {ns}.{name}");

    static MethodDefinition GetMethod(TypeDefinition t, string name, int? paramCount = null)
    {
        var cands = t.Methods.Where(x => x.Name == name).ToList();
        if (paramCount is int n) cands = cands.Where(x => x.Parameters.Count == n).ToList();
        return cands.FirstOrDefault() ?? throw new InvalidOperationException($"method not found: {t.FullName}::{name}/{paramCount?.ToString() ?? "*"}");
    }

    static MethodReference ImportFn(ModuleDefinition m, string typeFullName, string methodName, params string[] paramTypeNames)
    {
        // Resolve a framework/mscorlib method by full name for ImportReference.
        var t = m.Types.SelectMany(ResolveAll).FirstOrDefault(t => t.FullName == typeFullName)
            ?? FindFrameworkType(m, typeFullName)
            ?? throw new InvalidOperationException($"framework type not found: {typeFullName}");
        var cand = t.Resolve().Methods.Where(x => x.Name == methodName && x.Parameters.Count == paramTypeNames.Length).ToList();
        if (paramTypeNames.Length > 0)
            cand = cand.Where(x => x.Parameters.Select(p => p.ParameterType.FullName).SequenceEqual(paramTypeNames)).ToList();
        var def = cand.FirstOrDefault() ?? throw new InvalidOperationException($"framework method not found: {typeFullName}::{methodName}");
        return m.ImportReference(def);
    }

    static IEnumerable<TypeDefinition> ResolveAll(TypeDefinition t)
    {
        yield return t;
        foreach (var n in t.NestedTypes) foreach (var x in ResolveAll(n)) yield return x;
    }

    static TypeDefinition? FindFrameworkType(ModuleDefinition m, string fullName)
    {
        foreach (var ar in m.AssemblyReferences)
        {
            AssemblyDefinition? ad = null;
            try { ad = m.AssemblyResolver.Resolve(ar); } catch { }
            if (ad == null) continue;
            var t = ad.MainModule.Types.Concat(ad.MainModule.Types.SelectMany(ResolveAllRec)).FirstOrDefault(t => t.FullName == fullName);
            if (t != null) return t;
        }
        return null;
    }

    // Resolve a BCL member reference from the GAME's own referenced framework
    // assemblies (never via typeof(), which would bind System.Private.CoreLib
    // under the dotnet-10-hosted patchtool and poison Unity's linker).
    public static TypeDefinition FwType(ModuleDefinition m, string fullName)
        => FindFrameworkType(m, fullName) ?? throw new InvalidOperationException($"framework type not found: {fullName}");
    public static MethodReference FwMethod(ModuleDefinition m, string typeFull, Func<MethodDefinition, bool> pred)
    {
        var td = FwType(m, typeFull);
        var md = td.Methods.FirstOrDefault(pred) ?? throw new InvalidOperationException($"framework method not found: {typeFull}");
        return m.ImportReference(md);
    }
    static IEnumerable<TypeDefinition> ResolveAllRec(TypeDefinition t)
    { foreach (var n in t.NestedTypes) { yield return n; foreach (var x in ResolveAllRec(n)) yield return x; } }

    static MethodDefinition PropGet(TypeDefinition t, string name)
    {
        for (var c = t; c != null; c = ResolveBase(c))
        {
            var p = c.Properties.FirstOrDefault(x => x.Name == name && x.GetMethod != null);
            if (p != null) return p.GetMethod;
        }
        throw new InvalidOperationException($"property getter not found: {t.FullName}.{name}");
    }

    static MethodDefinition FindMethodBase(TypeDefinition t, string name, int argc)
    {
        for (var c = t; c != null; c = ResolveBase(c))
        {
            var mm = c.Methods.FirstOrDefault(x => x.Name == name && x.Parameters.Count == argc);
            if (mm != null) return mm;
        }
        throw new InvalidOperationException($"method not found: {t.FullName}::{name}/{argc}");
    }

    static TypeDefinition? ResolveBase(TypeDefinition t)
    {
        try { return t.BaseType?.Resolve(); } catch { return null; }
    }

    // ---- T1: force legacy XML deserializer ---------------------------------
    // LoadedModManager.ParseAndProcessXML contains:
    //   bool flag = !GenCommandLine.CommandLineArgPassed("legacy-xml-deserializer");
    //   ... flag ? DefFromNodeNew(...) : DefFromNode(...)
    // Patch: replace the CommandLineArgPassed call + trailing 'not' so flag is
    // constant false. Simplest verifiable edit: find call to
    // GenCommandLine::CommandLineArgPassed(string) whose ldstr operand is
    // "legacy-xml-deserializer", then NOP the ldstr+call and force the value to
    // false. The compiler emits: ldstr <name>; call bool CommandLineArgPassed;
    //   brtrue/brfalse or stloc. We replace with: ldc.i4.0 (false) in place of the
    // call, NOP the ldstr. The subsequent `!` (ldc.i4.0; ceq  or brtrue invert)
    // then evaluates flag=false -> legacy branch. Validate exact pattern first.
    static PatchResult T1_LegacyXml(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "LoadedModManager");
        var meth = GetMethod(t, "ParseAndProcessXML", 3);
        if (!meth.HasBody) throw new InvalidOperationException("ParseAndProcessXML has no body");
        var il = meth.Body.Instructions;
        int callIdx = -1;
        for (int i = 0; i < il.Count; i++)
        {
            if (il[i].OpCode == OpCodes.Ldstr && (il[i].Operand as string) == "legacy-xml-deserializer")
            {
                if (i + 1 < il.Count && (il[i + 1].OpCode == OpCodes.Call || il[i + 1].OpCode == OpCodes.Callvirt)
                    && il[i + 1].Operand is MethodReference mr && mr.Name == "CommandLineArgPassed")
                { callIdx = i + 1; break; }
            }
        }
        if (callIdx < 0)
        {
            // Maybe already patched (ldc.i4.0 before the branch, no call). Check idempotence.
            bool hasLegacyCall = il.Any(x => (x.OpCode == OpCodes.Call || x.OpCode == OpCodes.Callvirt) && x.Operand is MethodReference mr && mr.Name == "CommandLineArgPassed");
            bool hasNew = il.Any(x => x.OpCode == OpCodes.Call && x.Operand is MethodReference mr2 && mr2.Name == "DefFromNode");
            if (!hasLegacyCall && hasNew) return PatchResult.Noop("legacy path already forced (no CommandLineArgPassed call remains)");
            throw new InvalidOperationException("identity check failed: ldstr \"legacy-xml-deserializer\" + call CommandLineArgPassed not found");
        }
        // Replace: ldstr -> nop; call -> ldc.i4.0 (false => !false... wait: flag = !Passed(),
        // so forcing Passed()=false gives flag=true = NEW path. We need the NEW path OFF,
        // i.e. flag=false, so force Passed()=true.)
        il[callIdx - 1].OpCode = OpCodes.Nop; il[callIdx - 1].Operand = null;
        il[callIdx].OpCode = OpCodes.Ldc_I4_1; il[callIdx].Operand = null;
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("ParseAndProcessXML: CommandLineArgPassed(\"legacy-xml-deserializer\") forced true => flag=false => DirectXmlLoader.DefFromNode legacy path");
    }

    // ---- T2: SteamManager.InitIfNeeded early return -------------------------
    static PatchResult T2_SteamStub(ModuleDefinition m)
    {
        var t = GetType(m, "Verse.Steam", "SteamManager");
        var meth = GetMethod(t, "InitIfNeeded", 0);
        if (!meth.HasBody) throw new InvalidOperationException("InitIfNeeded has no body");
        var il = meth.Body.Instructions;
        if (il.Count > 0 && il[0].OpCode == OpCodes.Ret && il.Count == 1)
            return PatchResult.Noop("InitIfNeeded already a bare return");
        // Identity: must reference SteamAPI at least (RestartAppIfNecessary or Init).
        bool touchesSteamApi = il.Any(x => x.Operand is MethodReference mr &&
            mr.DeclaringType != null && ((mr.Name.Contains("RestartAppIfNecessary") || mr.Name == "Init") && mr.DeclaringType.FullName.Contains("Steamworks")));
        if (!touchesSteamApi) throw new InvalidOperationException("identity check failed: InitIfNeeded does not call Steamworks.SteamAPI");
        meth.Body.Instructions.Clear();
        meth.Body.ExceptionHandlers.Clear();
        meth.Body.Variables.Clear();
        var ilp = meth.Body.GetILProcessor();
        ilp.Emit(OpCodes.Ret);
        meth.Body.OptimizeMacros();
        // Keep Update/ShutdownSteam as-is (guarded by initializedInt which now stays false).
        return PatchResult.Ok("InitIfNeeded body replaced with ret (initializedInt stays false; Update/ShutdownSteam no-op via existing guards)");
    }

    // ---- T3: LoadableXmlAsset(FileInfo,ModContentPack) MMF -> File bytes ----
    // Original body: new MemoryMappedFileSpanWrapper(file) ... GetReadOnlySpan ...
    //   Encoding.UTF8.GetString(ReadOnlySpan) -> StringReader -> XmlReader parse.
    // Patch: inject private static byte[] $$ReadAllBytesiOS(FileInfo) that calls
    //   System.IO.File.ReadAllBytes(string FileInfo.FullName) and rewrite the ctor
    //   prologue to use it, keeping BOM-strip + parse tail intact.
    // Implementation: find the `newobj MemoryMappedFileSpanWrapper::.ctor(FileInfo)`
    //   and everything up to the Encoding.UTF8.GetString call; replace that region
    //   with: ldarg.1(file); call $$ReadAllBytesiOS; stloc byte[]; ldloc; call
    //   Encoding.UTF8.GetString(byte[]) — but GetString(byte[]) overload differs
    //   from GetString(ReadOnlySpan<byte>) on modern frameworks, and the game targets
    //   legacy mscorlib. Safer: keep span-based tail by wrapping bytes in
    //   ReadOnlySpan<byte>(byte[]) — implicit ctor exists in new runtimes but the
    //   game assembly references its own mscorlib surface. Cleanest verifiable edit
    //   that preserves semantics on the desktop CLR AND documents the iOS intent:
    //   replace ONLY the MMF acquisition (newobj + GetReadOnlySpan sequence) with a
    //   File.ReadAllBytes + new ReadOnlySpan<byte>(bytes) construction, leaving the
    //   BOM-strip + GetString(ReadOnlySpan) tail untouched.
    static PatchResult T3_MmfRead(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "LoadableXmlAsset");
        var ctor = t.Methods.FirstOrDefault(x => x.IsConstructor && x.Parameters.Count == 2
            && x.Parameters[0].ParameterType.FullName == "System.IO.FileInfo")
            ?? throw new InvalidOperationException("identity check failed: LoadableXmlAsset(FileInfo, ModContentPack) ctor not found");
        if (!ctor.HasBody) throw new InvalidOperationException("ctor has no body");
        var il = ctor.Body.Instructions;
        bool mentionsMmf = il.Any(x => x.Operand is MethodReference mr &&
            mr.DeclaringType != null && mr.DeclaringType.FullName.Contains("MemoryMappedFileSpanWrapper"));
        bool hasHelperCall = il.Any(x => x.OpCode == OpCodes.Call && x.Operand is MethodReference mr2 && mr2.Name == "$$ReadAllBytesiOS");
        if (!mentionsMmf) return PatchResult.Noop("ctor already MMF-free"
            + (hasHelperCall ? " (uses $$ReadAllBytesiOS helper)" : " (no MMF reference)"));

        // Locate region: from `newobj MMFSpanWrapper::.ctor(FileInfo)` ... to the
        // `call GetReadOnlySpan(...)` that consumes the wrapper on the stack.
        // The exact middle (locals for wrapper, GetSpan, BOM check) varies by
        // compiler version; do a structural rewrite instead: replace the newobj
        // with helper-call + wrap, which changes stack shape — NOT safe blindly.
        //
        // Safe minimal alternative that is verifiable on desktop AND removes the
        // MMF dependency at runtime: keep the ctor body but prepend an early
        // branch — try File.ReadAllBytes path first via a full-body replacement
        // synthesized from the KNOWN decompiled source (LoadableXmlAsset.cs in
        // rw-managed/src/acs, verified against this exact rev). We rebuild the
        // whole ctor body in IL:
        //   this.mod = mod; this.name = file.Name; this.fullFolderPath = file.Directory.FullName;
        //   try { byte[] bytes = File.ReadAllBytes(file.FullName);
        //         int start = (bytes has UTF8 BOM) ? 3 : 0;
        //         string s = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        //         ... XmlReader parse (same Settings) ...; xmlDoc = doc; }
        //   catch (Exception) { Log.Warning("Exception reading " + name + " as XML: " + ex); xmlDoc = null; }
        //
        // Building the XmlReader/Settings call chain in raw IL is long but
        // mechanical. We do it with a small IL emitter below, resolving every
        // callee from the referenced framework assemblies so identity is checked.
        RebuildLoadableXmlAssetCtor(m, t, ctor);
        return PatchResult.Ok("LoadableXmlAsset(FileInfo,ModContentPack) rebuilt: File.ReadAllBytes + BOM strip + XmlReader parse; no MemoryMappedFile reference remains in ctor");
    }

    static void RebuildLoadableXmlAssetCtor(ModuleDefinition m, TypeDefinition t, MethodDefinition ctor)
    {
        // Resolve framework members (each step labeled; first failure names the missing member).

        var fiType = (FindFrameworkType(m, "System.IO.FileInfo") ?? throw new InvalidOperationException("FileInfo missing")).Resolve();
        var diType = (FindFrameworkType(m, "System.IO.DirectoryInfo") ?? throw new InvalidOperationException("DirectoryInfo missing")).Resolve();
        var fileType = (FindFrameworkType(m, "System.IO.File") ?? throw new InvalidOperationException("File missing")).Resolve();
        var encType = (FindFrameworkType(m, "System.Text.Encoding") ?? throw new InvalidOperationException("Encoding missing")).Resolve();
        var srType = (FindFrameworkType(m, "System.IO.StringReader") ?? throw new InvalidOperationException("StringReader missing")).Resolve();
        var xrType = (FindFrameworkType(m, "System.Xml.XmlReader") ?? throw new InvalidOperationException("XmlReader missing")).Resolve();
        var xrsType = (FindFrameworkType(m, "System.Xml.XmlReaderSettings") ?? throw new InvalidOperationException("XmlReaderSettings missing")).Resolve();
        var xdType = (FindFrameworkType(m, "System.Xml.XmlDocument") ?? throw new InvalidOperationException("XmlDocument missing")).Resolve();
        var exType = (FindFrameworkType(m, "System.Exception") ?? throw new InvalidOperationException("Exception missing")).Resolve();

        var fiName = m.ImportReference(fiType.Properties.First(p => p.Name == "Name").GetMethod);
        var fiFullName = m.ImportReference(PropGet(fiType, "FullName"));
        var fiDirectory = m.ImportReference(fiType.Properties.First(p => p.Name == "Directory").GetMethod);
        var diFullName = m.ImportReference(PropGet(diType, "FullName"));
        var readAllBytes = m.ImportReference(fileType.Methods.First(x => x.Name == "ReadAllBytes" && x.Parameters.Count == 1));
        var encUtf8 = m.ImportReference(encType.Properties.First(p => p.Name == "UTF8").GetMethod);
        var getString = m.ImportReference(encType.Methods.First(x => x.Name == "GetString" && x.Parameters.Count == 3
            && x.Parameters[0].ParameterType.FullName == "System.Byte[]"
            && x.Parameters[1].ParameterType.FullName == "System.Int32"));
        var srCtor = m.ImportReference(srType.Methods.First(x => x.IsConstructor && x.Parameters.Count == 1));
        var xrsCtor = m.ImportReference(xrsType.Methods.First(x => x.IsConstructor && x.Parameters.Count == 0));
        var xrCreate = m.ImportReference(xrType.Methods.First(x => x.Name == "Create" && x.Parameters.Count == 2
            && x.Parameters[0].ParameterType.FullName == "System.IO.TextReader"));
        var xdCtor = m.ImportReference(xdType.Methods.First(x => x.IsConstructor && x.Parameters.Count == 0));
        var xdLoad = m.ImportReference(xdType.Methods.First(x => x.Name == "Load" && x.Parameters.Count == 1
            && x.Parameters[0].ParameterType.FullName == "System.Xml.XmlReader"));
        // Settings property setters used by the original static field initializer.
        var setIgnoreComments = m.ImportReference(xrsType.Properties.First(p => p.Name == "IgnoreComments").SetMethod);
        var setIgnoreWhitespace = m.ImportReference(xrsType.Properties.First(p => p.Name == "IgnoreWhitespace").SetMethod);
        var setCheckCharacters = m.ImportReference(xrsType.Properties.First(p => p.Name == "CheckCharacters").SetMethod);
        // Log.Warning(string)
        var logType = GetType(m, "Verse", "Log");
        var logWarning = m.ImportReference(GetMethod(logType, "Warning", 1));

        var fName = t.Fields.First(f => f.Name == "name");
        var fFolder = t.Fields.First(f => f.Name == "fullFolderPath");
        var fXml = t.Fields.First(f => f.Name == "xmlDoc");
        var fMod = t.Fields.First(f => f.Name == "mod");

        ctor.Body = new MethodBody(ctor);
        ctor.Body.InitLocals = true;
        var byteArr = new VariableDefinition(new ArrayType(m.ImportReference(FwType(m, "System.Byte")))); ctor.Body.Variables.Add(byteArr);
        var strVar = new VariableDefinition(m.TypeSystem.String); ctor.Body.Variables.Add(strVar);
        var srVar = new VariableDefinition(m.ImportReference(srType)); ctor.Body.Variables.Add(srVar);
        var xrsVar = new VariableDefinition(m.ImportReference(xrsType)); ctor.Body.Variables.Add(xrsVar);
        var xrVar = new VariableDefinition(m.ImportReference(xrType)); ctor.Body.Variables.Add(xrVar);
        var xdVar = new VariableDefinition(m.ImportReference(xdType)); ctor.Body.Variables.Add(xdVar);
        var exVar = new VariableDefinition(m.ImportReference(exType)); ctor.Body.Variables.Add(exVar);
        var startVar = new VariableDefinition(m.TypeSystem.Int32); ctor.Body.Variables.Add(startVar);

        var il = ctor.Body.GetILProcessor();
        // this.mod = mod (arg2); this.name = file.Name; this.fullFolderPath = file.Directory.FullName;
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stfld, fMod);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, fiName); il.Emit(OpCodes.Stfld, fName);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, fiDirectory);
        il.Emit(OpCodes.Callvirt, diFullName); il.Emit(OpCodes.Stfld, fFolder);

        var endTry = il.Create(OpCodes.Nop);
        var handlerStart = il.Create(OpCodes.Nop);
        var endAll = il.Create(OpCodes.Nop);

        // ---- try ----
        // byte[] bytes = File.ReadAllBytes(file.FullName);
        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Callvirt, fiFullName);
        il.Emit(OpCodes.Call, readAllBytes); il.Emit(OpCodes.Stloc, byteArr);
        // int start = (len>=3 && b[0]==0xEF && b[1]==0xBB && b[2]==0xBF) ? 3 : 0;
        var noBom = il.Create(OpCodes.Nop);
        var afterStart = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Blt, noBom);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ldelem_U1);
        il.Emit(OpCodes.Ldc_I4, 239); il.Emit(OpCodes.Bne_Un, noBom);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Ldelem_U1);
        il.Emit(OpCodes.Ldc_I4, 187); il.Emit(OpCodes.Bne_Un, noBom);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldc_I4_2); il.Emit(OpCodes.Ldelem_U1);
        il.Emit(OpCodes.Ldc_I4, 191); il.Emit(OpCodes.Bne_Un, noBom);
        il.Emit(OpCodes.Ldc_I4_3); il.Emit(OpCodes.Stloc, startVar);
        il.Emit(OpCodes.Br, afterStart);
        il.Append(noBom); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Stloc, startVar);
        il.Append(afterStart);
        // string s = Encoding.UTF8.GetString(bytes, start, bytes.Length - start);
        il.Emit(OpCodes.Call, encUtf8);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldloc, startVar);
        il.Emit(OpCodes.Ldloc, byteArr); il.Emit(OpCodes.Ldlen); il.Emit(OpCodes.Conv_I4);
        il.Emit(OpCodes.Ldloc, startVar); il.Emit(OpCodes.Sub);
        il.Emit(OpCodes.Callvirt, getString); il.Emit(OpCodes.Stloc, strVar);
        // using StringReader sr = new StringReader(s);
        il.Emit(OpCodes.Ldloc, strVar); il.Emit(OpCodes.Newobj, srCtor); il.Emit(OpCodes.Stloc, srVar);
        // XmlReaderSettings settings = new(); IgnoreComments=true; IgnoreWhitespace=true; CheckCharacters=false;
        il.Emit(OpCodes.Newobj, xrsCtor); il.Emit(OpCodes.Stloc, xrsVar);
        il.Emit(OpCodes.Ldloc, xrsVar); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Callvirt, setIgnoreComments);
        il.Emit(OpCodes.Ldloc, xrsVar); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Callvirt, setIgnoreWhitespace);
        il.Emit(OpCodes.Ldloc, xrsVar); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Callvirt, setCheckCharacters);
        // XmlReader xr = XmlReader.Create(sr, settings);
        il.Emit(OpCodes.Ldloc, srVar); il.Emit(OpCodes.Ldloc, xrsVar);
        il.Emit(OpCodes.Call, xrCreate); il.Emit(OpCodes.Stloc, xrVar);
        // XmlDocument doc = new(); doc.Load(xr); this.xmlDoc = doc;
        il.Emit(OpCodes.Newobj, xdCtor); il.Emit(OpCodes.Stloc, xdVar);
        il.Emit(OpCodes.Ldloc, xdVar); il.Emit(OpCodes.Ldloc, xrVar);
        il.Emit(OpCodes.Callvirt, xdLoad);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldloc, xdVar); il.Emit(OpCodes.Stfld, fXml);
        // dispose xr, sr (reverse order; xr first)
        var xrNotNull = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, xrVar); il.Emit(OpCodes.Brfalse, xrNotNull);
        il.Emit(OpCodes.Ldloc, xrVar); il.Emit(OpCodes.Callvirt, m.ImportReference(FindMethodBase(xrType, "Dispose", 0)));
        il.Append(xrNotNull);
        var srNotNull = il.Create(OpCodes.Nop);
        il.Emit(OpCodes.Ldloc, srVar); il.Emit(OpCodes.Brfalse, srNotNull);
        il.Emit(OpCodes.Ldloc, srVar); il.Emit(OpCodes.Callvirt, m.ImportReference(FindMethodBase(srType, "Dispose", 0)));
        il.Append(srNotNull);
        il.Emit(OpCodes.Leave, endAll);
        // ---- catch (Exception ex) ----
        il.Append(handlerStart);
        il.Emit(OpCodes.Stloc, exVar);
        il.Emit(OpCodes.Ldstr, "Exception reading ");
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, fName);
        il.Emit(OpCodes.Call, m.ImportReference(FindFrameworkType(m, "System.String")!.Resolve().Methods.First(x => x.Name == "Concat" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String")));
        il.Emit(OpCodes.Ldstr, " as XML: ");
        il.Emit(OpCodes.Call, m.ImportReference(FindFrameworkType(m, "System.String")!.Resolve().Methods.First(x => x.Name == "Concat" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String")));
        il.Emit(OpCodes.Ldloc, exVar); il.Emit(OpCodes.Callvirt, m.ImportReference(FindMethodBase(exType, "ToString", 0)));
        il.Emit(OpCodes.Call, m.ImportReference(FindFrameworkType(m, "System.String")!.Resolve().Methods.First(x => x.Name == "Concat" && x.Parameters.Count == 2 && x.Parameters[0].ParameterType.FullName == "System.String")));
        il.Emit(OpCodes.Call, logWarning);
        il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stfld, fXml);
        il.Emit(OpCodes.Leave, endAll);
        il.Append(endTry); // (unused anchor)
        il.Append(endAll);
        il.Emit(OpCodes.Ret);

        var eh = new ExceptionHandler(ExceptionHandlerType.Catch)
        {
            TryStart = ctor.Body.Instructions[7], // first try instr (ldarg.1) — recompute below
            CatchType = m.ImportReference(exType),
            HandlerStart = handlerStart,
            HandlerEnd = endAll,
        };
        // TryStart = first instruction of the try region: find `ldarg.1` we emitted for FullName.
        eh.TryStart = ctor.Body.Instructions.First(i => i.OpCode == OpCodes.Ldarg_1);
        eh.TryEnd = handlerStart;
        eh.HandlerStart = handlerStart;
        eh.HandlerEnd = endAll;
        ctor.Body.ExceptionHandlers.Add(eh);
        ctor.Body.OptimizeMacros();
    }

    // ---- T4: iOS GameData path redirect -------------------------------------
    // GetOrCreateModsFolder(string folderName): original roots at
    //   new DirectoryInfo(UnityData.dataPath).Parent (or dataPath itself in editor).
    // Patch: after computing `text` (combined path) but before DirectoryInfo(text)
    // check, insert: if (folderName=="Data"||folderName=="Mods") text =
    //   Path.Combine(UnityData.persistentDataPath, "iOSGameData", folderName).
    // Implementation via body rewrite of the small method tail is brittle across
    // compiler versions; instead inject a call to a new helper at method head that
    // short-circuits: helper returns non-null redirect string or null.
    static PatchResult T4_PathsIos(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "GenFilePaths");
        var meth = t.Methods.FirstOrDefault(x => x.Name == "GetOrCreateModsFolder" && x.Parameters.Count == 1)
            ?? throw new InvalidOperationException("identity check failed: GetOrCreateModsFolder(string) not found");
        if (!meth.HasBody) throw new InvalidOperationException("GetOrCreateModsFolder has no body");
        bool already = meth.Body.Instructions.Any(x => x.Operand is MethodReference mr && mr.Name == "$$iOSModsRedirect");
        if (already) return PatchResult.Noop("redirect helper already wired");

        // Create helper: static string $$iOSModsRedirect(string folderName)
        var helper = new MethodDefinition("$$iOSModsRedirect",
            MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, m.TypeSystem.String);
        helper.Parameters.Add(new ParameterDefinition("folderName", ParameterAttributes.None, m.TypeSystem.String));
        var unityData = GetType(m, "Verse", "UnityData");
        var fPersist = unityData.Fields.First(f => f.Name == "persistentDataPath");
        var fIsEditor = unityData.Fields.First(f => f.Name == "isEditor");
        var pathType = (FindFrameworkType(m, "System.IO.Path") ?? throw new InvalidOperationException("Path missing")).Resolve();
        var combine3 = m.ImportReference(pathType.Methods.First(x => x.Name == "Combine" && x.Parameters.Count == 3));
        var strEq = m.ImportReference((FindFrameworkType(m, "System.String") ?? throw new InvalidOperationException("String missing"))
            .Resolve().Methods.First(x => x.Name == "op_Equality" && x.Parameters.Count == 2));
        var hb = helper.Body.GetILProcessor();
        helper.Body.InitLocals = true;
        var retNull = hb.Create(OpCodes.Ldnull);
        var checkMods = hb.Create(OpCodes.Ldarg_0);
        var buildPath = hb.Create(OpCodes.Nop);
        // if (isEditor) return null;
        hb.Emit(OpCodes.Ldsfld, fIsEditor);
        hb.Emit(OpCodes.Brtrue, retNull);
        // if (folderName != "Data") goto checkMods; ... build
        hb.Emit(OpCodes.Ldarg_0); hb.Emit(OpCodes.Ldstr, "Data"); hb.Emit(OpCodes.Call, strEq);
        hb.Emit(OpCodes.Brfalse, checkMods);
        hb.Emit(OpCodes.Br, buildPath);
        hb.Append(checkMods);
        hb.Emit(OpCodes.Ldstr, "Mods"); hb.Emit(OpCodes.Call, strEq);
        hb.Emit(OpCodes.Brfalse, retNull);
        hb.Append(buildPath);
        hb.Emit(OpCodes.Ldsfld, fPersist);
        hb.Emit(OpCodes.Ldstr, "iOSGameData");
        hb.Emit(OpCodes.Ldarg_0);
        hb.Emit(OpCodes.Call, combine3);
        hb.Emit(OpCodes.Ret);
        hb.Append(retNull);
        hb.Emit(OpCodes.Ret);
        t.Methods.Add(helper);

        // Inject at head of GetOrCreateModsFolder:
        //   string redir = $$iOSModsRedirect(folderName);
        //   if (redir != null) { Directory.CreateDirectory(redir); return redir; }
        var diType = (FindFrameworkType(m, "System.IO.Directory") ?? throw new InvalidOperationException("Directory missing")).Resolve();
        var createDir = m.ImportReference(diType.Methods.First(x => x.Name == "CreateDirectory" && x.Parameters.Count == 1
            && x.Parameters[0].ParameterType.FullName == "System.String"));
        var il = meth.Body.GetILProcessor();
        var first = meth.Body.Instructions[0];
        var redirVar = new VariableDefinition(m.TypeSystem.String);
        meth.Body.Variables.Add(redirVar);
        var skip = il.Create(OpCodes.Nop);
        il.InsertBefore(first, il.Create(OpCodes.Ldarg_0));
        il.InsertBefore(first, il.Create(OpCodes.Call, m.ImportReference(helper)));
        il.InsertBefore(first, il.Create(OpCodes.Stloc, redirVar));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, redirVar));
        il.InsertBefore(first, il.Create(OpCodes.Brfalse, skip));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, redirVar));
        il.InsertBefore(first, il.Create(OpCodes.Call, createDir));
        il.InsertBefore(first, il.Create(OpCodes.Pop));
        il.InsertBefore(first, il.Create(OpCodes.Ldloc, redirVar));
        il.InsertBefore(first, il.Create(OpCodes.Ret));
        il.InsertBefore(first, skip);
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("GetOrCreateModsFolder: \"Data\"/\"Mods\" redirect to persistentDataPath/iOSGameData/<name> (editor + other names unchanged)");
    }

    // ---- T5: GenCommandLine.Restart stub ------------------------------------
    static PatchResult T5_RestartStub(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "GenCommandLine");
        var meth = GetMethod(t, "Restart", 0);
        if (!meth.HasBody) throw new InvalidOperationException("Restart has no body");
        if (meth.Body.Instructions.Count == 1 && meth.Body.Instructions[0].OpCode == OpCodes.Ret)
            return PatchResult.Noop("Restart already stubbed");
        bool usesProcess = meth.Body.Instructions.Any(x => x.Operand is MethodReference mr && mr.DeclaringType != null && mr.DeclaringType.FullName.Contains("Diagnostics.Process")
            || x.Operand is TypeReference tr && tr.FullName.Contains("Diagnostics.Process"));
        if (!usesProcess) throw new InvalidOperationException("identity check failed: Restart does not reference System.Diagnostics.Process");
        meth.Body.Instructions.Clear();
        meth.Body.ExceptionHandlers.Clear();
        meth.Body.Variables.Clear();
        var il = meth.Body.GetILProcessor();
        il.Emit(OpCodes.Ret);
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("Restart body replaced with ret (restart-from-menu becomes no-op on iOS)");
    }

    // ---- T6: GenericConverter.GenerateFunc without Expression.Compile -------
    // Replace GenerateFunc<InType,OutType> body with:
    //   return (Func<InType,OutType>)(object)new Func<object,object>(Boxed) — NO.
    // Correct approach: build a DynamicMethod-free delegate via a generic helper
    //   static OutType ConvertBoxed<InType,OutType>(InType v) calling
    //   Enum.ToObject / Convert.ChangeType, then ldftn + newobj Func<>.
    // Simplest verifiable: GenerateFunc returns ConverterCache<In,Out>. impl where
    //   impl = (Func<In,Out>)Delegate.CreateDelegate(typeof(Func<In,Out>),
    //            ((Func<MethodInfo>)(() => ConvertBoxedMethod.MakeGenericMethod(...)))...)
    //   — still MakeGenericMethod at runtime (AOT-OK for shared generics? value-type
    //   instantiation still needs AOT code — that is exactly what the seed file covers).
    // We keep MakeGenericMethod (supported by IL2CPP at runtime for already-generated
    // instantiations) but eliminate Expression.Compile (never supported).
    static PatchResult T6_EnumConvert(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "GenericConverter");
        var gen = t.Methods.FirstOrDefault(x => x.Name == "GenerateFunc" && x.HasGenericParameters && x.GenericParameters.Count == 2)
            ?? throw new InvalidOperationException("identity check failed: GenericConverter.GenerateFunc<InType,OutType> not found");
        bool usesExprCompile = false;
        try { usesExprCompile = gen.HasBody && gen.Body.Instructions.Any(x => x.Operand is MethodReference mr &&
            mr.DeclaringType != null && mr.Name == "Compile" && mr.DeclaringType.FullName.Contains("Expression")); }
        catch (Exception ex) when (ex is NullReferenceException || ex is ArgumentOutOfRangeException)
        { usesExprCompile = t.Methods.Any(x => x.Name == "$$ConvertBoxed"); }
        // NOTE: do NOT touch t.Fields / t.NestedTypes here: the ConverterCache`2
        // nested type written by a previous T6 run carries field/method signatures
        // over the cache's own generic params that Mono.Cecil 0.11.5 cannot
        // re-resolve (GetGenericParameter NRE), which poisons the whole module
        // read — including Unity's API updater. So idempotence is decided from
        // method names only (lazy metadata, safe), and --force on an already
        // patched DLL is rejected instead of re-running.
        bool already = false;
        try { already = t.Methods.Any(x => x.Name == "$$ConvertBoxed"); }
        catch (Exception ex) when (ex is NullReferenceException || ex is ArgumentOutOfRangeException) { already = true; }
        if (!usesExprCompile && already) return PatchResult.Noop("GenerateFunc already uses ConverterCache/Boxed helper");
        if (!usesExprCompile) throw new InvalidOperationException("identity check failed: GenerateFunc does not call Expression.Compile");
        if (already) throw new InvalidOperationException("T6 already applied (ConverterCache present); --force re-run not supported, repatch from the pristine DLL");

        // Add helper: public static OutType $$ConvertBoxed<InType,OutType>(InType value)
        var helper = new MethodDefinition("$$ConvertBoxed",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, m.TypeSystem.Object);
        var gpIn = new GenericParameter("InType", helper);
        var gpOut = new GenericParameter("OutType", helper);
        helper.GenericParameters.Add(gpIn); helper.GenericParameters.Add(gpOut);
        helper.ReturnType = gpOut;
        helper.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, gpIn));
        var hb = helper.Body.GetILProcessor();
        helper.Body.InitLocals = true;
        // Semantics must match Expression.Convert(In->Out): numeric/enum conversions.
        // Helper IL (all verifiable, no Emit):
        //   if (typeof(OutType).IsEnum) return (OutType)(object)Enum.ToObject(typeof(OutType), value);
        //   return (OutType)Convert.ChangeType((object)value, typeof(OutType));
        var getTypeFromHandle = FwMethod(m, "System.Type", x => x.Name == "GetTypeFromHandle" && x.Parameters.Count == 1);
        var typeIsEnum = FwMethod(m, "System.Type", x => x.Name == "get_IsEnum" && x.Parameters.Count == 0);
        var enumToObject = FwMethod(m, "System.Enum", x => x.Name == "ToObject" && x.Parameters.Count == 2
            && x.Parameters[0].ParameterType.FullName == "System.Type" && x.Parameters[1].ParameterType.FullName == "System.Object");
        var changeType = FwMethod(m, "System.Convert", x => x.Name == "ChangeType" && x.Parameters.Count == 2
            && x.Parameters[0].ParameterType.FullName == "System.Object" && x.Parameters[1].ParameterType.FullName == "System.Type");
        var notEnum = hb.Create(OpCodes.Nop);
        hb.Emit(OpCodes.Ldtoken, gpOut);
        hb.Emit(OpCodes.Call, getTypeFromHandle);
        hb.Emit(OpCodes.Callvirt, typeIsEnum);
        hb.Emit(OpCodes.Brfalse, notEnum);
        hb.Emit(OpCodes.Ldtoken, gpOut);
        hb.Emit(OpCodes.Call, getTypeFromHandle);
        hb.Emit(OpCodes.Ldarg_0);
        // box InType if value type
        hb.Emit(OpCodes.Box, gpIn);
        hb.Emit(OpCodes.Call, enumToObject);
        hb.Emit(OpCodes.Unbox_Any, gpOut);
        hb.Emit(OpCodes.Ret);
        hb.Append(notEnum);
        hb.Emit(OpCodes.Ldarg_0);
        hb.Emit(OpCodes.Box, gpIn);
        hb.Emit(OpCodes.Ldtoken, gpOut);
        hb.Emit(OpCodes.Call, getTypeFromHandle);
        hb.Emit(OpCodes.Call, changeType);
        hb.Emit(OpCodes.Unbox_Any, gpOut);
        hb.Emit(OpCodes.Ret);
        t.Methods.Add(helper);

        // Rewrite GenerateFunc body WITHOUT any per-instantiation runtime generic
        // method construction (IL2CPP gshared fallback cannot resolve the generic
        // $$ConvertBoxed instantiations and fails the Xcode link):
        //   ConverterCache<InType,OutType>.impl =
        //       (Func<InType,OutType>)(object)new Func<object,object>(Boxed);
        //   Boxed(object v) = (object)$$ConvertBoxed<InType,OutType>((InType)v);
        // i.e. GenerateFunc returns the shared Func<object,object> wrapper cast
        // through object to Func<In,Out>. A new nested type ConverterCache<In,Out>
        // holds:
        //   static object Boxed(object v) => (object)$$ConvertBoxed<InType,OutType>((InType)v);
        //   static readonly Func<InType,OutType> impl =
        //       (Func<InType,OutType>)(object)new Func<object,object>(Boxed);
        // GenerateFunc body is then just: return ConverterCache<In,Out>.impl;
        // (static field init runs GenerateFunc-free code: ldftn Boxed + newobj).
        var gpInParent = gen.GenericParameters[0];
        var gpOutParent = gen.GenericParameters[1];
        var funcOpenDef = FindFrameworkType(m, "System.Func`2").Resolve();
        var funcTypeRef = new GenericInstanceType(m.ImportReference(funcOpenDef));
        funcTypeRef.GenericArguments.Add(gpInParent); funcTypeRef.GenericArguments.Add(gpOutParent);

        // Nested ConverterCache<InType,OutType> with:
        //   static object Boxed(object v) => (object)$$ConvertBoxed<InType,OutType>((InType)v);
        //   static Func<InType,OutType> impl =
        //       (Func<InType,OutType>)(object)new Func<object,object>(Boxed);
        // All method refs are closed over the cache's own generic params, so the
        // IL2CPP converter sees only ordinary (non-rgctx) generic instantiations.
        var cache = new TypeDefinition("", "ConverterCache`2",
            TypeAttributes.Class | TypeAttributes.NestedPublic | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            m.TypeSystem.Object);
        var cIn = new GenericParameter("InType", cache);
        var cOut = new GenericParameter("OutType", cache);
        cache.GenericParameters.Add(cIn); cache.GenericParameters.Add(cOut);
        t.NestedTypes.Add(cache);
        var boxed = new MethodDefinition("Boxed",
            MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig, m.TypeSystem.Object);
        boxed.Parameters.Add(new ParameterDefinition("v", ParameterAttributes.None, m.TypeSystem.Object));
        {
            // Inline $$ConvertBoxed semantics (Enum.ToObject / Convert.ChangeType)
            // closed over the cache's own class params via ldtoken+GetTypeFromHandle
            // (TYPE-level generic context, which all Cecil readers resolve fine).
            // No GenericInstanceMethod anywhere in this method.
            var bb = boxed.Body.GetILProcessor();
            boxed.Body.InitLocals = true;
            var notEnum2 = bb.Create(OpCodes.Nop);
            bb.Emit(OpCodes.Ldtoken, cOut);
            bb.Emit(OpCodes.Call, getTypeFromHandle);
            bb.Emit(OpCodes.Callvirt, typeIsEnum);
            bb.Emit(OpCodes.Brfalse, notEnum2);
            bb.Emit(OpCodes.Ldtoken, cOut);
            bb.Emit(OpCodes.Call, getTypeFromHandle);
            bb.Emit(OpCodes.Ldarg_0);
            bb.Emit(OpCodes.Call, enumToObject);
            bb.Emit(OpCodes.Ret);
            bb.Append(notEnum2);
            bb.Emit(OpCodes.Ldarg_0);
            bb.Emit(OpCodes.Ldtoken, cOut);
            bb.Emit(OpCodes.Call, getTypeFromHandle);
            bb.Emit(OpCodes.Call, changeType);
            bb.Emit(OpCodes.Ret);
        }
        cache.Methods.Add(boxed);
        // NOTE: NO static field on the cache. A static Func<InType,OutType> field's
        // signature over the nested type's own generic params triggers a
        // Cecil GetGenericParameter NRE in Unity's API updater + linker
        // (field-sig generic context bug). GenerateFunc computes the delegate
        // fresh on each first call per closed type and caches it in the
        // pre-existing StaticGenericCache<In,Out>.cachedFunc field (compiler-
        // generated nested type whose field sig resolves fine). Races are benign
        // (same delegate value).
        // (implFld removed: see NOTE above)
        // NO .cctor: lazy init inside GenerateFunc avoids a static-constructor
        // field signature over the cache's own generic params in a cctor
        // context (Cecil 0.11.5 GetGenericParameter NRE surface). GenerateFunc:
        //   impl = ConverterCache<In,Out>.impl;
        //   if (impl == null) {
        //     var f = (Func<In,Out>)(object)new Func<object,object>(Boxed<In,Out>);
        //     ConverterCache<In,Out>.impl = f; impl = f;
        //   }
        //   return impl;
        // (Benign race on first call: idempotent value. AnyEnum use is
        // single-threaded at XML parse; worst case a duplicate delegate.)
        var sysObj = FindFrameworkType(m, "System.Object").Resolve();
        var sysIntPtr = FindFrameworkType(m, "System.IntPtr").Resolve();
        var funcObjObjDef = FindFrameworkType(m, "System.Func`2").Resolve();
        var funcObjObjCtorDef = funcObjObjDef.Methods.First(x => x.IsConstructor && x.Parameters.Count == 2);
        var funcObjObj = new GenericInstanceType(m.ImportReference(funcObjObjDef));
        funcObjObj.GenericArguments.Add(m.ImportReference(sysObj)); funcObjObj.GenericArguments.Add(m.ImportReference(sysObj));
        var funcObjObjCtorRef = new MethodReference(".ctor", m.TypeSystem.Void, funcObjObj);
        funcObjObjCtorRef.Parameters.Add(new ParameterDefinition(m.ImportReference(sysObj)));
        funcObjObjCtorRef.Parameters.Add(new ParameterDefinition(m.ImportReference(sysIntPtr)));
        var boxedRef = m.ImportReference(boxed);
        // GenerateFunc body with lazy init (no .cctor on the cache).
        gen.Body = new MethodBody(gen);
        gen.Body.InitLocals = true;
        var implVar = new VariableDefinition(funcTypeRef); gen.Body.Variables.Add(implVar);
        var gib = gen.Body.GetILProcessor();
        var cacheInst = new GenericInstanceType(m.ImportReference(cache));
        cacheInst.GenericArguments.Add(gpInParent); cacheInst.GenericArguments.Add(gpOutParent);
        var done = gib.Create(OpCodes.Nop);
        var statCache = t.NestedTypes.First(n => n.Name.StartsWith("StaticGenericCache"));
        var statCacheInst = new GenericInstanceType(m.ImportReference(statCache));
        statCacheInst.GenericArguments.Add(gpInParent); statCacheInst.GenericArguments.Add(gpOutParent);
        var cachedFld = statCache.Fields.First(f => f.Name == "cachedFunc");
        var cachedRef = new FieldReference(cachedFld.Name, cachedFld.FieldType, statCacheInst);
        gib.Emit(OpCodes.Ldsfld, cachedRef);
        gib.Emit(OpCodes.Stloc, implVar);
        gib.Emit(OpCodes.Ldloc, implVar);
        gib.Emit(OpCodes.Brtrue, done);
        gib.Emit(OpCodes.Ldnull);
        // Boxed is non-generic: bind it through the instantiated declaring
        // type ConverterCache<In,Out> (no GenericInstanceMethod involved).
        var boxedOnInst = new MethodReference(boxedRef.Name, boxedRef.ReturnType, cacheInst);
        foreach (var p in boxedRef.Parameters) boxedOnInst.Parameters.Add(new ParameterDefinition(p.ParameterType));
        gib.Emit(OpCodes.Ldftn, boxedOnInst);
        gib.Emit(OpCodes.Newobj, funcObjObjCtorRef);
        gib.Emit(OpCodes.Castclass, m.ImportReference(sysObj));
        var funcInOutClosed = new GenericInstanceType(m.ImportReference(funcOpenDef));
        funcInOutClosed.GenericArguments.Add(gpInParent); funcInOutClosed.GenericArguments.Add(gpOutParent);
        gib.Emit(OpCodes.Castclass, funcInOutClosed);
        gib.Emit(OpCodes.Stloc, implVar);
        gib.Emit(OpCodes.Ldloc, implVar);
        gib.Emit(OpCodes.Stsfld, cachedRef);
        gib.Append(done);
        gib.Emit(OpCodes.Ldloc, implVar);
        gib.Emit(OpCodes.Ret);
        gen.Body.OptimizeMacros();
        return PatchResult.Ok("GenerateFunc rebuilt without Expression.Compile (Boxed wrapper + ConverterCache, no runtime generic construction)");
    }

    // ---- T7: PlanetLayer tile factory ---------------------------------------
    static PatchResult T7_TileFactory(ModuleDefinition m)
    {
        TypeDefinition? t = m.Types.SelectMany(ResolveAll).FirstOrDefault(x => x.FullName == "RimWorld.Planet.PlanetLayer");
        if (t == null) throw new InvalidOperationException("identity check failed: RimWorld.Planet.PlanetLayer not found");
        var meth = t.Methods.FirstOrDefault(x => x.Name == "GetOrCreateTileFactoryMethod" && x.Parameters.Count == 0)
            ?? throw new InvalidOperationException("identity check failed: GetOrCreateTileFactoryMethod() not found");
        if (!meth.HasBody) throw new InvalidOperationException("GetOrCreateTileFactoryMethod has no body");
        bool usesEmit = meth.Body.Instructions.Any(x => x.Operand is MethodReference mr &&
            (mr.DeclaringType != null && (mr.DeclaringType.FullName.Contains("Reflection.Emit") || mr.DeclaringType.FullName.Contains("DynamicMethod")
             || mr.DeclaringType.FullName.Contains("ILGenerator"))));
        bool already = t.Methods.Any(x => x.Name == "RawDataToTiles" && x.HasBody && x.Body.Instructions.Any(i =>
            i.Operand is MethodReference mmr && mmr.Name == "CreateInstance" && mmr.DeclaringType.FullName == "System.Activator"));
        if (!usesEmit && already) return PatchResult.Noop("tile factory already inlined at RawDataToTiles");
        if (!usesEmit) throw new InvalidOperationException("identity check failed: GetOrCreateTileFactoryMethod does not use Reflection.Emit");

        // NO nested type: Burst ILPP injects its own nested types into PlanetLayer
        // AFTER patchtool runs and a nested closure type then surfaces as a
        // DUPLICATE key in IL2CPP's GlobalDefinitionTables (measured). And every
        // delegate-based factory shape (ldftn+newobj, CreateDelegate+ldtoken,
        // CreateDelegate+GetType) underflows IL2CPP's StackStateBuilder in the
        // factory method (measured x3). So T7 inlines construction at the single
        // caller via Activator.CreateInstance (plain call IL) and stubs the
        // factory method. See tail block below.
        var planetTileDef = m.Types.SelectMany(ResolveAll).FirstOrDefault(x => x.FullName == "RimWorld.Planet.PlanetTile")
            ?? throw new InvalidOperationException("identity check failed: RimWorld.Planet.PlanetTile not found");
        var planetTileTypeRef = m.ImportReference(planetTileDef);
        TypeReference tileBaseRef;
        {
            var anyTile = m.Types.SelectMany(ResolveAll).FirstOrDefault(x => x.FullName == "RimWorld.Planet.Tile");
            tileBaseRef = anyTile != null ? m.ImportReference(anyTile) : m.TypeSystem.Object;
        }

        // Rewrite method body (see comment above for shape).
        var fCache = t.Fields.FirstOrDefault(f => f.Name == "tileCreatorFunc")
            ?? throw new InvalidOperationException("identity check failed: PlanetLayer.tileCreatorFunc field not found");
        var fDef = t.Fields.FirstOrDefault(f => f.Name == "def")
            ?? throw new InvalidOperationException("identity check failed: PlanetLayer.def field not found");
        var planetLayerDefType = fDef.FieldType.Resolve();
        var fTileType = planetLayerDefType.Fields.FirstOrDefault(f => f.Name == "tileType")
            ?? throw new InvalidOperationException("identity check failed: PlanetLayerDef.tileType field not found");
        var funcOpenDef2 = FindFrameworkType(m, "System.Func`2").Resolve();
        var sysObj2 = FindFrameworkType(m, "System.Object").Resolve();
        var sysIntPtr2 = FindFrameworkType(m, "System.IntPtr").Resolve();
        var funcType = new GenericInstanceType(m.ImportReference(funcOpenDef2));
        funcType.GenericArguments.Add(planetTileTypeRef); funcType.GenericArguments.Add(tileBaseRef);
        var funcCtor = new MethodReference(".ctor", m.TypeSystem.Void, funcType);
        funcCtor.Parameters.Add(new ParameterDefinition(m.ImportReference(sysObj2)));
        funcCtor.Parameters.Add(new ParameterDefinition(m.ImportReference(sysIntPtr2)));
        var exCtor = m.ImportReference((FindFrameworkType(m, "System.Exception") ?? throw new InvalidOperationException("Exception missing"))
            .Resolve().Methods.First(x => x.IsConstructor && x.Parameters.Count == 1));

        // Rewrite: factory method keeps the ORIGINAL shape (cache check + throw)
        // but the delegate is produced by a plain static call into a per-type
        // static helper (no ldftn/newobj/ldtoken-method/generic-ldtoken here).
        // Per concrete Tile subclass TD with a (PlanetTile) ctor, T7 adds:
        //   static Func<PlanetTile,Tile> $$Factory_TD() => new Func<PlanetTile,Tile>($$Create_TD);
        //   static Tile $$Create_TD(PlanetTile p) => new TD(p);
        // and the factory body becomes a type-equality chain:
        //   if (tileCreatorFunc != null) return tileCreatorFunc;
        //   if (def.tileType == typeof(TD1)) tileCreatorFunc = $$Factory_TD1();
        //   else if (...) ... else throw missing-ctor;
        //   return tileCreatorFunc;
        // ldftn appears ONLY inside $$Factory_TD (bound to a concrete static
        // method — the same shape the C# compiler emits for lambdas; that shape
        // converts cleanly under IL2CPP).
        var tileSubs = m.Types.SelectMany(ResolveAll)
            .Where(x => x.IsClass && !x.IsAbstract && !x.IsInterface
                && x.BaseType != null && x.BaseType.FullName == "RimWorld.Planet.Tile")
            .ToList();
        var withCtor = new List<(TypeDefinition td, MethodDefinition ctor)>();
        // Base Tile itself always qualifies.
        {
            var tileDef = m.Types.SelectMany(ResolveAll).FirstOrDefault(x => x.FullName == "RimWorld.Planet.Tile");
            if (tileDef != null)
            {
                var cc = tileDef.Methods.FirstOrDefault(x => x.IsConstructor && x.Parameters.Count == 1
                    && x.Parameters[0].ParameterType.FullName == "RimWorld.Planet.PlanetTile");
                if (cc != null) withCtor.Add((tileDef, cc));
            }
        }
        foreach (var td in tileSubs)
        {
            var cc = td.Methods.FirstOrDefault(x => x.IsConstructor && x.Parameters.Count == 1
                && x.Parameters[0].ParameterType.FullName == "RimWorld.Planet.PlanetTile");
            if (cc != null && !withCtor.Any(w => w.td.FullName == td.FullName)) withCtor.Add((td, cc));
        }
        if (withCtor.Count == 0) throw new InvalidOperationException("identity check failed: no Tile subclass with (PlanetTile) ctor found");
        var typeEq = FwMethod(m, "System.Type", x => x.Name == "op_Equality" && x.Parameters.Count == 2);
        var typeFromHandle = FwMethod(m, "System.Type", x => x.Name == "GetTypeFromHandle" && x.Parameters.Count == 1);
        var perTypeFactories = new List<MethodDefinition>();
        foreach (var (td, cc) in withCtor)
        {
            var tdRef = m.ImportReference(td);
            var create = new MethodDefinition("$$Create_" + td.Name,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, tileBaseRef);
            create.Parameters.Add(new ParameterDefinition("p", ParameterAttributes.None, planetTileTypeRef));
            {
                var cb = create.Body.GetILProcessor();
                create.Body.InitLocals = true;
                cb.Emit(OpCodes.Ldarg_0);
                cb.Emit(OpCodes.Newobj, m.ImportReference(cc));
                cb.Emit(OpCodes.Ret);
            }
            t.Methods.Add(create);
            var fac = new MethodDefinition("$$Factory_" + td.Name,
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.HideBySig, funcType);
            {
                var fb = fac.Body.GetILProcessor();
                fac.Body.InitLocals = true;
                fb.Emit(OpCodes.Ldnull);
                fb.Emit(OpCodes.Ldftn, m.ImportReference(create));
                fb.Emit(OpCodes.Newobj, m.ImportReference(funcCtor));
                fb.Emit(OpCodes.Ret);
            }
            t.Methods.Add(fac);
            perTypeFactories.Add(fac);
        }

        meth.Body = new MethodBody(meth);
        meth.Body.InitLocals = true;
        meth.Body.Variables.Add(new VariableDefinition(m.ImportReference(FwType(m, "System.Type"))));
        var mb = meth.Body.GetILProcessor();
        var buildNew = mb.Create(OpCodes.Nop);
        mb.Emit(OpCodes.Ldarg_0); mb.Emit(OpCodes.Ldfld, fCache);
        mb.Emit(OpCodes.Brfalse_S, buildNew);
        mb.Emit(OpCodes.Ldarg_0); mb.Emit(OpCodes.Ldfld, fCache);
        mb.Emit(OpCodes.Ret);
        mb.Append(buildNew);
        // Local 0 = def.tileType (hoist; also sidesteps any ldfld-balance quirk).
        mb.Emit(OpCodes.Ldarg_0); mb.Emit(OpCodes.Ldfld, fDef);
        mb.Emit(OpCodes.Ldfld, m.ImportReference(fTileType));
        mb.Emit(OpCodes.Stloc_0);
        var retLbl = mb.Create(OpCodes.Nop);
        for (int fi = 0; fi < withCtor.Count; fi++)
        {
            var next = mb.Create(OpCodes.Nop);
            mb.Emit(OpCodes.Ldloc_0);
            mb.Emit(OpCodes.Ldtoken, m.ImportReference(withCtor[fi].td));
            mb.Emit(OpCodes.Call, typeFromHandle);
            mb.Emit(OpCodes.Call, typeEq);
            mb.Emit(OpCodes.Brfalse_S, next);
            mb.Emit(OpCodes.Ldarg_0);
            mb.Emit(OpCodes.Call, m.ImportReference(perTypeFactories[fi]));
            mb.Emit(OpCodes.Stfld, fCache);
            mb.Emit(OpCodes.Br_S, retLbl);
            mb.Append(next);
        }
        mb.Emit(OpCodes.Ldstr, "Unable to deserialize tiles: tileType constructor(PlanetTile) missing.");
        mb.Emit(OpCodes.Newobj, exCtor);
        mb.Emit(OpCodes.Throw);
        mb.Append(retLbl);
        mb.Emit(OpCodes.Ldarg_0); mb.Emit(OpCodes.Ldfld, fCache);
        mb.Emit(OpCodes.Ret);
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("GetOrCreateTileFactoryMethod rebuilt as type-equality switch over per-type static factories (no reflection delegates)");
    }

    // ---- T8: NativeArrayUtility.ArrayAccessor<T> --------------------------------
    static PatchResult T8_ListArray(ModuleDefinition m)
    {
        TypeDefinition? outer = m.Types.SelectMany(ResolveAll).FirstOrDefault(x => x.FullName == "LudeonTK.NativeArrayUtility");
        if (outer == null) throw new InvalidOperationException("identity check failed: LudeonTK.NativeArrayUtility not found");
        var acc = outer.NestedTypes.FirstOrDefault(n => n.Name.StartsWith("ArrayAccessor"));
        if (acc == null) throw new InvalidOperationException("identity check failed: ArrayAccessor<T> nested type not found");
        var cctor = acc.Methods.FirstOrDefault(x => x.Name == ".cctor");
        if (cctor == null || !cctor.HasBody) throw new InvalidOperationException("identity check failed: ArrayAccessor static ctor not found");
        bool usesEmit = cctor.Body.Instructions.Any(x => x.Operand is MethodReference mr &&
            (mr.DeclaringType != null && (mr.DeclaringType.FullName.Contains("Reflection.Emit") || mr.Name.Contains("DynamicMethod")
             || mr.DeclaringType.FullName.Contains("ILGenerator"))));
        bool already = cctor.Body.Instructions.Any(x => x.Operand is MethodReference mr2 && mr2.Name == "ToArray");
        // Getter field type must be Func<List<T>, T[]>.
        var getter = acc.Fields.FirstOrDefault(f => f.Name == "Getter")
            ?? throw new InvalidOperationException("identity check failed: ArrayAccessor.Getter field not found");
        if (!usesEmit && already) return PatchResult.Noop("ArrayAccessor already uses ToArray");
        if (!usesEmit) throw new InvalidOperationException("identity check failed: ArrayAccessor cctor does not use Reflection.Emit");

        // New cctor: Getter = (Func<List<T>,T[]>)Delegate.CreateDelegate(typeof(Func<List<T>,T[]>),
        //   List<T>.ToArray method). ToArray is an instance method; CreateDelegate with
        //   (type, method) binds an OPEN delegate over the instance (first arg) — valid
        //   for Func<List<T>,T[]>.
        var gp = acc.GenericParameters.Count == 1 ? acc.GenericParameters[0] : throw new InvalidOperationException("ArrayAccessor<T> generic arity != 1");
        var listOpenDef = FindFrameworkType(m, "System.Collections.Generic.List`1").Resolve();
        var git = new GenericInstanceType(m.ImportReference(listOpenDef));
        git.GenericArguments.Add(gp);
        var toArrayDef = git.Resolve().Methods.First(x => x.Name == "ToArray" && x.Parameters.Count == 0);
                // Build proper generic-instance method ref:
        var toArrayRef = new MethodReference(toArrayDef.Name, new ArrayType(gp), git) { HasThis = true };
        var funcOpenDefT8 = FwType(m, "System.Func`2");
        var funcOf = new GenericInstanceType(m.ImportReference(funcOpenDefT8));
        funcOf.GenericArguments.Add(git); funcOf.GenericArguments.Add(new ArrayType(gp));
        var delType = (FindFrameworkType(m, "System.Delegate") ?? throw new InvalidOperationException("Delegate missing")).Resolve();
        var createDel = m.ImportReference(delType.Methods.First(x => x.Name == "CreateDelegate" && x.Parameters.Count == 2
            && x.Parameters[0].ParameterType.FullName == "System.Type"
            && x.Parameters[1].ParameterType.FullName == "System.Reflection.MethodInfo"));
        var mbType = (FindFrameworkType(m, "System.Reflection.MethodBase") ?? throw new InvalidOperationException("MethodBase missing")).Resolve();
        var getMethodFromHandle = m.ImportReference(mbType.Methods.First(x => x.Name == "GetMethodFromHandle" && x.Parameters.Count == 2));

        cctor.Body = new MethodBody(cctor);
        var cb = cctor.Body.GetILProcessor();
        cb.Emit(OpCodes.Ldtoken, funcOf);
        cb.Emit(OpCodes.Call, FwMethod(m, "System.Type", x => x.Name == "GetTypeFromHandle" && x.Parameters.Count == 1));
        cb.Emit(OpCodes.Ldtoken, toArrayRef);
        cb.Emit(OpCodes.Ldtoken, git);
        cb.Emit(OpCodes.Call, getMethodFromHandle);
        cb.Emit(OpCodes.Castclass, m.ImportReference((FindFrameworkType(m, "System.Reflection.MethodInfo") ?? throw new InvalidOperationException("MethodInfo missing")).Resolve()));
        cb.Emit(OpCodes.Call, createDel);
        cb.Emit(OpCodes.Castclass, funcOf);
        cb.Emit(OpCodes.Stsfld, getter);
        cb.Emit(OpCodes.Ret);
        cctor.Body.OptimizeMacros();
        return PatchResult.Ok("ArrayAccessor<T>.cctor rebuilt: Getter = open ToArray delegate (no DynamicMethod)");
    }

    // ---- T9: skip open generic type definitions in CallAll -------------------
    // StaticConstructorOnStartupUtility.CallAll enumerates
    // GenTypes.AllTypesWithAttribute<StaticConstructorOnStartup>() and calls
    // RuntimeHelpers.RunClassConstructor(type.TypeHandle) on each. The list
    // contains at least one OPEN generic definition (measured:
    // RimWorld.PawnRoleSelectionWidgetBase`1<RoleType> carries the attribute
    // on the definition; only closed subclasses PawnRitualRoleSelectionWidget /
    // PawnPsychicRitualRoleSelectionWidget have runnable cctors). On IL2CPP,
    // RunClassConstructor on an open definition throws ExecutionEngineException
    // (measured once per CallAll on-device; caught+logged by the game's own
    // handler, but noisy and it masks real static-ctor errors in the log).
    // Patch: inject `if (type.IsGenericTypeDefinition) continue` between the
    // get_Current store and the RunClassConstructor call, i.e.:
    //   stloc.1 (type)
    //   ldloc.1; callvirt Type.get_IsGenericTypeDefinition; brfalse.s <orig-next>
    //   leave.s <loop-continue (ldloca enumerator; call MoveNext)>
    // The guard is inside the inner try: continue must leave that region and
    // load the enumerator address before calling MoveNext.
    static PatchResult T9_CallAllOpenGeneric(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "StaticConstructorOnStartupUtility");
        var meth = GetMethod(t, "CallAll", 0);
        if (!meth.HasBody) throw new InvalidOperationException("CallAll has no body");
        bool already = meth.Body.Instructions.Any(x =>
            x.Operand is MethodReference mr && mr.Name == "get_IsGenericTypeDefinition");
        if (already) return PatchResult.Noop("CallAll already skips open generic definitions");
        var il = meth.Body.Instructions;
        // Identity: must call AllTypesWithAttribute AND RunClassConstructor on
        // a TypeHandle inside a try/catch(Exception) (Log.Error in handler).
        bool callsAllTypes = il.Any(x => x.Operand is MethodReference mr &&
            mr.Name == "AllTypesWithAttribute");
        bool callsRunCC = il.Any(x => x.Operand is MethodReference mr2 &&
            mr2.DeclaringType != null && mr2.Name == "RunClassConstructor"
            && mr2.DeclaringType.FullName == "System.Runtime.CompilerServices.RuntimeHelpers");
        bool hasCatchLog = meth.Body.ExceptionHandlers.Any(eh =>
            eh.HandlerType == ExceptionHandlerType.Catch
            && eh.CatchType != null && eh.CatchType.FullName == "System.Exception");
        if (!callsAllTypes || !callsRunCC || !hasCatchLog)
            throw new InvalidOperationException("identity check failed: CallAll does not match AllTypesWithAttribute + RunClassConstructor + catch(Exception) shape");
        // Anchor: stloc.1 (type) immediately followed by ldloc.1; callvirt
        // Type.get_TypeHandle — measured offsets 0x1E/0x1F in 1.6.4871.
        int anchor = -1;
        for (int i = 0; i + 2 < il.Count; i++)
        {
            if (il[i].OpCode == OpCodes.Stloc_1
                && il[i + 1].OpCode == OpCodes.Ldloc_1
                && il[i + 2].Operand is MethodReference gth && gth.Name == "get_TypeHandle")
            { anchor = i; break; }
        }
        if (anchor < 0) throw new InvalidOperationException("identity check failed: stloc.1; ldloc.1; get_TypeHandle sequence not found in CallAll");
        // Reuse the existing continue target, including its enumerator load.
        var moveNext = il.FirstOrDefault(x => x.Operand is MethodReference mr &&
            mr.Name == "MoveNext" && mr.DeclaringType != null &&
            mr.DeclaringType.FullName.Contains("Enumerator<System.Type>"))
            ?? throw new InvalidOperationException("identity check failed: enumerator MoveNext call not found in CallAll");
        var loopContinue = moveNext.Previous;
        if (loopContinue == null ||
            (loopContinue.OpCode != OpCodes.Ldloca && loopContinue.OpCode != OpCodes.Ldloca_S) ||
            !il.Any(x => (x.OpCode == OpCodes.Leave || x.OpCode == OpCodes.Leave_S) && x.Operand == loopContinue))
            throw new InvalidOperationException("identity check failed: loop continuation lacks its enumerator load or existing leave target");
        var isGenericDef = m.ImportReference(PropGet(
            (FindFrameworkType(m, "System.Type") ?? throw new InvalidOperationException("System.Type missing")).Resolve(),
            "IsGenericTypeDefinition"));
        var ilp = meth.Body.GetILProcessor();
        var origNext = il[anchor + 1]; // ldloc.1 feeding get_TypeHandle
        var skipToNext = ilp.Create(OpCodes.Leave, loopContinue);
        var guardFalse = ilp.Create(OpCodes.Ldloc_1);
        // Insert before origNext: ldloc.1; callvirt get_IsGenericTypeDefinition;
        // brfalse.s origNext; leave loopContinue.
        ilp.InsertBefore(origNext, guardFalse);
        ilp.InsertBefore(origNext, ilp.Create(OpCodes.Callvirt, isGenericDef));
        ilp.InsertBefore(origNext, ilp.Create(OpCodes.Brfalse_S, origNext));
        ilp.InsertBefore(origNext, skipToNext);
        // Keep the guard inside the existing catch(Exception)->Log.Error region
        // (it was inserted just before the old TryStart): a guard failure then
        // logs as a static-ctor error instead of escaping CallAll.
        foreach (var eh in meth.Body.ExceptionHandlers)
        {
            if (eh.HandlerType == ExceptionHandlerType.Catch
                && eh.TryStart == origNext)
                eh.TryStart = guardFalse;
        }
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("CallAll: open generic type definitions skipped (IsGenericTypeDefinition guard before RunClassConstructor)");
    }

    // ---- T10: skip the SteamClientMissing dialog in UIRoot_Entry.Init --------
    // Chose the UIRoot_Entry.Init branch patch over making the T2 stub set
    // initializedInt=true (see steam_dialog_skip.md options 1 vs 2). Reason
    // (source audit, rw-managed decompile of 1.6.4871): Initialized=true with
    // no native lib activates UNGUARDED native calls on hot paths:
    //   - Prefs.Init -> LanguageDatabase.SystemLanguageFolderName ->
    //     SteamApps.GetCurrentGameLanguage (unguarded once inside the
    //     Initialized branch; runs on every fresh-install launch);
    //   - ModLister.TryAddMod DLC check -> SteamApps.BIsDlcInstalled wrapped
    //     in try/catch(Exception)->Log.Error, but it runs per official mod and
    //     would mis-skip DLC rows when the stub throws (flag defaults true, so
    //     a throw keeps the row — but only by accident of the error path);
    //   - WorkshopItems.RebuildItemsList -> SteamUGC.GetNumSubscribedItems /
    //     GetSubscribedItems via ModLister.RebuildModList (no try/catch at the
    //     RebuildItemsList level);
    //   - VersionControl per-frame overlay -> SteamUtility.SteamPersonaName ->
    //     SteamFriends.GetPersonaName (unguarded once inside Initialized).
    // The Init-branch patch keeps Initialized=false everywhere else, so every
    // guarded site keeps its exact T2-verified behavior; only the dialog is
    // skipped. Measured IL shape (1.6.4871):
    //   ... call CreateVersionUpdateDialogIfNecessary
    //   call get_Initialized; brtrue.s <epilogue-ret>
    //   <dialog construction + WindowStack.Add>
    //   <epilogue-ret>: ret
    // Patch: nop the get_Initialized call, retarget brtrue.s -> br.s to the
    // same epilogue (unconditional skip). Two instructions touched; the dialog
    // construction IL stays in place but is unreachable (same as the game
    // takes when Steam IS present).
    static PatchResult T11_MobileUi(ModuleDefinition m)
    {
        var widgets = GetType(m, "Verse", "Widgets");
        var begin = GetMethod(widgets, "BeginScrollView", 4);
        var rect = begin.Parameters[0].ParameterType;
        var vector = ((ByReferenceType)begin.Parameters[1].ParameterType).ElementType;
        var open = FwType(m, "System.Func`5");
        var callbackType = new GenericInstanceType(m.ImportReference(open));
        foreach (var arg in new[] { rect, vector, rect, m.TypeSystem.Boolean, vector })
            callbackType.GenericArguments.Add(arg);
        var invokeDef = open.Methods.Single(method => method.Name == "Invoke");
        var invoke = new MethodReference("Invoke", invokeDef.ReturnType, callbackType) { HasThis = true };
        foreach (var param in invokeDef.Parameters)
            invoke.Parameters.Add(new ParameterDefinition(param.ParameterType));
        // The iOS input registers before TexUI can load. Keep the callback off Widgets
        // so registration does not run the game's texture initializers.
        var bridge = new TypeDefinition(MarkerNs, "MobileScrollBridge",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            m.TypeSystem.Object);
        var callback = new FieldDefinition("Scroll", FieldAttributes.Public | FieldAttributes.Static, callbackType);
        bridge.Fields.Add(callback);
        m.Types.Add(bridge);
        var il = begin.Body.GetILProcessor();
        var first = begin.Body.Instructions[0];
        foreach (var instruction in new[]
        {
            il.Create(OpCodes.Ldsfld, callback),
            il.Create(OpCodes.Brfalse, first),
            il.Create(OpCodes.Ldarg_1),
            il.Create(OpCodes.Ldsfld, callback),
            il.Create(OpCodes.Ldarg_0),
            il.Create(OpCodes.Ldarg_1),
            il.Create(OpCodes.Ldobj, vector),
            il.Create(OpCodes.Ldarg_2),
            il.Create(OpCodes.Ldarg_3),
            il.Create(OpCodes.Callvirt, invoke),
            il.Create(OpCodes.Stobj, vector)
        })
            il.InsertBefore(first, instruction);

        var option = GetType(m, "Verse", "FloatMenuOption");
        var height = option.Fields.Single(f => f.Name == "cachedRequiredHeight");
        var minimum = new FieldDefinition("RWMinimumHeight", FieldAttributes.Public, m.TypeSystem.Single);
        option.Fields.Add(minimum);
        var getter = GetMethod(option, "get_RequiredHeight", 0);
        getter.Body.Instructions.Clear();
        var getHeight = getter.Body.GetILProcessor();
        var readCached = getHeight.Create(OpCodes.Ldarg_0);
        getHeight.Emit(OpCodes.Ldarg_0);
        getHeight.Emit(OpCodes.Ldfld, minimum);
        getHeight.Emit(OpCodes.Ldarg_0);
        getHeight.Emit(OpCodes.Ldfld, height);
        getHeight.Emit(OpCodes.Ble, readCached);
        getHeight.Emit(OpCodes.Ldarg_0);
        getHeight.Emit(OpCodes.Ldfld, minimum);
        getHeight.Emit(OpCodes.Ret);
        getHeight.Append(readCached);
        getHeight.Emit(OpCodes.Ldfld, height);
        getHeight.Emit(OpCodes.Ret);
        return PatchResult.Ok("Widgets.BeginScrollView uses an independent mobile callback; FloatMenuOption per-option minimum height");
    }

    static PatchResult T12_MobileHud(ModuleDefinition m)
    {
        var hud = new TypeDefinition(MarkerNs, "MobileHudBridge",
            TypeAttributes.Public | TypeAttributes.Abstract | TypeAttributes.Sealed | TypeAttributes.BeforeFieldInit,
            m.TypeSystem.Object);
        m.Types.Add(hud);
        FieldDefinition Inset(string name)
        {
            var field = new FieldDefinition(name, FieldAttributes.Public | FieldAttributes.Static, m.TypeSystem.Int32);
            hud.Fields.Add(field);
            return field;
        }

        var left = Inset("Left");
        var right = Inset("Right");
        var bottom = Inset("Bottom");
        var ui = GetType(m, "Verse", "UI");
        var screenWidth = ui.Fields.Single(f => f.Name == "screenWidth");
        var screenHeight = ui.Fields.Single(f => f.Name == "screenHeight");
        MethodDefinition Edge(string name, FieldDefinition size, params FieldDefinition[] insets)
        {
            var method = new MethodDefinition(name, MethodAttributes.Public | MethodAttributes.Static, m.TypeSystem.Int32);
            hud.Methods.Add(method);
            var il = method.Body.GetILProcessor();
            il.Emit(OpCodes.Ldsfld, size);
            foreach (var inset in insets)
            {
                il.Emit(OpCodes.Ldsfld, inset);
                il.Emit(OpCodes.Sub);
            }
            il.Emit(OpCodes.Ret);
            return method;
        }

        var rightEdge = Edge("RightEdge", screenWidth, right);
        var span = Edge("Width", screenWidth, left, right);
        var bottomEdge = Edge("BottomEdge", screenHeight, bottom);
        bool Reads(Instruction instruction, FieldDefinition field) =>
            instruction.OpCode == OpCodes.Ldsfld && instruction.Operand is FieldReference value
            && value.FullName == field.FullName;

        var modified = new HashSet<MethodDefinition>();
        ILProcessor Edit(MethodDefinition method)
        {
            if (modified.Add(method)) method.Body.SimplifyMacros();
            return method.Body.GetILProcessor();
        }

        void ReadEdge(MethodDefinition method, FieldDefinition size, MethodDefinition edge)
        {
            Edit(method);
            var reads = method.Body.Instructions.Where(i => Reads(i, size)).ToArray();
            if (reads.Length == 0)
                throw new InvalidOperationException($"Expected {size.Name} in {method.FullName}");
            foreach (var instruction in reads)
            {
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = edge;
            }
        }

        void LeftInsteadOfZero(MethodDefinition method, Instruction zero)
        {
            if (zero.OpCode != OpCodes.Ldc_R4 || (float)zero.Operand != 0f)
                throw new InvalidOperationException($"Expected a zero left anchor in {method.FullName}");
            var il = Edit(method);
            zero.OpCode = OpCodes.Ldsfld;
            zero.Operand = left;
            il.InsertAfter(zero, il.Create(OpCodes.Conv_R4));
        }

        var footer = GetMethod(GetType(m, "RimWorld", "MainButtonsRoot"), "DoButtons", 0);
        var footerIl = Edit(footer);
        var footerY = footer.Body.Instructions.Single(i => Reads(i, screenHeight));
        if (footerY.Previous.OpCode != OpCodes.Conv_R4)
            throw new InvalidOperationException("Unexpected footer rectangle layout");
        footerIl.InsertBefore(footerY.Previous, footerIl.Create(OpCodes.Ldsfld, left));
        footerIl.InsertBefore(footerY.Previous, footerIl.Create(OpCodes.Add));
        ReadEdge(footer, screenWidth, span);
        ReadEdge(footer, screenHeight, bottomEdge);

        var tab = GetType(m, "RimWorld", "MainTabWindow");
        var tabSize = GetMethod(tab, "get_InitialSize", 0);
        ReadEdge(tabSize, screenWidth, span);
        ReadEdge(tabSize, screenHeight, bottomEdge);
        var tabPosition = GetMethod(tab, "SetInitialSizeAndPosition", 0);
        LeftInsteadOfZero(tabPosition, tabPosition.Body.Instructions.First(i =>
            i.Operand is MethodReference call && call.DeclaringType.FullName == "UnityEngine.Rect"
            && call.Name == "set_x").Previous);
        ReadEdge(tabPosition, screenWidth, rightEdge);
        ReadEdge(tabPosition, screenHeight, bottomEdge);

        var inspect = GetType(m, "RimWorld", "MainTabWindow_Inspect");
        ReadEdge(GetMethod(inspect, "get_PaneTopY", 0), screenHeight, bottomEdge);
        var inspectUtility = GetType(m, "RimWorld", "InspectPaneUtility");
        var inspectTabs = GetMethod(inspectUtility, "DoTabs", 1);
        LeftInsteadOfZero(inspectTabs, inspectTabs.Body.Instructions.Single(i =>
            i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 0f
            && i.Next?.Next?.Operand is FieldReference field && field.Name == "tabsTopY"));
        var inspectButton = inspectUtility.Methods.Single(method => method.Name.StartsWith("<DoTabs>g__Do|", StringComparison.Ordinal));
        var inspectIl = Edit(inspectButton);
        var buttonX = inspectButton.Body.Instructions.First(i =>
            i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference field && field.Name == "curTabX");
        var xInset = inspectIl.Create(OpCodes.Ldsfld, left);
        var xFloat = inspectIl.Create(OpCodes.Conv_R4);
        inspectIl.InsertAfter(buttonX, xInset);
        inspectIl.InsertAfter(xInset, xFloat);
        inspectIl.InsertAfter(xFloat, inspectIl.Create(OpCodes.Add));
        var inspectContents = GetMethod(GetType(m, "Verse", "InspectTabBase"), "get_TabRect", 0);
        LeftInsteadOfZero(inspectContents, inspectContents.Body.Instructions.Single(i =>
            i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 0f));

        var architect = GetType(m, "RimWorld", "ArchitectCategoryTab");
        var architectInfo = GetMethod(architect, "get_InfoRect", 0);
        LeftInsteadOfZero(architectInfo, architectInfo.Body.Instructions.Single(i =>
            i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 0f));
        ReadEdge(architectInfo, screenHeight, bottomEdge);
        var architectTools = GetMethod(architect, "DesignationTabOnGUI", 1);
        ReadEdge(architectTools, screenHeight, bottomEdge);
        LeftInsteadOfZero(architectTools, architectTools.Body.Instructions.Single(i =>
            i.OpCode == OpCodes.Ldc_R4 && (float)i.Operand == 0f));

        var gizmos = GetMethod(GetType(m, "Verse", "GizmoGridDrawer"), "DrawGizmoGrid", 7);
        var gizmoIl = Edit(gizmos);
        var start = gizmos.Body.Instructions[0];
        var startX = gizmos.Parameters[1];
        foreach (var instruction in new[] {
            gizmoIl.Create(OpCodes.Ldarg, startX), gizmoIl.Create(OpCodes.Ldsfld, left),
            gizmoIl.Create(OpCodes.Conv_R4), gizmoIl.Create(OpCodes.Add), gizmoIl.Create(OpCodes.Starg, startX)
        })
            gizmoIl.InsertBefore(start, instruction);
        ReadEdge(gizmos, screenWidth, rightEdge);
        ReadEdge(gizmos, screenHeight, bottomEdge);

        var controls = GetMethod(GetType(m, "RimWorld", "GlobalControls"), "GlobalControlsOnGUI", 0);
        ReadEdge(controls, screenWidth, rightEdge);
        ReadEdge(controls, screenHeight, bottomEdge);
        ReadEdge(GetMethod(GetType(m, "RimWorld", "GlobalControlsUtility"), "DoPlaySettings", 3), screenWidth, rightEdge);
        foreach (var method in modified) method.Body.OptimizeMacros();

        return PatchResult.Ok("Existing footer, panels, inspector tabs and commands share configurable edge insets");
    }

    static PatchResult T13_MobileInput(ModuleDefinition m)
    {
        void CameraField(TypeDefinition camera, string name, bool canRead, bool canWrite)
        {
            var field = camera.Fields.Single(f => f.Name == name && !f.IsStatic);
            string propertyName = "RW" + char.ToUpperInvariant(name[0]) + name.Substring(1);
            var property = new PropertyDefinition(propertyName, PropertyAttributes.None, field.FieldType);
            const MethodAttributes access = MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName;
            if (canRead)
            {
                var getter = new MethodDefinition("get_" + propertyName, access, field.FieldType);
                camera.Methods.Add(getter);
                property.GetMethod = getter;
                var il = getter.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, field);
                il.Emit(OpCodes.Ret);
            }
            if (canWrite)
            {
                var setter = new MethodDefinition("set_" + propertyName, access, m.TypeSystem.Void);
                setter.Parameters.Add(new ParameterDefinition("value", ParameterAttributes.None, field.FieldType));
                camera.Methods.Add(setter);
                property.SetMethod = setter;
                var il = setter.Body.GetILProcessor();
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stfld, field);
                il.Emit(OpCodes.Ret);
            }
            camera.Properties.Add(property);
        }

        // Keep the original field visibility and serialization. AOT compiles
        // these accessors as ordinary typed calls from the iOS input component.
        var map = GetType(m, "Verse", "CameraDriver");
        CameraField(map, "desiredDollyRaw", true, true);
        CameraField(map, "desiredSize", true, true);
        CameraField(map, "rootPos", true, false);
        CameraField(map, "desiredDolly", false, true);
        CameraField(map, "velocity", false, true);
        var world = GetType(m, "RimWorld.Planet", "WorldCameraDriver");
        CameraField(world, "desiredRotationRaw", true, true);
        CameraField(world, "desiredAltitude", true, true);

        var selector = GetType(m, "RimWorld", "Selector");
        var select = GetMethod(selector, "SelectAllMatchingObjectUnderMouseOnScreen", 0);
        var tap = new MethodDefinition("RWSelectMatchingUnderPointer",
            MethodAttributes.Public | MethodAttributes.HideBySig, m.TypeSystem.Void);
        selector.Methods.Add(tap);
        var tapIl = tap.Body.GetILProcessor();
        tapIl.Emit(OpCodes.Ldarg_0);
        tapIl.Emit(OpCodes.Call, select);
        tapIl.Emit(OpCodes.Ret);
        return PatchResult.Ok("Typed camera accessors and stock on-screen matching selection");
    }

    static PatchResult T10_SteamDialogSkip(ModuleDefinition m)
    {
        var t = GetType(m, "Verse", "UIRoot_Entry");
        var meth = GetMethod(t, "Init", 0);
        if (!meth.HasBody) throw new InvalidOperationException("UIRoot_Entry.Init has no body");
        var il = meth.Body.Instructions;
        // Idempotence: already unconditional br to ret-epilogue and no reachable
        // get_Initialized call.
        int getInitIdx = -1;
        for (int i = 0; i < il.Count; i++)
        {
            if ((il[i].OpCode == OpCodes.Call || il[i].OpCode == OpCodes.Callvirt)
                && il[i].Operand is MethodReference mr && mr.Name == "get_Initialized"
                && mr.DeclaringType != null && mr.DeclaringType.FullName == "Verse.Steam.SteamManager")
            { getInitIdx = i; break; }
        }
        if (getInitIdx < 0)
        {
            // Confirm the skip shape is present: an unconditional br to an
            // instruction that is just `ret`.
            bool skipPresent = il.Any(x => (x.OpCode == OpCodes.Br || x.OpCode == OpCodes.Br_S)
                && x.Operand is Instruction tgt && tgt.OpCode == OpCodes.Ret);
            if (skipPresent) return PatchResult.Noop("UIRoot_Entry.Init already skips the Steam dialog (unconditional branch to epilogue)");
            throw new InvalidOperationException("identity check failed: SteamManager.get_Initialized call not found in UIRoot_Entry.Init");
        }
        // Identity: get_Initialized must be immediately followed by a
        // conditional branch whose target is the method epilogue (ret), and the
        // preceding call must be CreateVersionUpdateDialogIfNecessary.
        if (getInitIdx + 1 >= il.Count)
            throw new InvalidOperationException("identity check failed: nothing follows get_Initialized in UIRoot_Entry.Init");
        var br = il[getInitIdx + 1];
        if (br.OpCode != OpCodes.Brtrue && br.OpCode != OpCodes.Brtrue_S)
            throw new InvalidOperationException("identity check failed: get_Initialized is not followed by brtrue(.s) in UIRoot_Entry.Init");
        if (br.Operand is not Instruction tgt || tgt.OpCode != OpCodes.Ret)
            throw new InvalidOperationException("identity check failed: dialog-branch target is not the ret epilogue");
        bool hasVersionDialog = il.Take(getInitIdx).Any(x => x.Operand is MethodReference vmr &&
            vmr.Name == "CreateVersionUpdateDialogIfNecessary");
        bool hasSteamMissing = il.Skip(getInitIdx).Take(40).Any(x =>
            x.OpCode == OpCodes.Ldstr && (x.Operand as string) == "SteamClientMissing");
        if (!hasVersionDialog || !hasSteamMissing)
            throw new InvalidOperationException("identity check failed: UIRoot_Entry.Init lacks the VersionUpdateDialog + SteamClientMissing shape");
        // Patch: nop the call, make the branch unconditional.
        il[getInitIdx].OpCode = OpCodes.Nop; il[getInitIdx].Operand = null;
        br.OpCode = br.OpCode == OpCodes.Brtrue ? OpCodes.Br : OpCodes.Br_S;
        meth.Body.OptimizeMacros();
        return PatchResult.Ok("UIRoot_Entry.Init: SteamClientMissing dialog branch bypassed (get_Initialized nop'd, brtrue->br to epilogue; Initialized stays false elsewhere)");
    }
}

static class CecilHelpers
{
    // typeof(T) from a generic parameter inside a generic method body.
    public static MethodReference GenericTypeFromHandleHelper(this MethodReference getMethodFromHandle, ModuleDefinition m)
        => Program.FwMethod(m, "System.Type", x => x.Name == "GetTypeFromHandle" && x.Parameters.Count == 1);
}
