using System;
using System.Collections.Generic;
using System.Linq;
using TeklaMcp.Core.Models;

namespace TeklaMcp.Mock;

public sealed partial class MockTeklaModelService
{
    public SelectionResult ConvertSelection(string mode, int limit)
    {
        var m = (mode ?? "").Trim().ToLowerInvariant();
        if (m != "assemblies" && m != "main_parts")
            throw new ArgumentException("mode must be assemblies or main_parts.");
        // Mock: one object per distinct assembly mark stands in for the assembly / its main part.
        _selectedObjects = _selectedObjects
            .GroupBy(o => o.AssemblyPos ?? o.Guid)
            .Select(g => g.First())
            .Take(Math.Max(1, limit))
            .ToList();
        return new SelectionResult { SelectedCount = _selectedObjects.Count, Preview = _selectedObjects.Take(20).ToList(), Backend = BackendName };
    }

    public OrphanCheckResult FindOrphans(string kind, bool useSelection, double minInside, double toleranceMm, int maxScan, int maxResults)
    {
        var k = (kind ?? "parts").Trim().ToLowerInvariant();
        var scope = useSelection ? _selectedObjects : _objects;
        var result = new OrphanCheckResult { Backend = BackendName, Kind = k, Scanned = Math.Min(scope.Count, maxScan) };
        if (k == "parts" && scope.Count >= 2)
        {
            result.Orphans.Add(new OrphanInfo
            {
                Guid = scope[scope.Count - 1].Guid, Type = scope[scope.Count - 1].Type, Name = scope[scope.Count - 1].Name,
                Profile = scope[scope.Count - 1].Profile, SuggestedHostGuid = scope[0].Guid, SuggestedHostName = scope[0].Name,
                Inside = 1.0, Reason = "mock: single-part assembly inside another part",
            });
        }
        result.Candidates = result.Orphans.Count;
        result.Message = "Mock backend: sample result only.";
        return result;
    }
}
