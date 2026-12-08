using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SCSKiller.Core.Carved;
using SCSKiller.Core.Games;
using SCSKiller.Core.Unreal;
using static SCSKiller.Core.Unity.UnityFiles;

namespace SCSKiller.Core.Genshin;

/// <summary>Genshin Impact (HoYoverse's fork of Unity 2017.4, DirectX 11 only on PC). Fork-only reader.
/// What differs from <see cref="Unity.UnityReader"/>:
///   - UnityPlayer is linked into GenshinImpact.exe / YuanShen.exe: there is no UnityPlayer.dll to find the player by;
///   - the loose serialized files (globalgamemanagers.assets, resources.assets, sharedassets*, level*) are plain format-17
///     files, but a Shader object (48) keeps its DXBC containers raw, not in Unity's per-platform LZ4 blob, so they're
///     carved straight out of the object as a ComputeShader's (72) are;
///   - the game's own shaders live in StreamingAssets\AssetBundles\blocks\*.blk ("Blb\x03" containers, encrypted): not read
///     yet (stage 2 of the fork), so this indexes the loose files only.
/// The API is always D3D11: the PC build has no DirectX 12 or Vulkan renderer (vulkan_gpu_list_config.txt is the mobile
/// build's). On NVIDIA and Intel the D3D11 driver cache is keyed by exe name and per shader (Planner.D3D11Cache), so the
/// staged warm fills it with no recording: the recorder never goes near the game, whose anti-cheat verdict stands.</summary>
public sealed class GenshinReader : IEngineReader
{
    public const string Family = "Genshin";

    /// <summary>The global and the Chinese client's exe names.</summary>
    static readonly string[] Exes = ["GenshinImpact.exe", "YuanShen.exe"];

    public sealed record Loc(string Path, long Start, long Size);

    /// <summary>Where each container was found, per game id, from the last Index (in memory only, as UnityReader's).</summary>
    readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, Loc>> located = new();

    /// <summary>The exe's &lt;name&gt;_Data folder when the exe is one of Genshin's and the folder holds globalgamemanagers.</summary>
    public static string? DataDir(Game game)
    {
        var exe = Path.GetFileName(game.ExePath);
        if (!Exes.Contains(exe, StringComparer.OrdinalIgnoreCase)) return null;
        var data = Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", Path.GetFileNameWithoutExtension(exe) + "_Data");
        return File.Exists(GameFiles.Find(data, "globalgamemanagers")) ? data : null;
    }

    public int ReaderVersion(EngineInfo engine) => 1;

    public EngineInfo? Detect(Game game)
    {
        if (DataDir(game) is not { } data) return null;
        string? unity = null;
        using (var ggm = Open(GameFiles.Find(data, "globalgamemanagers")))
            unity = ggm?.File.UnityVersion;
        var version = GameVersion(game) is { } v ? $"{v} ({unity ?? "Unity ?"})" : unity ?? "?";
        return new EngineInfo(Family, version, null, "D3D11", false, null);
    }

