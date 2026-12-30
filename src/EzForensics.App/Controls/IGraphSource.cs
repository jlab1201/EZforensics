using System.Windows;
using EzForensics.Core.Processes;

namespace EzForensics.App.Controls;

/// <summary>What a <see cref="GraphCanvas"/> draws: any objects, placed, connected and grouped by the source.</summary>
public interface IGraphSource
{
    /// <summary>Places the drawn items. <paramref name="reset"/>: nothing is on the canvas any more, so no item has to keep its place.</summary>
    GraphScene Layout(bool reset);
    /// <summary>The drawn items changed: lay the graph out again.</summary>
    event Action? LayoutInvalidated;
    /// <summary>Scroll the viewport so the item is in the middle.</summary>
    event Action<object>? CenterRequested;
    /// <summary>Zoom so the whole graph fits.</summary>
    event Action? FitRequested;
    /// <summary>An item was clicked.</summary>
    void SelectItem(object item);
}

/// <summary>One layout: the diamond centre of every drawn item, the parent → child connectors and the regions, back to front.</summary>
/// <param name="ColumnStep">Layout distance between a parent's and its children's column.</param>
/// <param name="IsGhost">Parents whose connectors are dashed.</param>
public sealed record GraphScene(IReadOnlyDictionary<object, TreeLayoutPoint> Positions, IReadOnlyList<(object Parent, object Child)> Edges,
    IReadOnlyList<GraphRegion> Regions, double ColumnStep, Func<object, bool> IsGhost);

/// <summary>A flat area on the floor: layout rectangles (merged where they touch) and the resource key of its brush.</summary>
public sealed record GraphRegion(string AutomationId, string FillKey, IReadOnlyList<Rect> Tiles);

/// <summary>Where a <see cref="GraphCanvas"/> looks: the zoom and the screen position of the layout origin.</summary>
public readonly record struct GraphCamera(double Zoom, double X, double Y);
