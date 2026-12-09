namespace SCSKiller.Core.Planning;

public static partial class RootSig
{
    static readonly (Stage Stage, uint Vis)[] HoyoOrder = [(Stage.Vertex, 1), (Stage.Pixel, 5), (Stage.Hull, 2), (Stage.Domain, 3), (Stage.Geometry, 4)];

    /// <summary>Fork-only: the root signatures HoYoverse's Unity 2019.4 DirectX 12 renderer (Zenless Zone Zero) builds from each
    /// pipeline's shaders, read off a recording of the game (3,433 of its 3,438 graphics PSOs and 100 of its 100 own compute
    /// PSOs rebuilt; the rest are middleware's, with root constants). A 1.0 signature. Per stage, in the order VS, PS, HS, DS,
    /// GS: a table of its SRVs from t0 (offset 0) then its CBVs from b0 (offset: the SRV count), then a table of its samplers
    /// from s0 (appended), each sized exactly to the highest register the stage binds in space 0 (other spaces, such as
    /// NVIDIA's extension slot u0 space 2, are left out). Compute: the same once, visible to every stage, then a table of its
    /// UAVs from u0 (appended). Graphics UAVs, which the recording never shows, go last in one table visible to every stage, as
    /// the one tessellation PSO's does. Flags: input layout for graphics, none for compute.</summary>
    public static Desc BuildHoyoUnity(IReadOnlyDictionary<Stage, ShaderInfo> stages)
    {
        var rows = new List<uint[]>();
        static uint Top(ShaderInfo s, string cls) =>
            s.Bindings.Where(b => b.Class == cls && b.Space == 0).Select(b => (uint)b.Lower + (b.Count < 0 ? 1u : (uint)b.Count)).DefaultIfEmpty(0u).Max();
        void Tables(ShaderInfo s, uint vis)
        {
            uint srv = Top(s, "srv"), cbv = Top(s, "cbv"), smp = Top(s, "sampler");
            var t = new List<uint> { 0, vis };
            if (srv > 0) t.AddRange([0, srv, 0, 0, 0]);
            if (cbv > 0) t.AddRange([2, cbv, 0, 0, srv]);
            if (t.Count > 2) rows.Add([.. t]);
            if (smp > 0) rows.Add([0, vis, 3, smp, 0, 0, Append]);
        }
        if (stages.TryGetValue(Stage.Compute, out var cs))
        {
            Tables(cs, 0);
            if (Top(cs, "uav") is > 0 and var u) rows.Add([0, 0, 1, u, 0, 0, Append]);
            return new Desc(0, rows, Version10: true, RangeOffsets: true);
        }
        uint uavs = 0;
        foreach (var (stage, vis) in HoyoOrder)
            if (stages.TryGetValue(stage, out var s))
            {
                Tables(s, vis);
                uavs = Math.Max(uavs, Top(s, "uav"));
            }
        if (uavs > 0) rows.Add([0, 0, 1, uavs, 0, 0, Append]);
        return new Desc(1, rows, Version10: true, RangeOffsets: true);
    }
}
