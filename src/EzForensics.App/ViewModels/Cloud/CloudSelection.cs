using CommunityToolkit.Mvvm.ComponentModel;
using EzForensics.Core.Cloud;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>The selection of the open profile, shared by its tabs and the details panel.</summary>
public sealed partial class CloudSelection : ObservableObject
{
    [ObservableProperty] private CloudResource? _resource;
    /// <summary>A group picked in the graph; only the Graph tab shows it. Picking a resource ends it.</summary>
    [ObservableProperty] private CloudGraphNode? _group;

    partial void OnResourceChanged(CloudResource? value) => Group = null;
}
