using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using AssetsTools.NET;
using AssetsTools.NET.Extra;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WinDepotConverter;

internal sealed class VulkanShaderEntry
{
    public string Name { get; init; } = "";
    public string SourceFile { get; init; } = "";
    public byte[] SerializedBytes { get; init; } = Array.Empty<byte>();
}

internal static class Program
{
    private const int ANDROID_BUILD_TARGET = 13;
    private const int VULKAN_GPU_PLATFORM = 18;
    private const string DEFAULT_UNITY_VERSION = "6000.0.52f1";
    private const string DEFAULT_CONTENT_ROOT = "/data/user/0/com.jakobkhansen.silksong/files/aa";

    private static string ClassDataPath => Path.Combine(AppContext.BaseDirectory, "classdata.tpk");

    // Brand-new Sea of Sorrows shaders mapped to their closest Linux Vulkan twin.
    // Verified by matching Material property sheets in materialspatch_assets_areabay.bundle and resources.assets.
    private static readonly Dictionary<string, string> FallbackShaderMap = new(StringComparer.Ordinal)
    {
        ["Hidden/TextCore/Sprite"] = "TextMeshPro/Sprite",
        ["Custom/OceanWater"] = "Custom/LavaBase",
        ["Custom/Wavy Grass Sprites-Diffuse"] = "Custom/Sway Grass Sprites-Diffuse",
        ["Unlit/Transparent ColorFlash"] = "Sprites/Default-ColorFlash",
    };

    // Windows-only / conflicting Mono BCL facade DLLs that must not be fed to IL2CPP.
    private static readonly HashSet<string> DropManagedDlls = new(StringComparer.OrdinalIgnoreCase)
    {
        "SharpDX.dll",
        "SharpDX.DirectInput.dll", // replaced by clean pure-mscorlib stub
        "System.Collections.dll",
        "System.Console.dll",
        "System.Globalization.dll",
        "System.IO.Hashing.dll",
        "System.Linq.dll",
        "System.Memory.dll",
        "System.Reflection.dll",
        "System.Reflection.Extensions.dll",
        "System.Resources.ResourceManager.dll",
        "System.Runtime.CompilerServices.Unsafe.dll",
        "System.Runtime.Handles.dll",
        "System.Runtime.InteropServices.dll",
        "UnityEngine.AMDModule.dll",
        "UnityEngine.ARModule.dll",
        "UnityEngine.NVIDIAModule.dll",
    };

    static int Main(string[] args)
    {
        if (args.Length < 4)
        {
            Console.Error.WriteLine("Usage: WinDepotConverter <windows_game_dir> <linux_game_dir> <output_dir> <sharpdx_stub_dll> [unity_version] [content_root]");
            return 2;
        }

        string winRoot = Path.GetFullPath(args[0]);
        string linRoot = Path.GetFullPath(args[1]);
        string outRoot = Path.GetFullPath(args[2]);
        string stubDll = Path.GetFullPath(args[3]);
        string unityVersion = args.Length >= 5 ? args[4] : DEFAULT_UNITY_VERSION;
        string contentRoot = args.Length >= 6 ? args[5] : DEFAULT_CONTENT_ROOT;

        string winData = Path.Combine(winRoot, "Hollow Knight Silksong_Data");
        string linData = Path.Combine(linRoot, "Hollow Knight Silksong_Data");
        string outData = Path.Combine(outRoot, "Hollow Knight Silksong_Data");

        if (!Directory.Exists(winData)) { Console.Error.WriteLine($"Missing Windows data dir: {winData}"); return 1; }
        if (!Directory.Exists(linData)) { Console.Error.WriteLine($"Missing Linux data dir: {linData}"); return 1; }
        if (!File.Exists(stubDll)) { Console.Error.WriteLine($"Missing SharpDX stub DLL: {stubDll}"); return 1; }

        var totalSw = Stopwatch.StartNew();
        Console.WriteLine($"[1/6] Indexing Vulkan SPIR-V shaders from Linux depot: {linData}");
        var shaderBank = IndexLinuxVulkanShaders(linData);
        Console.WriteLine($"      Indexed {shaderBank.Count} unique Vulkan shader(s).");

        Console.WriteLine($"[2/6] Preparing output layout & Linux markers: {outRoot}");
        Directory.CreateDirectory(outData);
        Directory.CreateDirectory(Path.Combine(outData, "Resources"));
        Directory.CreateDirectory(Path.Combine(outData, "Managed"));
        Directory.CreateDirectory(Path.Combine(outData, "StreamingAssets", "aa"));

        // Marker so SilksongAndroid's PlayerImage.foreignBuild() recognises this as a Linux/usable depot.
        // Android never executes UnityPlayer.so; it only checks for its presence.
        File.WriteAllBytes(Path.Combine(outRoot, "UnityPlayer.so"), Encoding.ASCII.GetBytes("\x7fELF-SILKSONG-ANDROID-CONVERTED\n"));

        // Copy simple metadata/resource files
        foreach (var f in new[]
        {
            "app.info",
            "RuntimeInitializeOnLoads.json",
            "globalgamemanagers.assets.resS",
            "resources.assets.resS",
        })
        {
            var src = Path.Combine(winData, f);
            if (File.Exists(src)) File.Copy(src, Path.Combine(outData, f), true);
        }

        // Copy unity default resources from Linux (PlayerImage replaces it from Android player anyway)
        var linDefaultRes = Path.Combine(linData, "Resources", "unity default resources");
        if (File.Exists(linDefaultRes))
            File.Copy(linDefaultRes, Path.Combine(outData, "Resources", "unity default resources"), true);

        // Patch boot.config: match Linux gfx-threading-mode=4 (safer for Android Vulkan than Windows mode 6)
        PatchBootConfig(Path.Combine(winData, "boot.config"), Path.Combine(outData, "boot.config"));

        // Clean ScriptingAssemblies.json (remove dropped Windows-only DLLs)
        CleanScriptingAssembliesJson(
            Path.Combine(winData, "ScriptingAssemblies.json"),
            Path.Combine(outData, "ScriptingAssemblies.json"));

        Console.WriteLine($"[3/6] Cleaning Managed/ assemblies & installing SharpDX.DirectInput stub...");
        ConvertManaged(Path.Combine(winData, "Managed"), Path.Combine(outData, "Managed"), stubDll);

        Console.WriteLine($"[4/6] Transplanting Vulkan shaders & normalizing top-level serialized files ({unityVersion})...");
        ConvertTopLevelAssets(winData, linData, outData, shaderBank, unityVersion);

        Console.WriteLine($"[5/6] Patching Addressables catalog.bin & copying StreamingAssets metadata...");
        ConvertStreamingAssetsMeta(
            Path.Combine(winData, "StreamingAssets"),
            Path.Combine(outData, "StreamingAssets"),
            contentRoot);

        Console.WriteLine($"[6/6] Converting all Addressables bundles in parallel...");
        ConvertBundles(
            Path.Combine(winData, "StreamingAssets", "aa", "StandaloneWindows64"),
            Path.Combine(outData, "StreamingAssets", "aa", "StandaloneWindows64"),
            shaderBank);

        Console.WriteLine($"\n[VERIFY] Running post-conversion verification checks...");
        int verifyRc = VerifyOutput(outRoot, outData);

        totalSw.Stop();
        Console.WriteLine($"\nDone in {totalSw.Elapsed.TotalSeconds:N1}s (verify exit={verifyRc}).");
        return verifyRc;
    }

