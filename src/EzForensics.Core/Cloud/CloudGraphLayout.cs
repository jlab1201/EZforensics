using EzForensics.Core.Processes;

namespace EzForensics.Core.Cloud;

/// <summary>The shaded area of an open first-level node, in layout units.</summary>
public sealed record CloudGraphRegion(CloudGraphNode Node, double X, double Y, double Right, double Bottom);

/// <summary>Positions are the diamond centres. A line runs from the parent half a column along its row, along the column, then along the child's row.</summary>
public sealed record CloudGraphResult(IReadOnlyDictionary<CloudGraphNode, TreeLayoutPoint> Positions,
    IReadOnlyList<(CloudGraphNode Parent, CloudGraphNode Child)> Edges, IReadOnlyList<CloudGraphRegion> Regions);

/// <summary>Places a view: a parent sits on its first child's row, one column before it, and first-level nodes that are open get a region of their own.</summary>
public static class CloudGraphLayout
{
    public const double ColumnStep = 164, RowStep = 110, RegionGap = 50;
    public const double PadLeft = 50, PadTop = 115, PadRight = 150, PadBottom = 50;

    /// <summary>
    /// Largest box drawn around a node's anchor, in screen units at 100 %. The steps and paddings only fit these: a label that ends further right
    /// than <see cref="LabelRight"/> reaches the line on the row above it.
    /// </summary>
    public const double DiamondLeft = 17, DiamondBottom = 23, LabelLeft = 20, LabelRight = 173, LabelHalfHeight = 12;

    public static CloudGraphResult Compute(CloudGraph graph, string view, CloudGraphExpansion expanded)
    {
        const double apart = RegionGap + PadTop + PadBottom - RowStep;
        var positions = new Dictionary<CloudGraphNode, TreeLayoutPoint>();
        var edges = new List<(CloudGraphNode, CloudGraphNode)>();
        var regions = new List<CloudGraphRegion>();
        double y = 0, right = 0;

        void Place(CloudGraphNode n, double x)
        {
            right = Math.Max(right, x);
            var row = y;
            var kids = expanded.Shown(n);
            foreach (var k in kids) { edges.Add((n, k)); Place(k, x + ColumnStep); }
            positions[n] = new TreeLayoutPoint(x, row);
            if (kids.Count == 0) y += RowStep;
        }

        foreach (var root in graph.Roots(view))
        {
            if (positions.Count > 0) y += apart;
            var kids = expanded.Shown(root);
            positions[root] = new TreeLayoutPoint(0, y);
            if (kids.Count == 0) y += RowStep;
            for (var i = 0; i < kids.Count; i++)
            {
                var open = expanded.Shown(kids[i]).Count > 0;
                if (i > 0 && (open || expanded.Shown(kids[i - 1]).Count > 0)) y += apart;
                var top = y;
                right = 0;
                edges.Add((root, kids[i]));
                Place(kids[i], ColumnStep);
                if (open) regions.Add(new CloudGraphRegion(kids[i], ColumnStep - PadLeft, top - PadTop, right + PadRight, y - RowStep + PadBottom));
            }
        }
        return new CloudGraphResult(positions, edges, regions);
    }
}
