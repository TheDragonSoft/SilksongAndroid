using AssetsTools.NET;
using AssetsTools.NET.Extra;
using System.Runtime.InteropServices;

namespace BundleSurgery;

internal enum AstcMode
{
    Off,
    Quality,      // ASTC 4x4 everywhere (4x less VRAM/BW than RGBA32, near-lossless)
    Balanced,     // ASTC 4x4 for hero/UI/<512, ASTC 5x5 for world atlases (6.25x less VRAM/BW)
    Performance,  // ASTC 4x4 for hero/UI/<512, ASTC 6x6 for world atlases (9x less VRAM/BW)
}

internal readonly struct AstcStats
{
    public int Transcoded { get; init; }
    public long BytesBeforeVram { get; init; }
    public long BytesAfterVram { get; init; }
}

internal static class TextureOptimizer
{
    // UnityEngine.TextureFormat IDs (verified against Unity 6000.0 CoreModule).
    private const int FMT_RGBA32   = 4;
    private const int FMT_DXT1     = 10;
    private const int FMT_DXT5     = 12;
    private const int FMT_BC7      = 25;
    private const int FMT_ASTC_4x4 = 48;
    private const int FMT_ASTC_5x5 = 49;
    private const int FMT_ASTC_6x6 = 50;
    private const int FMT_ASTC_8x8 = 51;

    // Non-Texture2D Unity asset classes that may reference a bundle's .resS file.
    private static readonly HashSet<int> StreamedOtherClassIds = new()
    {
        (int)AssetClassID.Mesh,            // 43
        (int)AssetClassID.AudioClip,       // 83
        (int)AssetClassID.Cubemap,         // 89
        (int)AssetClassID.Texture3D,       // 117
        (int)AssetClassID.Texture2DArray,  // 187
        329,                               // VideoClip
    };

    // Bounds peak memory to one large texture bundle at a time while libtexopt.so
    // saturates all CPU cores internally with ARM64 NEON threads.
    private static readonly SemaphoreSlim TranscodeGate = new(1, 1);