    // ─── Step 1: Index all Vulkan shaders from Linux depot ───────────────────

    static Dictionary<string, VulkanShaderEntry> IndexLinuxVulkanShaders(string linData)
    {
        var entries = new ConcurrentDictionary<string, VulkanShaderEntry>(StringComparer.Ordinal);

        // Index top-level serialized files first
        foreach (var rel in new[]
        {
            "globalgamemanagers.assets",
            "resources.assets",
            "sharedassets0.assets",
            Path.Combine("Resources", "unity_builtin_extra"),
        })
        {
            var full = Path.Combine(linData, rel);
            if (!File.Exists(full)) continue;
            var mgr = new AssetsManager();
            mgr.LoadClassPackage(ClassDataPath);
            var af = mgr.LoadAssetsFile(full);
            mgr.LoadClassDatabaseFromPackage(af.file.Metadata.UnityVersion);
            CollectVulkanShaders(mgr, af, rel, entries);
            mgr.UnloadAll();
        }

        // Index all Linux bundles (skipping ones without shaders quickly)
        var aaDir = Path.Combine(linData, "StreamingAssets", "aa");
        var bundles = Directory.GetFiles(aaDir, "*.bundle", SearchOption.AllDirectories);
        Parallel.ForEach(bundles, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, bp =>
        {
            var rel = Path.GetRelativePath(linData, bp);
            var mgr = new AssetsManager();
            mgr.LoadClassPackage(ClassDataPath);
            var bf = mgr.LoadBundleFile(bp, true);
            mgr.LoadClassDatabaseFromPackage(bf.file.Header.EngineVersion);
            foreach (var d in bf.file.BlockAndDirInfo.DirectoryInfos)
            {
                if ((d.Flags & 4) == 0) continue;
                var af = mgr.LoadAssetsFileFromBundle(bf, d.Name);
                if (af.file.GetAssetsOfType(AssetClassID.Shader).Count > 0)
                    CollectVulkanShaders(mgr, af, rel, entries);
            }
            mgr.UnloadAll();
        });

        return new Dictionary<string, VulkanShaderEntry>(entries, StringComparer.Ordinal);
    }

    static void CollectVulkanShaders(
        AssetsManager mgr,
        AssetsFileInstance af,
        string sourceRel,
        ConcurrentDictionary<string, VulkanShaderEntry> bank)
    {
        foreach (var info in af.file.GetAssetsOfType(AssetClassID.Shader))
        {
            var bf = mgr.GetBaseField(af, info);
            if (bf == null) continue;
            var name = bf["m_ParsedForm"]["m_Name"].AsString;
            if (string.IsNullOrEmpty(name)) name = bf["m_Name"].AsString;
            if (string.IsNullOrEmpty(name)) continue;

            if (!StripToVulkanOnly(bf)) continue;

            // Store the stripped shader as raw bytes (it will be deserialized cleanly using the exact same Unity 6000.0 template!)
            byte[] raw = bf.WriteToByteArray();
            var entry = new VulkanShaderEntry { Name = name, SourceFile = sourceRel, SerializedBytes = raw };

            // Key by both "filename|shaderName" (for exact-file disambiguation) and bare "shaderName"
            var fileLeaf = Path.GetFileName(sourceRel);
            bank.TryAdd($"{fileLeaf}|{name}", entry);
            bank.TryAdd(name, entry);
        }
    }