    /// <summary>config.ini's game_version beside the exe (HoYoPlay writes it): "7.2.0". Null when it isn't there.</summary>
    static string? GameVersion(Game game)
    {
        try
        {
            var ini = Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", "config.ini");
            if (!File.Exists(ini)) return null;
            return File.ReadLines(ini).Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("game_version=", StringComparison.OrdinalIgnoreCase))?["game_version=".Length..];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>config.ini, by size and write time: a game update redoes Detect (the version shown).</summary>
    public string DetectStamp(Game game, EngineInfo? engine)
    {
        if (engine != null && engine.Family != Family) return "";
        var ini = new FileInfo(Path.Combine(Path.GetDirectoryName(game.ExePath) ?? "", "config.ini"));
        return ini.Exists ? $"{ini.Length}|{ini.LastWriteTimeUtc.Ticks}" : "";
    }

    public ShaderIndex Index(Game game, EngineInfo engine, IProgress<string>? log, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var data = DataDir(game) ?? throw new DirectoryNotFoundException($"{game.InstallDir}: no GenshinImpact_Data folder");
        var locs = new Dictionary<string, Loc>();
        var shaders = new Dictionary<string, ShaderInfo>();
        var maps = new List<ShaderMap>();
        var mapHashes = new HashSet<string>();
        int files = 0, shaderObjs = 0, computeObjs = 0, empty = 0, bad = 0;
        foreach (var path in LooseFiles(data))
        {
            ct.ThrowIfCancellationRequested();
            using var src = Open(path);
            if (src == null) continue;
            files++;
            var rel = GameFiles.Rel(data, path);
            foreach (var o in src.File.Objects.Where(o => o.ClassId is ShaderClass or ComputeShaderClass))
            {
                if (o.ClassId == ShaderClass) shaderObjs++; else computeObjs++;
                var shas = new List<string>();
                foreach (var c in Programs(src.Read(o.Start, (int)o.Size)))
                {
                    var sha = Convert.ToHexStringLower(SHA1.HashData(c));
                    if (locs.TryAdd(sha, new Loc(path, o.Start, o.Size)))
                        try
                        {
                            if (Dxbc.Kind(c) >= 0 && ShaderContainer.Parse(c, sha, new(0, 0, 0, 0)) is { } info) shaders[sha] = info with { Counts = CarvedReader.Counts(info.Bindings) };
                        }
                        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException) { bad++; }
                    if (shaders.ContainsKey(sha)) shas.Add(sha);
                }
                shas = shas.Distinct().ToList();
                if (shas.Count == 0) { empty++; continue; }
                var h = CarvedReader.Sha1Hex(string.Join(',', shas.Order(StringComparer.Ordinal)));
                if (mapHashes.Add(h)) maps.Add(new ShaderMap(h, rel, "PCD3D_SM5", shas));
            }
        }
        located[game.Id] = locs;

        using var content = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        foreach (var path in locs.Values.Select(l => l.Path).Distinct().Order(GameFiles.PathOrder))
            content.AppendData(Encoding.UTF8.GetBytes(ContentStamps.Of(GameFiles.Rel(data, path), path)));
        log?.Report($"Genshin: {files} serialized files, {shaderObjs} Shader objects{(empty > 0 ? $" ({empty} without DXBC)" : "")}, {computeObjs} ComputeShaders -> {shaders.Count} shaders ("
            + string.Join(", ", shaders.Values.GroupBy(s => s.Stage).OrderByDescending(g => g.Count()).Select(g => $"{g.Count()} {g.Key}"))
            + $"){(bad > 0 ? $", {bad} unparseable" : "")}, {maps.Count} maps ({sw.Elapsed.TotalSeconds:F1}s). The .blk blocks aren't read yet.");
        return new ShaderIndex(Convert.ToHexStringLower(content.GetHashAndReset()), ["PCD3D_SM5"], shaders, maps);
    }

    public void ReadShaders(Game game, EngineInfo engine, IReadOnlySet<string> sha1s, Action<string, byte[]> sink, CancellationToken ct)
    {
        if (!located.TryGetValue(game.Id, out var locs))
        {
            Index(game, engine, null, ct);
            locs = located[game.Id];
        }
        var sent = new HashSet<string>();
        foreach (var file in sha1s.Where(locs.ContainsKey).Select(s => locs[s]).Distinct().GroupBy(l => l.Path))
        {
            using var src = Open(file.Key);
            if (src == null) continue;
            foreach (var l in file.OrderBy(l => l.Start))
            {
                ct.ThrowIfCancellationRequested();
                foreach (var c in Programs(src.Read(l.Start, (int)l.Size)))
                    if (Convert.ToHexStringLower(SHA1.HashData(c)) is var sha && sha1s.Contains(sha) && sent.Add(sha)) sink(sha, c);
            }
        }
    }

    /// <summary>The raw DXBC containers in a Shader or ComputeShader object. SM 5.0 at most: D3D11 takes nothing newer.</summary>
    static IEnumerable<byte[]> Programs(byte[] obj) => Dxbc.Containers(obj).Select(c => c.Container);

    /// <summary>The loose serialized files of the data folder (top level only: StreamingAssets holds the .blk blocks).</summary>
    static IEnumerable<string> LooseFiles(string data) =>
        GameFiles.EnumerateFiles(data, "*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 })
            .Where(p => !p.EndsWith(".resS", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".resource", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !p.EndsWith(".config", StringComparison.OrdinalIgnoreCase)
                && !p.EndsWith(".info", StringComparison.OrdinalIgnoreCase))
            .Order(GameFiles.PathOrder);

    sealed record Source(SerializedFile File, ReadAt Read, IDisposable Owner) : IDisposable
    {
        public void Dispose() => Owner.Dispose();
    }

    static Source? Open(string path)
    {
        try
        {
            var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var len = RandomAccess.GetLength(h);
            byte[] Read(long off, int count)
            {
                var b = new byte[Math.Max(0, Math.Min(count, len - off))];
                return RandomAccess.Read(h, b, off) == b.Length ? b : b[..0];
            }
            if (ReadSerialized(Read, len) is { } sf) return new Source(sf, Read, h);
            h.Dispose();
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }
}
