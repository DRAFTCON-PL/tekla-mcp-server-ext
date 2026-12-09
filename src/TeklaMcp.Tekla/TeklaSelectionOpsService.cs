using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;
using TSG = Tekla.Structures.Geometry3d;
using TSM = Tekla.Structures.Model;

namespace TeklaMcp.Tekla;

public sealed partial class TeklaModelService
{
    public SelectionResult ConvertSelection(string mode, int limit)
    {
        GetConnectedModel();
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m != "assemblies" && m != "main_parts")
            throw new ArgumentException("mode must be assemblies or main_parts.");
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<TSM.ModelObject>();
        foreach (var mo in CurrentUiSelection())
        {
            TSM.Assembly? assembly = mo as TSM.Assembly ?? (mo as TSM.Part)?.GetAssembly();
            if (assembly == null && mo is TSM.Reinforcement rebar) assembly = (rebar.Father as TSM.Part)?.GetAssembly();
            if (assembly == null) continue;
            TSM.ModelObject? target = m == "assemblies" ? assembly : assembly.GetMainPart();
            var guid = GuidOf(target);
            if (target == null || guid.Length == 0 || !seen.Add(guid)) continue;
            picked.Add(target);
            if (picked.Count >= Math.Max(1, limit)) break;
        }
        SelectInUi(picked);
        var preview = new List<ModelObjectInfo>();
        foreach (var mo in picked.Take(20))
            preview.Add(MapBasic(mo) ?? new ModelObjectInfo { Guid = GuidOf(mo), Type = mo.GetType().Name });
        return new SelectionResult { SelectedCount = picked.Count, Preview = preview, Backend = BackendName };
    }

    public OrphanCheckResult FindOrphans(string kind, bool useSelection, double minInside, double toleranceMm, int maxScan, int maxResults)
    {
        var model = GetConnectedModel();
        var k = (kind ?? "parts").Trim().ToLowerInvariant();
        var result = new OrphanCheckResult { Backend = BackendName, Kind = k };
        if (k != "parts" && k != "rebars") { result.Message = "kind must be parts or rebars."; return result; }

        // Every part with its box and assembly (the hosts).
        var parts = new List<(TSM.Part Part, double[] Box, string Assembly)>();
        var en = model.GetModelObjectSelector().GetAllObjectsWithType(new[] { typeof(TSM.Part) });
        while (en.MoveNext() && parts.Count < maxScan)
        {
            if (!(en.Current is TSM.Part p)) continue;
            var box = BoxOf(p);
            if (box == null) continue;
            parts.Add((p, box, GuidOf(p.GetAssembly())));
        }
        result.Truncated = parts.Count >= maxScan;

        var scopeGuids = useSelection
            ? new HashSet<string>(CurrentUiSelection().Select(GuidOf), StringComparer.OrdinalIgnoreCase)
            : null;

        if (k == "parts")
        {
            foreach (var (part, box, asmGuid) in parts)
            {
                if (scopeGuids != null && !scopeGuids.Contains(GuidOf(part))) continue;
                var assembly = part.GetAssembly();
                if (assembly == null || assembly.GetSecondaries().Count > 0 || assembly.GetSubAssemblies().Count > 0) continue;
                result.Scanned++;
                var best = BestHost(parts, box, toleranceMm, asmGuid);
                if (best.Host == null || best.Inside < minInside) continue;
                result.Candidates++;
                if (result.Orphans.Count >= maxResults) { result.Truncated = true; continue; }
                result.Orphans.Add(new OrphanInfo
                {
                    Guid = GuidOf(part), Type = part.GetType().Name, Name = part.Name, Profile = part.Profile?.ProfileString,
                    CurrentHostGuid = asmGuid, SuggestedHostGuid = GuidOf(best.Host), SuggestedHostName = best.Host.Name,
                    Inside = Math.Round(best.Inside, 3),
                    Reason = "single-part assembly lying inside a part of another assembly",
                });
            }
            result.Message = "Attach with tekla_attach_to_assembly (mainGuid = suggestedHostGuid, guids = the orphans).";
            return result;
        }

        var rebars = model.GetModelObjectSelector().GetAllObjectsWithType(new[] { typeof(TSM.Reinforcement) });
        var scanned = 0;
        while (rebars.MoveNext() && scanned < maxScan)
        {
            if (!(rebars.Current is TSM.Reinforcement rebar)) continue;
            if (scopeGuids != null && !scopeGuids.Contains(GuidOf(rebar))) continue;
            scanned++;
            var box = BoxOf(rebar);
            if (box == null) continue;
            var father = rebar.Father as TSM.Part;
            var fatherBox = father == null ? null : BoxOf(father);
            var insideFather = fatherBox == null ? 0 : InsideShare(box, fatherBox, toleranceMm);
            if (father != null && insideFather >= minInside) continue;
            var best = BestHost(parts, box, toleranceMm, null);
            result.Candidates++;
            if (result.Orphans.Count >= maxResults) { result.Truncated = true; continue; }
            result.Orphans.Add(new OrphanInfo
            {
                Guid = GuidOf(rebar), Type = rebar.GetType().Name, Name = rebar.Name,
                CurrentHostGuid = father == null ? "" : GuidOf(father),
                SuggestedHostGuid = best.Host == null ? null : GuidOf(best.Host), SuggestedHostName = best.Host?.Name,
                Inside = Math.Round(best.Inside, 3),
                Reason = father == null ? "rebar without a host part" : "rebar lies outside its host part (" + Math.Round(insideFather, 2) + " inside)",
            });
        }
        result.Scanned = scanned;
        result.Message = "Re-host with tekla_attach_to_assembly (mainGuid = suggestedHostGuid, guids = the rebars): rebars get that part as Father.";
        return result;
    }

    private static (TSM.Part? Host, double Inside) BestHost(List<(TSM.Part Part, double[] Box, string Assembly)> parts, double[] box, double tolerance, string? excludeAssembly)
    {
        TSM.Part? host = null;
        var bestShare = 0.0;
        var bestVolume = double.MaxValue;
        foreach (var (part, hostBox, asm) in parts)
        {
            if (excludeAssembly != null && string.Equals(asm, excludeAssembly, StringComparison.OrdinalIgnoreCase)) continue;
            var share = InsideShare(box, hostBox, tolerance);
            if (share <= 0) continue;
            var volume = Volume(hostBox);
            // Prefer the larger share; on a tie the smaller (tighter) host.
            if (share > bestShare + 1e-6 || (Math.Abs(share - bestShare) <= 1e-6 && volume < bestVolume))
            {
                host = part; bestShare = share; bestVolume = volume;
            }
        }
        return (host, bestShare);
    }

    private static double[]? BoxOf(TSM.ModelObject mo)
    {
        try
        {
            TSM.Solid? solid = mo is TSM.Part p ? p.GetSolid() : mo is TSM.Reinforcement r ? r.GetSolid() : null;
            if (solid == null) return null;
            TSG.Point a = solid.MinimumPoint, b = solid.MaximumPoint;
            return new[] { a.X, a.Y, a.Z, b.X, b.Y, b.Z };
        }
        catch { return null; }
    }

    private static double Volume(double[] b) =>
        Math.Max(1e-9, (b[3] - b[0]) * (b[4] - b[1]) * (b[5] - b[2]));

    /// <summary>Share of box a (0..1) inside box b grown by tolerance.</summary>
    private static double InsideShare(double[] a, double[] b, double tolerance)
    {
        double Overlap(int i) =>
            Math.Max(0, Math.Min(a[i + 3], b[i + 3] + tolerance) - Math.Max(a[i], b[i] - tolerance));
        double Extent(int i) => Math.Max(1e-6, a[i + 3] - a[i]);
        var share = 1.0;
        for (var i = 0; i < 3; i++) share *= Math.Min(1.0, Overlap(i) / Extent(i));
        return share;
    }
}