    static bool StripToVulkanOnly(AssetTypeValueField bf)
    {
        var platformsArr = bf["platforms.Array"];
        if (platformsArr == null || platformsArr.IsDummy || platformsArr.AsArray.size == 0) return false;

        int vulkanIdx = -1;
        for (int i = 0; i < platformsArr.AsArray.size; i++)
        {
            if (platformsArr[i].AsInt == VULKAN_GPU_PLATFORM) { vulkanIdx = i; break; }
        }
        if (vulkanIdx < 0) return false;

        uint ReadVal(AssetTypeValueField outer, int idx)
        {
            var inner = outer[idx];
            if (inner.Children.Count > 0 && inner.Children[0].FieldName == "Array")
                return inner["Array"][0].AsUInt;
            return inner.AsUInt;
        }
        void SetVal(AssetTypeValueField outer, int idx, uint v)
        {
            var inner = outer[idx];
            if (inner.Children.Count > 0 && inner.Children[0].FieldName == "Array")
                inner["Array"][0].AsUInt = v;
            else
                inner.AsUInt = v;
        }

        var offsetsArr = bf["offsets.Array"];
        var compressedLengthsArr = bf["compressedLengths.Array"];
        var decompressedLengthsArr = bf["decompressedLengths.Array"];
        var stageCountsArr = bf["stageCounts.Array"];

        uint vulkanOffset = ReadVal(offsetsArr, vulkanIdx);
        uint vulkanCompressedLen = ReadVal(compressedLengthsArr, vulkanIdx);
        uint vulkanDecompressedLen = ReadVal(decompressedLengthsArr, vulkanIdx);

        var compressedBlob = bf["compressedBlob.Array"].AsByteArray;
        var vulkanSlice = new byte[vulkanCompressedLen];
        Array.Copy(compressedBlob, (int)vulkanOffset, vulkanSlice, 0, (int)vulkanCompressedLen);

        if (vulkanIdx != 0)
        {
            platformsArr[0].AsInt = VULKAN_GPU_PLATFORM;
            SetVal(offsetsArr, 0, vulkanOffset);
            SetVal(compressedLengthsArr, 0, vulkanCompressedLen);
            SetVal(decompressedLengthsArr, 0, vulkanDecompressedLen);
            if (stageCountsArr != null && !stageCountsArr.IsDummy && stageCountsArr.AsArray.size > vulkanIdx)
                stageCountsArr[0].AsUInt = stageCountsArr[vulkanIdx].AsUInt;
        }
        SetVal(offsetsArr, 0, 0);

        void TruncateToOne(AssetTypeValueField arr)
        {
            if (arr == null || arr.IsDummy || arr.Children.Count == 0) return;
            var a = arr.AsArray;
            a.size = 1;
            arr.AsArray = a;
            arr.Children = new List<AssetTypeValueField> { arr.Children[0] };
        }

        TruncateToOne(platformsArr);
        TruncateToOne(offsetsArr);
        TruncateToOne(compressedLengthsArr);
        TruncateToOne(decompressedLengthsArr);
        if (stageCountsArr != null && !stageCountsArr.IsDummy && stageCountsArr.Children.Count > 0)
            TruncateToOne(stageCountsArr);

        bf["compressedBlob.Array"].AsByteArray = vulkanSlice;
        return true;
    }

    static bool TransplantVulkanShader(
        AssetsManager mgr,
        AssetsFileInstance targetAf,
        AssetFileInfo targetInfo,
        string targetFileLeaf,
        Dictionary<string, VulkanShaderEntry> bank,
        out string status)
    {
        var winBf = mgr.GetBaseField(targetAf, targetInfo);
        if (winBf == null) { status = "null"; return false; }

        var winName = winBf["m_ParsedForm"]["m_Name"].AsString;
        if (string.IsNullOrEmpty(winName)) winName = winBf["m_Name"].AsString;

        string lookupName = winName;
        bool isFallback = false;
        if (!bank.TryGetValue($"{targetFileLeaf}|{lookupName}", out var linEntry) &&
            !bank.TryGetValue(lookupName, out linEntry))
        {
            if (FallbackShaderMap.TryGetValue(winName, out var fallbackName) &&
                bank.TryGetValue(fallbackName, out linEntry))
            {
                isFallback = true;
                lookupName = fallbackName;
            }
            else
            {
                status = $"MISSING:{winName}";
                return false;
            }
        }

        // Deserialize the Linux Vulkan shader using the target file's own Shader template
        var template = mgr.GetTemplateBaseField(targetAf, targetInfo);
        using var ms = new MemoryStream(linEntry.SerializedBytes);
        using var reader = new AssetsFileReader(ms);
        var linBf = template.MakeValue(reader);
        if (ms.Position != ms.Length)
            throw new InvalidOperationException($"Shader template mismatch for '{winName}': read {ms.Position}/{ms.Length} bytes");

        // Preserve Windows-specific identity & cross-asset references!
        linBf["m_Name"].AsString = winBf["m_Name"].AsString;
        linBf["m_ParsedForm"]["m_Name"].AsString = winBf["m_ParsedForm"]["m_Name"].AsString;

        // Preserve Windows m_Dependencies, m_NonModifiableTextures, and m_AssetGUID
        CopyField(winBf, linBf, "m_Dependencies");
        CopyField(winBf, linBf, "m_NonModifiableTextures");
        CopyField(winBf, linBf, "m_AssetGUID");

        targetInfo.SetNewData(linBf);
        status = isFallback ? $"FALLBACK:{winName}<-{lookupName}" : $"EXACT:{winName}";
        return true;
    }