    private static readonly Lazy<bool> NativeReady = new(() =>
    {
        try
        {
            return texopt_version() >= 1;
        }
        catch (DllNotFoundException)
        {
            return false;
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    });

    public static bool IsNativeAvailable => NativeReady.Value;

    [DllImport("texopt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int texopt_version();

    [DllImport("texopt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int texopt_astc_size(
        int width, int height, int blockX, int blockY, int mipCount);

    [DllImport("texopt", CallingConvention = CallingConvention.Cdecl)]
    private static extern int texopt_transcode_to_astc(
        int srcUnityFmt,
        int width,
        int height,
        int isSrgb,
        byte[] srcData,
        int srcSize,
        int blockX,
        int blockY,
        int srcMips,
        int genMips,
        int quality,
        byte[] dstData,
        int dstCapacity,
        out int outSize,
        out int outMips);

    public static AstcMode ParseMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        null or "" or "off" or "none" or "0" or "false" => AstcMode.Off,
        "quality" or "4x4" or "high" => AstcMode.Quality,
        "performance" or "perf" or "6x6" or "fast" => AstcMode.Performance,
        "balanced" or "5x5" or "default" or "on" or "1" or "true" => AstcMode.Balanced,
        _ => AstcMode.Balanced,
    };

    private static bool IsEligibleSourceFormat(int fmt) =>
        fmt == FMT_BC7 || fmt == FMT_DXT5 || fmt == FMT_DXT1;

    private static (int bx, int by, int unityFmt) PickAstcTarget(
        string bundleFileName, string texName, int width, int height, AstcMode mode)
    {
        if (mode == AstcMode.Quality)
            return (4, 4, FMT_ASTC_4x4);

        // Keep Hornet sprites, UI/HUD/fonts, and small (<512) textures crisp at 4x4.
        bool keepCrisp =
            width < 512 || height < 512 ||
            bundleFileName.StartsWith("herocollections", StringComparison.OrdinalIgnoreCase) ||
            bundleFileName.Contains("ui", StringComparison.OrdinalIgnoreCase) ||
            bundleFileName.Contains("font", StringComparison.OrdinalIgnoreCase) ||
            bundleFileName.Contains("hud", StringComparison.OrdinalIgnoreCase) ||
            bundleFileName.Contains("menu", StringComparison.OrdinalIgnoreCase) ||
            texName.Contains("font", StringComparison.OrdinalIgnoreCase) ||
            texName.Contains("sdf", StringComparison.OrdinalIgnoreCase);

        if (keepCrisp)
            return (4, 4, FMT_ASTC_4x4);

        return mode == AstcMode.Performance
            ? (6, 6, FMT_ASTC_6x6)
            : (5, 5, FMT_ASTC_5x5);
    }

    private static string ExtractResName(string? streamPath)
    {
        if (string.IsNullOrEmpty(streamPath)) return string.Empty;
        int slash = streamPath.LastIndexOf('/');
        return slash >= 0 ? streamPath[(slash + 1)..] : streamPath;
    }

    private static long EstimateRgba32Bytes(int width, int height, int mips)
    {
        long total = 0;
        int w = width, h = height;
        for (int m = 0; m < Math.Max(1, mips); m++)
        {
            total += (long)w * h * 4L;
            w = Math.Max(1, w >> 1);
            h = Math.Max(1, h >> 1);
        }
        return total;
    }

    private sealed class ResEntry
    {
        public required AssetFileInfo Info;
        public required AssetTypeValueField BaseField;
        public required bool IsTexture;
        public required ulong OrigOffset;
        public required uint OrigSize;
        public bool ShouldTranscode;
        public int SrcFormat;
        public int Width;
        public int Height;
        public int MipCount;
        public int IsSrgb;
        public int BlockX;
        public int BlockY;
        public int TargetFormat;
    }

    /// <summary>
    /// Transcodes eligible desktop BC7/DXT Texture2D assets in a single inner
    /// AssetsFile of an already-loaded UnityFS bundle into hardware ASTC.
    /// Returns true if any texture (and/or its backing .resS) was modified.
    /// </summary>
    public static bool OptimizeAssetsFile(
        AssetsManager manager,
        BundleFileInstance bundle,
        AssetsFileInstance afile,
        string bundleFileName,
        AstcMode mode,
        out AstcStats stats)
    {
        stats = default;
        if (mode == AstcMode.Off || !IsNativeAvailable)
            return false;

        var texAssets = afile.file.GetAssetsOfType(AssetClassID.Texture2D);
        if (texAssets.Count == 0)
            return false;

        // Fast pre-scan: collect Texture2D base fields and check if any texture is
        // actually eligible for transcoding before reading any .resS payload.
        var resDirByName = new Dictionary<string, AssetBundleDirectoryInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in bundle.file.BlockAndDirInfo.DirectoryInfos)
        {
            if ((d.Flags & 4) == 0 && d.Name.EndsWith(".resS", StringComparison.OrdinalIgnoreCase))
                resDirByName[d.Name] = d;
        }

        var inlineCandidates = new List<(AssetFileInfo info, AssetTypeValueField bf, int fmt, int w, int h, int mips, int srgb, int bx, int by, int dstFmt)>();
        var byResFile = new Dictionary<string, List<ResEntry>>(StringComparer.OrdinalIgnoreCase);
        var resNeedsRewrite = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var resBlocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in texAssets)
        {
            var bf = manager.GetBaseField(afile, info);
            if (bf == null) continue;

            int fmt = bf["m_TextureFormat"].AsInt;
            int w = bf["m_Width"].AsInt;
            int h = bf["m_Height"].AsInt;
            int mips = Math.Max(1, bf["m_MipCount"].AsInt);
            bool isReadable = bf["m_IsReadable"].AsBool;
            int imageCount = bf["m_ImageCount"].AsInt;
            int dimension = bf["m_TextureDimension"].AsInt;
            int colorSpace = bf["m_ColorSpace"].AsInt;
            string texName = bf["m_Name"].AsString ?? string.Empty;

            var streamData = bf["m_StreamData"];
            ulong sOff = streamData["offset"].AsULong;
            uint sSize = streamData["size"].AsUInt;
            string sPath = streamData["path"].AsString ?? string.Empty;
            string resName = ExtractResName(sPath);

            bool eligible =
                IsEligibleSourceFormat(fmt) &&
                !isReadable &&
                w >= 64 && h >= 64 &&
                imageCount == 1 &&
                dimension == 2;

            var (bx, by, dstFmt) = eligible
                ? PickAstcTarget(bundleFileName, texName, w, h, mode)
                : (4, 4, FMT_ASTC_4x4);

            if (sSize > 0 && !string.IsNullOrEmpty(resName))
            {
                if (!Program.IsRoundTripExact(afile.file, info, bf, out _))
                {
                    resBlocked.Add(resName);
                    continue;
                }
                if (!byResFile.TryGetValue(resName, out var list))
                {
                    list = new List<ResEntry>();
                    byResFile[resName] = list;
                }
                list.Add(new ResEntry
                {
                    Info = info,
                    BaseField = bf,
                    IsTexture = true,
                    OrigOffset = sOff,
                    OrigSize = sSize,
                    ShouldTranscode = eligible && resDirByName.ContainsKey(resName),
                    SrcFormat = fmt,
                    Width = w,
                    Height = h,
                    MipCount = mips,
                    IsSrgb = colorSpace == 1 ? 1 : 0,
                    BlockX = bx,
                    BlockY = by,
                    TargetFormat = dstFmt,
                });
                if (eligible && resDirByName.ContainsKey(resName))
                    resNeedsRewrite.Add(resName);
            }
            else if (eligible)
            {
                var imgField = bf["image data"];
                if (imgField != null && !imgField.IsDummy && imgField.AsByteArray is { Length: > 0 } &&
                    Program.IsRoundTripExact(afile.file, info, bf, out _))
                {
                    inlineCandidates.Add((info, bf, fmt, w, h, mips, colorSpace == 1 ? 1 : 0, bx, by, dstFmt));
                }
            }
        }

        resNeedsRewrite.ExceptWith(resBlocked);
        if (inlineCandidates.Count == 0 && resNeedsRewrite.Count == 0)
            return false;

        // Check for any non-Texture2D assets referencing a .resS we plan to rebuild,
        // so their byte slices are copied verbatim with updated offsets.
        if (resNeedsRewrite.Count > 0)
        {
            foreach (var info in afile.file.AssetInfos)
            {
                if (!StreamedOtherClassIds.Contains(info.TypeId))
                    continue;
                var bf = manager.GetBaseField(afile, info);
                if (bf == null)
                {
                    // Cannot inspect a potential .resS consumer safely; abort .resS rewrites for this file.
                    resNeedsRewrite.Clear();
                    break;
                }
                var sd = bf["m_StreamData"];
                if (sd == null || sd.IsDummy) continue;
                uint sz = sd["size"].AsUInt;
                if (sz == 0) continue;
                string resName = ExtractResName(sd["path"].AsString);
                if (!resNeedsRewrite.Contains(resName)) continue;
                if (!Program.IsRoundTripExact(afile.file, info, bf, out _))
                {
                    resNeedsRewrite.Remove(resName);
                    continue;
                }

                byResFile[resName].Add(new ResEntry
                {
                    Info = info,
                    BaseField = bf,
                    IsTexture = false,
                    OrigOffset = sd["offset"].AsULong,
                    OrigSize = sz,
                    ShouldTranscode = false,
                });
            }
        }

        if (inlineCandidates.Count == 0 && resNeedsRewrite.Count == 0)
            return false;

        int transcoded = 0;
        long bytesBefore = 0;
        long bytesAfter = 0;
        bool anyChange = false;

        TranscodeGate.Wait();
        try
        {
            // 1. Inline Texture2D assets (stored directly inside the serialized asset).
            foreach (var item in inlineCandidates)
            {
                var srcBytes = item.bf["image data"].AsByteArray;
                int dstCap = texopt_astc_size(item.w, item.h, item.bx, item.by, item.mips);
                if (dstCap <= 0) continue;
                var dstBytes = new byte[dstCap];
                int rc = texopt_transcode_to_astc(
                    item.fmt, item.w, item.h, item.srgb,
                    srcBytes, srcBytes.Length,
                    item.bx, item.by, item.mips,
                    genMips: 1, quality: 0,
                    dstBytes, dstBytes.Length,
                    out int outSize, out int outMips);
                if (rc != 0 || outSize <= 0) continue;

                if (outSize != dstBytes.Length)
                    Array.Resize(ref dstBytes, outSize);

                item.bf["m_TextureFormat"].AsInt = item.dstFmt;
                item.bf["m_MipCount"].AsInt = outMips;
                item.bf["m_CompleteImageSize"].AsUInt = (uint)outSize;
                item.bf["image data"].AsByteArray = dstBytes;
                item.info.SetNewData(item.bf);

                transcoded++;
                bytesBefore += EstimateRgba32Bytes(item.w, item.h, item.mips);
                bytesAfter += outSize;
                anyChange = true;
            }

            // 2. Streamed .resS Texture2D assets (the vast majority of Silksong's atlases).
            foreach (var resName in resNeedsRewrite)
            {
                if (!resDirByName.TryGetValue(resName, out var resDir)) continue;
                var entries = byResFile[resName];
                if (entries.Count == 0) continue;

                byte[] origRes = BundleHelper.LoadAssetDataFromBundle(bundle.file, resDir.Name);
                if (origRes == null || origRes.Length == 0) continue;

                // Validate every entry's original bounds before modifying anything.
                bool boundsOk = true;
                foreach (var e in entries)
                {
                    if (e.OrigOffset > (ulong)origRes.Length ||
                        e.OrigSize > (ulong)origRes.Length - e.OrigOffset)
                    {
                        boundsOk = false;
                        break;
                    }
                }
                if (!boundsOk) continue;

                // Sort by original offset for clean sequential layout.
                entries.Sort((a, b) => a.OrigOffset.CompareTo(b.OrigOffset));

                using var newRes = new MemoryStream(origRes.Length);
                int resTranscoded = 0;
                var pendingWrites = new List<(ResEntry entry, ulong newOffset, uint newSize, bool transcoded, int newMips)>(entries.Count);

                foreach (var e in entries)
                {
                    // 16-byte align every slice in .resS.
                    long pad = (16 - (newRes.Position & 15)) & 15;
                    for (long p = 0; p < pad; p++) newRes.WriteByte(0);

                    ulong newOff = (ulong)newRes.Position;
                    bool didTranscode = false;
                    uint newSz = e.OrigSize;
                    int newMips = e.MipCount;

                    if (e.ShouldTranscode)
                    {
                        int dstCap = texopt_astc_size(e.Width, e.Height, e.BlockX, e.BlockY, e.MipCount);
                        if (dstCap > 0)
                        {
                            // Copy just this texture's compressed slice (BC7 is at most ~32 MB for 4Kx8K).
                            var srcSlice = new byte[e.OrigSize];
                            Buffer.BlockCopy(origRes, (int)e.OrigOffset, srcSlice, 0, (int)e.OrigSize);
                            var dstBytes = new byte[dstCap];

                            int rc = texopt_transcode_to_astc(
                                e.SrcFormat, e.Width, e.Height, e.IsSrgb,
                                srcSlice, srcSlice.Length,
                                e.BlockX, e.BlockY, e.MipCount,
                                genMips: 1, quality: 0,
                                dstBytes, dstBytes.Length,
                                out int outSize, out int outMips);

                            if (rc == 0 && outSize > 0)
                            {
                                newRes.Write(dstBytes, 0, outSize);
                                newSz = (uint)outSize;
                                newMips = outMips;
                                didTranscode = true;
                                resTranscoded++;
                                transcoded++;
                                bytesBefore += EstimateRgba32Bytes(e.Width, e.Height, e.MipCount);
                                bytesAfter += outSize;
                            }
                        }
                    }

                    if (!didTranscode)
                    {
                        newRes.Write(origRes, (int)e.OrigOffset, (int)e.OrigSize);
                    }

                    pendingWrites.Add((e, newOff, newSz, didTranscode, newMips));
                }

                if (resTranscoded == 0)
                    continue;

                // Commit updated metadata for every asset backed by this .resS.
                foreach (var w in pendingWrites)
                {
                    var bf = w.entry.BaseField;
                    var sd = bf["m_StreamData"];
                    sd["offset"].AsULong = w.newOffset;
                    sd["size"].AsUInt = w.newSize;
                    if (w.transcoded)
                    {
                        bf["m_TextureFormat"].AsInt = w.entry.TargetFormat;
                        bf["m_MipCount"].AsInt = w.newMips;
                        bf["m_CompleteImageSize"].AsUInt = w.newSize;
                    }
                    w.entry.Info.SetNewData(bf);
                }

                resDir.SetNewData(newRes.ToArray());
                anyChange = true;
            }
        }
        finally
        {
            TranscodeGate.Release();
        }

        stats = new AstcStats
        {
            Transcoded = transcoded,
            BytesBeforeVram = bytesBefore,
            BytesAfterVram = bytesAfter,
        };
        return anyChange;
    }
}