    static void CopyField(AssetTypeValueField srcParent, AssetTypeValueField dstParent, string fieldName)
    {
        int dstIdx = dstParent.Children.FindIndex(c => c.FieldName == fieldName);
        int srcIdx = srcParent.Children.FindIndex(c => c.FieldName == fieldName);
        if (dstIdx >= 0 && srcIdx >= 0)
            dstParent.Children[dstIdx] = srcParent.Children[srcIdx];
    }

    // ─── Step 2 helpers ──────────────────────────────────────────────────────

    static void PatchBootConfig(string srcPath, string dstPath)
    {
        if (!File.Exists(srcPath)) return;
        var lines = File.ReadAllLines(srcPath)
            .Select(l => l.StartsWith("gfx-threading-mode=", StringComparison.Ordinal) ? "gfx-threading-mode=4" : l)
            .ToArray();
        File.WriteAllLines(dstPath, lines, new UTF8Encoding(false));
    }

    static void CleanScriptingAssembliesJson(string srcPath, string dstPath)
    {
        if (!File.Exists(srcPath)) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(srcPath));
        var namesEl = doc.RootElement.GetProperty("names");
        var typesEl = doc.RootElement.GetProperty("types");

        // Keep SharpDX.DirectInput.dll (our stub is present); drop the other Windows-only DLLs
        var removeSet = new HashSet<string>(DropManagedDlls, StringComparer.OrdinalIgnoreCase);
        removeSet.Remove("SharpDX.DirectInput.dll");

        var keptNames = new List<string>();
        var keptTypes = new List<int>();
        int removed = 0;
        int count = namesEl.GetArrayLength();
        for (int i = 0; i < count; i++)
        {
            var n = namesEl[i].GetString()!;
            if (removeSet.Contains(n))
            {
                removed++;
                continue;
            }
            keptNames.Add(n);
            keptTypes.Add(typesEl[i].GetInt32());
        }

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WritePropertyName("names");
            w.WriteStartArray();
            foreach (var n in keptNames) w.WriteStringValue(n);
            w.WriteEndArray();
            w.WritePropertyName("types");
            w.WriteStartArray();
            foreach (var t in keptTypes) w.WriteNumberValue(t);
            w.WriteEndArray();
            w.WriteEndObject();
        }
        File.WriteAllBytes(dstPath, ms.ToArray());
        Console.WriteLine($"      ScriptingAssemblies.json: kept {keptNames.Count}, removed {removed} Windows-only entries.");
    }

    // ─── Step 3: Clean Managed/ + install SharpDX stub + patch Assembly-CSharp ─

    static void ConvertManaged(string winManaged, string outManaged, string stubDll)
    {
        int copied = 0, dropped = 0;
        foreach (var file in Directory.GetFiles(winManaged, "*.dll"))
        {
            var name = Path.GetFileName(file);
            if (DropManagedDlls.Contains(name))
            {
                dropped++;
                continue;
            }
            File.Copy(file, Path.Combine(outManaged, name), true);
            copied++;
        }

        // Install pure-mscorlib SharpDX.DirectInput.dll stub
        File.Copy(stubDll, Path.Combine(outManaged, "SharpDX.DirectInput.dll"), true);
        Console.WriteLine($"      Copied {copied} DLLs, dropped {dropped} Windows-only/facade DLLs, installed SharpDX.DirectInput.dll stub.");

        // Patch Assembly-CSharp.dll:
        //  1) Clear PublicKeyToken on SharpDX.DirectInput ref so it binds to our unsigned stub
        //  2) Neutralize desktop-only Unity.InputSystem HID type checks (DualSenseGamepadHID,
        //     SwitchProControllerHID) which are compiled out of Android's Unity.InputSystem.dll
        var acsPath = Path.Combine(outManaged, "Assembly-CSharp.dll");
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(outManaged);

        var tempAcs = acsPath + ".patched";
        using (var asm = AssemblyDefinition.ReadAssembly(acsPath, new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false }))
        {
            var sdxRef = asm.MainModule.AssemblyReferences.FirstOrDefault(r =>
                r.Name.Equals("SharpDX.DirectInput", StringComparison.OrdinalIgnoreCase));
            if (sdxRef != null)
            {
                sdxRef.PublicKeyToken = Array.Empty<byte>();
                sdxRef.PublicKey = Array.Empty<byte>();
                sdxRef.HasPublicKey = false;
                Console.WriteLine($"      Patched Assembly-CSharp.dll ref: {sdxRef.FullName}");
            }

            int hidPatched = 0;
            foreach (var t in asm.MainModule.GetTypes())
            foreach (var m in t.Methods)
            {
                if (!m.HasBody) continue;
                var il = m.Body.GetILProcessor();
                var hits = m.Body.Instructions.Where(i =>
                    i.OpCode == OpCodes.Isinst &&
                    i.Operand is TypeReference tr &&
                    (tr.FullName == "UnityEngine.InputSystem.DualShock.DualSenseGamepadHID" ||
                     tr.FullName == "UnityEngine.InputSystem.Switch.SwitchProControllerHID")).ToList();
                foreach (var ins in hits)
                {
                    ins.OpCode = OpCodes.Pop;
                    ins.Operand = null;
                    il.InsertAfter(ins, il.Create(OpCodes.Ldnull));
                    hidPatched++;
                }
            }
            Console.WriteLine($"      Patched {hidPatched} desktop-only InputSystem HID isinst check(s) in Assembly-CSharp.dll.");
            asm.Write(tempAcs);
        }
        File.Delete(acsPath);
        File.Move(tempAcs, acsPath);

        // Patch UnityEngine.UI.dll: remove RectTransform.set_sendChildDimensionsChange (added in
        // Unity 6000.0.55f1+, absent in the Android player's 6000.0.52f1 UnityEngine.CoreModule.dll).
        var uiPath = Path.Combine(outManaged, "UnityEngine.UI.dll");
        if (File.Exists(uiPath))
        {
            var tempUi = uiPath + ".patched";
            int uiPatched = 0;
            using (var uiAsm = AssemblyDefinition.ReadAssembly(uiPath, new ReaderParameters { AssemblyResolver = resolver, ReadSymbols = false }))
            {
                foreach (var t in uiAsm.MainModule.GetTypes())
                foreach (var m in t.Methods)
                {
                    if (!m.HasBody) continue;
                    var il = m.Body.GetILProcessor();
                    var hits = m.Body.Instructions.Where(i =>
                        (i.OpCode == OpCodes.Callvirt || i.OpCode == OpCodes.Call) &&
                        i.Operand is MethodReference mr &&
                        mr.DeclaringType?.FullName == "UnityEngine.RectTransform" &&
                        mr.Name == "set_sendChildDimensionsChange").ToList();
                    foreach (var ins in hits)
                    {
                        ins.OpCode = OpCodes.Pop;
                        ins.Operand = null;
                        il.InsertAfter(ins, il.Create(OpCodes.Pop));
                        uiPatched++;
                    }
                }
                uiAsm.Write(tempUi);
            }
            File.Delete(uiPath);
            File.Move(tempUi, uiPath);
            Console.WriteLine($"      Patched {uiPatched} RectTransform.set_sendChildDimensionsChange call(s) in UnityEngine.UI.dll.");
        }

        // Verify ALL SharpDX.DirectInput references in Assembly-CSharp.dll resolve cleanly against our stub!
        using (var verifyAsm = AssemblyDefinition.ReadAssembly(acsPath, new ReaderParameters { AssemblyResolver = resolver }))
        {
            int resolvedMembers = 0;
            foreach (var mr in verifyAsm.MainModule.GetMemberReferences())
            {
                if (mr.DeclaringType?.Scope?.Name == "SharpDX.DirectInput")
                {
                    var resolved = mr.Resolve();
                    if (resolved == null)
                        throw new InvalidOperationException($"Failed to resolve SharpDX.DirectInput member: {mr.FullName}");
                    resolvedMembers++;
                }
            }
            Console.WriteLine($"      Verified {resolvedMembers} SharpDX.DirectInput member ref(s) resolve cleanly against stub.");
        }
    }

    // ─── Step 4: Top-level serialized files ──────────────────────────────────

    static void ConvertTopLevelAssets(
        string winData,
        string linData,
        string outData,
        Dictionary<string, VulkanShaderEntry> bank,
        string unityVersion)
    {
        // Extract raw 6000.0.50f1/52f1-compatible PlayerSettings (pid=1) and PhysicsManager (pid=10)
        // from Linux globalgamemanagers — Unity 6000.0.61f1 changed both structs' binary layout,
        // which causes Unity 6000.0.52f1 to abort with "[Position out of bounds!]" on launch.
        byte[]? linPlayerSettings = null;
        byte[]? linPhysicsManager = null;
        var linGgmPath = Path.Combine(linData, "globalgamemanagers");
        if (File.Exists(linGgmPath))
        {
            var lmgr = new AssetsManager();
            lmgr.LoadClassPackage(ClassDataPath);
            var laf = lmgr.LoadAssetsFile(linGgmPath);
            var lr = laf.file.Reader;
            var ps = laf.file.GetAssetInfo(1);
            if (ps != null)
            {
                lr.Position = ps.GetAbsoluteByteOffset(laf.file);
                linPlayerSettings = lr.ReadBytes((int)ps.ByteSize);
                // Zero Linux-specific m_UnitySplashLogo PPtr (file=1, path=5346) so it never points at a mismatched asset
                byte[] splashNeedle = { 0x01, 0x00, 0x00, 0x00, 0xE2, 0x14, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
                for (int i = 0; i <= linPlayerSettings.Length - splashNeedle.Length; i++)
                {
                    bool match = true;
                    for (int j = 0; j < splashNeedle.Length; j++)
                        if (linPlayerSettings[i + j] != splashNeedle[j]) { match = false; break; }
                    if (match) Array.Clear(linPlayerSettings, i, splashNeedle.Length);
                }
            }
            var pm = laf.file.GetAssetInfo(10);
            if (pm != null)
            {
                lr.Position = pm.GetAbsoluteByteOffset(laf.file);
                linPhysicsManager = lr.ReadBytes((int)pm.ByteSize);
            }
            lmgr.UnloadAll();
        }

        var files = new[]
        {
            ("globalgamemanagers", false, true),
            ("level0", false, false),
            ("globalgamemanagers.assets", true, false),
            ("resources.assets", true, false),
            ("sharedassets0.assets", false, false),
            (Path.Combine("Resources", "unity_builtin_extra"), true, false),
        };

        foreach (var (rel, hasShaders, isGgm) in files)
        {
            var src = Path.Combine(winData, rel);
            var dst = Path.Combine(outData, rel);
            if (!File.Exists(src)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            var mgr = new AssetsManager();
            mgr.LoadClassPackage(ClassDataPath);
            var af = mgr.LoadAssetsFile(src);
            mgr.LoadClassDatabaseFromPackage(af.file.Metadata.UnityVersion);

            int exact = 0, fallback = 0;
            if (hasShaders)
            {
                foreach (var s in af.file.GetAssetsOfType(AssetClassID.Shader))
                {
                    if (!TransplantVulkanShader(mgr, af, s, Path.GetFileName(rel), bank, out var st))
                        throw new InvalidOperationException($"Top-level shader transplant failed in {rel}: {st}");
                    if (st.StartsWith("FALLBACK:"))
                    {
                        fallback++;
                        Console.WriteLine($"      [{rel}] {st}");
                    }
                    else exact++;
                }
            }

            if (isGgm)
            {
                if (linPlayerSettings != null) af.file.GetAssetInfo(1)?.SetNewData(linPlayerSettings);
                if (linPhysicsManager != null) af.file.GetAssetInfo(10)?.SetNewData(linPhysicsManager);

                // Set BuildSettings.m_GraphicsAPIs = [21] (Vulkan) and BuildSettings.m_Version = unityVersion
                var bsInfo = af.file.GetAssetsOfType(AssetClassID.BuildSettings).FirstOrDefault();
                if (bsInfo != null)
                {
                    var bs = mgr.GetBaseField(af, bsInfo);
                    bs["m_Version"].AsString = unityVersion;
                    var arr = bs["m_GraphicsAPIs"]["Array"];
                    arr.Children.Clear();
                    var el = ValueBuilder.DefaultValueFieldFromArrayTemplate(arr);
                    el.AsInt = 21; // Vulkan
                    arr.Children.Add(el);
                    bsInfo.SetNewData(bs);
                }
            }

            af.file.Metadata.UnityVersion = unityVersion;
            af.file.Metadata.TargetPlatform = ANDROID_BUILD_TARGET;

            using (var fs = File.Create(dst))
            using (var writer = new AssetsFileWriter(fs))
                af.file.Write(writer);

            mgr.UnloadAll();
            Console.WriteLine($"      {rel}: version→{unityVersion}, target→Android(13), shaders={exact} exact + {fallback} fallback");
        }
    }

    // ─── Step 5: StreamingAssets metadata & catalog.bin ──────────────────────

    static void ConvertStreamingAssetsMeta(string winSA, string outSA, string contentRoot)
    {
        // Copy non-aa files under StreamingAssets if any
        foreach (var f in Directory.GetFiles(winSA, "*", SearchOption.TopDirectoryOnly))
            File.Copy(f, Path.Combine(outSA, Path.GetFileName(f)), true);

        var winAa = Path.Combine(winSA, "aa");
        var outAa = Path.Combine(outSA, "aa");
        Directory.CreateDirectory(outAa);

        foreach (var name in new[] { "settings.json", "catalog.hash" })
        {
            var src = Path.Combine(winAa, name);
            if (File.Exists(src)) File.Copy(src, Path.Combine(outAa, name), true);
        }

        // Copy AddressablesLink if present
        var winLink = Path.Combine(winAa, "AddressablesLink");
        if (Directory.Exists(winLink))
        {
            var outLink = Path.Combine(outAa, "AddressablesLink");
            Directory.CreateDirectory(outLink);
            foreach (var f in Directory.GetFiles(winLink, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(winLink, f);
                var dst = Path.Combine(outLink, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(f, dst, true);
            }
        }

        // Patch catalog.bin: replace {UnityEngine.AddressableAssets.Addressables.RuntimePath} + convert '\' to '/'
        PatchWindowsCatalogBin(
            Path.Combine(winAa, "catalog.bin"),
            Path.Combine(outAa, "catalog.bin"),
            contentRoot);
    }

    static void PatchWindowsCatalogBin(string inPath, string outPath, string newRoot)
    {
        const string Token = "{UnityEngine.AddressableAssets.Addressables.RuntimePath}";
        var bytes = File.ReadAllBytes(inPath);
        var tokenBytes = Encoding.ASCII.GetBytes(Token);

        newRoot = newRoot.TrimEnd('/');
        var rootBytes = Encoding.ASCII.GetBytes(newRoot);
        if (rootBytes.Length > tokenBytes.Length)
            throw new InvalidOperationException($"Content root '{newRoot}' ({rootBytes.Length}B) exceeds token length ({tokenBytes.Length}B).");

        var replacement = new byte[tokenBytes.Length];
        Array.Copy(rootBytes, replacement, rootBytes.Length);
        for (int i = rootBytes.Length; i < replacement.Length; i++)
            replacement[i] = (byte)'/';

        int hits = 0;
        int slashesFixed = 0;

        for (int i = 0; i + tokenBytes.Length <= bytes.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < tokenBytes.Length; j++)
            {
                if (bytes[i + j] != tokenBytes[j]) { match = false; break; }
            }
            if (!match) continue;

            if (i < 4) throw new InvalidOperationException($"Token at 0x{i:x} has no length prefix");
            int declaredLen = BitConverter.ToInt32(bytes, i - 4);
            if (declaredLen < tokenBytes.Length || declaredLen > 1024 || i + declaredLen > bytes.Length)
                throw new InvalidOperationException($"Unexpected string length prefix {declaredLen} at 0x{i:x}");

            // Replace token prefix with padded POSIX content root (exact same 56 bytes)
            Array.Copy(replacement, 0, bytes, i, replacement.Length);

            // Convert every '\' in the rest of this length-prefixed path string to '/'
            for (int k = i + tokenBytes.Length; k < i + declaredLen; k++)
            {
                if (bytes[k] == (byte)'\\')
                {
                    bytes[k] = (byte)'/';
                    slashesFixed++;
                }
            }
            hits++;
            i += declaredLen - 1;
        }

        if (hits == 0)
            throw new InvalidOperationException("No RuntimePath tokens found in catalog.bin!");

        File.WriteAllBytes(outPath, bytes);
        Console.WriteLine($"      catalog.bin: patched {hits} path entries, converted {slashesFixed} backslashes to '/', size unchanged ({bytes.Length} bytes).");
    }

    // ─── Step 6: Convert all Addressables bundles in parallel ────────────────

    static void ConvertBundles(string winBundlesDir, string outBundlesDir, Dictionary<string, VulkanShaderEntry> bank)
    {
        var inputs = Directory.GetFiles(winBundlesDir, "*.bundle", SearchOption.AllDirectories);
        Console.WriteLine($"      Processing {inputs.Length} bundle(s) across {Environment.ProcessorCount} threads...");

        int done = 0, skipped = 0, failed = 0;
        int exactShaders = 0, fallbackShaders = 0;
        var fallbackLog = new ConcurrentBag<string>();
        var errors = new ConcurrentBag<string>();
        var sw = Stopwatch.StartNew();

        Parallel.ForEach(inputs, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, input =>
        {
            var rel = Path.GetRelativePath(winBundlesDir, input);
            var output = Path.Combine(outBundlesDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);

            if (File.Exists(output) && new FileInfo(output).Length > 0)
            {
                Interlocked.Increment(ref skipped);
            }
            else
            {
                try
                {
                    var mgr = new AssetsManager();
                    mgr.LoadClassPackage(ClassDataPath);
                    var bundle = mgr.LoadBundleFile(input, true);
                    mgr.LoadClassDatabaseFromPackage(bundle.file.Header.EngineVersion);

                    foreach (var dirInfo in bundle.file.BlockAndDirInfo.DirectoryInfos)
                    {
                        if ((dirInfo.Flags & 4) == 0) continue;
                        var af = mgr.LoadAssetsFileFromBundle(bundle, dirInfo.Name);

                        foreach (var s in af.file.GetAssetsOfType(AssetClassID.Shader))
                        {
                            if (!TransplantVulkanShader(mgr, af, s, Path.GetFileName(input), bank, out var st))
                                throw new InvalidOperationException($"Shader transplant failed: {st}");
                            if (st.StartsWith("FALLBACK:"))
                            {
                                Interlocked.Increment(ref fallbackShaders);
                                fallbackLog.Add($"{rel}: {st}");
                            }
                            else
                            {
                                Interlocked.Increment(ref exactShaders);
                            }
                        }

                        af.file.Metadata.TargetPlatform = ANDROID_BUILD_TARGET;
                        dirInfo.SetNewData(af.file);
                    }

                    var tmp = output + ".tmp";
                    using (var fs = File.Create(tmp))
                    using (var writer = new AssetsFileWriter(fs))
                        bundle.file.Write(writer);
                    mgr.UnloadAll();
                    if (File.Exists(output)) File.Delete(output);
                    File.Move(tmp, output);
                    Interlocked.Increment(ref done);
                }
                catch (Exception e)
                {
                    Interlocked.Increment(ref failed);
                    errors.Add($"{rel}: {e.Message}");
                }
            }

            int n = done + skipped + failed;
            if (n % 250 == 0 || n == inputs.Length)
                Console.WriteLine($"      {n} / {inputs.Length} bundles ({sw.Elapsed.TotalSeconds:N0}s)");
        });

        Console.WriteLine($"      Bundles: {done} converted, {skipped} skipped, {failed} failed. Shaders: {exactShaders} exact + {fallbackShaders} fallback.");
        foreach (var fb in fallbackLog.OrderBy(x => x)) Console.WriteLine($"        [fallback] {fb}");
        if (failed > 0)
        {
            foreach (var e in errors.Take(20)) Console.Error.WriteLine($"        ✗ {e}");
            throw new InvalidOperationException($"{failed} bundle(s) failed conversion.");
        }
    }

    // ─── Post-conversion verification ────────────────────────────────────────

    static int VerifyOutput(string outRoot, string outData)
    {
        int issues = 0;

        // 1. Check UnityPlayer.so present & no UnityPlayer.dll
        if (!File.Exists(Path.Combine(outRoot, "UnityPlayer.so"))) { Console.Error.WriteLine("  ✗ Missing UnityPlayer.so"); issues++; }
        if (File.Exists(Path.Combine(outRoot, "UnityPlayer.dll"))) { Console.Error.WriteLine("  ✗ UnityPlayer.dll should not exist"); issues++; }

        // 2. Check no conflicting Managed DLLs
        var outManaged = Path.Combine(outData, "Managed");
        var badDlls = Directory.GetFiles(outManaged, "*.dll")
            .Select(Path.GetFileName)
            .Where(n => DropManagedDlls.Contains(n!) && !n!.Equals("SharpDX.DirectInput.dll", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (badDlls.Count > 0) { Console.Error.WriteLine($"  ✗ Conflicting DLLs still present: {string.Join(", ", badDlls)}"); issues++; }

        // 3. Check catalog.bin has 0 remaining RuntimePath tokens
        var catBytes = File.ReadAllBytes(Path.Combine(outData, "StreamingAssets", "aa", "catalog.bin"));
        if (Encoding.ASCII.GetString(catBytes).Contains("{UnityEngine.AddressableAssets.Addressables.RuntimePath}"))
        {
            Console.Error.WriteLine("  ✗ catalog.bin still contains unpatched RuntimePath token!");
            issues++;
        }

        // 4. Verify EVERY shader in top-level files + bundles has platforms == [18] (Vulkan)
        int totalVerifiedShaders = 0;
        int nonVulkan = 0;
        int wrongTarget = 0;

        foreach (var rel in new[] { "globalgamemanagers.assets", "resources.assets", "sharedassets0.assets", Path.Combine("Resources", "unity_builtin_extra") })
        {
            var full = Path.Combine(outData, rel);
            if (!File.Exists(full)) continue;
            var mgr = new AssetsManager();
            mgr.LoadClassPackage(ClassDataPath);
            var af = mgr.LoadAssetsFile(full);
            mgr.LoadClassDatabaseFromPackage(af.file.Metadata.UnityVersion);
            if (af.file.Metadata.TargetPlatform != ANDROID_BUILD_TARGET) wrongTarget++;
            foreach (var s in af.file.GetAssetsOfType(AssetClassID.Shader))
            {
                var bf = mgr.GetBaseField(af, s);
                var plats = bf["platforms.Array"];
                totalVerifiedShaders++;
                if (plats.AsArray.size != 1 || plats[0].AsInt != VULKAN_GPU_PLATFORM)
                {
                    nonVulkan++;
                    Console.Error.WriteLine($"  ✗ Non-Vulkan shader in {rel}: {bf["m_ParsedForm"]["m_Name"].AsString}");
                }
            }
            mgr.UnloadAll();
        }

        // Verify all bundles with shaders (and sample / check all 2226 target platforms!)
        var bundles = Directory.GetFiles(Path.Combine(outData, "StreamingAssets", "aa"), "*.bundle", SearchOption.AllDirectories);
        Parallel.ForEach(bundles, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, bp =>
        {
            var mgr = new AssetsManager();
            mgr.LoadClassPackage(ClassDataPath);
            var bf = mgr.LoadBundleFile(bp, true);
            mgr.LoadClassDatabaseFromPackage(bf.file.Header.EngineVersion);
            foreach (var d in bf.file.BlockAndDirInfo.DirectoryInfos)
            {
                if ((d.Flags & 4) == 0) continue;
                var af = mgr.LoadAssetsFileFromBundle(bf, d.Name);
                if (af.file.Metadata.TargetPlatform != ANDROID_BUILD_TARGET)
                    Interlocked.Increment(ref wrongTarget);
                foreach (var s in af.file.GetAssetsOfType(AssetClassID.Shader))
                {
                    var sbf = mgr.GetBaseField(af, s);
                    var plats = sbf["platforms.Array"];
                    Interlocked.Increment(ref totalVerifiedShaders);
                    if (plats.AsArray.size != 1 || plats[0].AsInt != VULKAN_GPU_PLATFORM)
                    {
                        Interlocked.Increment(ref nonVulkan);
                        Console.Error.WriteLine($"  ✗ Non-Vulkan shader in {Path.GetFileName(bp)}: {sbf["m_ParsedForm"]["m_Name"].AsString}");
                    }
                }
            }
            mgr.UnloadAll();
        });

        Console.WriteLine($"      Verified {bundles.Length} bundles + top-level files: {totalVerifiedShaders} shaders (non-Vulkan={nonVulkan}, wrongTarget={wrongTarget}).");
        if (nonVulkan > 0 || wrongTarget > 0) issues++;

        if (issues == 0) Console.WriteLine("      ✓ ALL VERIFICATION CHECKS PASSED!");
        return issues == 0 ? 0 : 1;
    }
}
