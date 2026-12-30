using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace EzForensics.App.ViewModels.Cloud;

/// <summary>The Resources tab: the Scope tree, search and the table.</summary>
public sealed partial class CloudResourcesViewModel : ObservableObject
{
    private readonly CloudProfileIndex _index;
    private readonly CloudSelection _selection;
    private CloudScopeItem? _scope;
    private CancellationTokenSource? _filter;

    public CloudResourcesViewModel(CloudProfileIndex index, CloudSelection selection)
    {
        _index = index;
        _selection = selection;
        _rows = index.Rows;
        // with one account its root is the whole list, and shows as chosen
        if (index.Scope.Count == 1) (_scope = index.Scope[0]).IsSelected = true;
        foreach (var item in Flatten(index.Scope)) item.PropertyChanged += OnScopeItemChanged;
        selection.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(CloudSelection.Resource)) OnResourceSelected(); };
    }

    public IReadOnlyList<CloudScopeItem> Scope => _index.Scope;
    [ObservableProperty] private string _searchText = "";
    /// <summary>Replaced as a whole, never changed row by row.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CountText)), NotifyPropertyChangedFor(nameof(NoMatch))] private IReadOnlyList<CloudResourceRow> _rows;
    public string CountText => Rows.Count == 1 ? "1 resource" : $"{Rows.Count:N0} resources";
    public bool NoMatch => Rows.Count == 0;
    /// <summary>Completes when the latest scope and search are applied.</summary>
    public Task Filtering { get; private set; } = Task.CompletedTask;

    public CloudResourceRow? SelectedRow
    {
        get => _selection.Resource is { } r ? _index.ById.GetValueOrDefault(r.Id) : null;
        // the grid writes null when the list is replaced: the selection stays
        set { if (value != null) _selection.Resource = value.Resource; }
    }

    private static IEnumerable<CloudScopeItem> Flatten(IEnumerable<CloudScopeItem> items) => items.SelectMany(i => Flatten(i.Children).Prepend(i));

    private void OnScopeItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(CloudScopeItem.IsSelected) || sender is not CloudScopeItem item) return;
        if (item.IsSelected)
        {
            // a virtualised tree may have no container left to deselect the old one
            var old = _scope;
            _scope = item;
            if (old != null && old != item) old.IsSelected = false;
        }
        else if (_scope == item) _scope = null;
        else return;
        Filter();
    }

    partial void OnSearchTextChanged(string value) => Filter();

    private static bool Matches(CloudResourceRow row, IReadOnlySet<string>? scope, string query) =>
        (scope == null || scope.Contains(row.Resource.Id)) && (query.Length == 0 || row.Search.Contains(query, StringComparison.OrdinalIgnoreCase));

    /// <summary>Selects it and makes it visible, also when it is already the selected one.</summary>
    public void Show(Core.Cloud.CloudResource resource)
    {
        if (_selection.Resource == resource) OnResourceSelected();
        else _selection.Resource = resource;
    }

    /// <summary>A resource picked from the details panel may be outside the scope or search: those are cleared, so it can be seen.</summary>
    private void OnResourceSelected()
    {
        if (SelectedRow is { } row)
        {
            if (!Matches(row, _scope?.Node.ResourceIds, "")) ClearScope();
            if (!Matches(row, null, SearchText.Trim())) SearchText = "";
        }
        OnPropertyChanged(nameof(SelectedRow));
    }

    private void ClearScope()
    {
        if (_scope is { } old) old.IsSelected = false;
        if (Scope.Count == 1) Scope[0].IsSelected = true;
    }

    private void Filter()
    {
        _filter?.Cancel();
        _filter = new CancellationTokenSource();
        Filtering = FilterAsync(_scope?.Node.ResourceIds, SearchText.Trim(), _filter.Token);
    }

    private async Task FilterAsync(IReadOnlySet<string>? scope, string query, CancellationToken ct)
    {
        try
        {
            var rows = await Task.Run(() => _index.Rows.Where(r => { ct.ThrowIfCancellationRequested(); return Matches(r, scope, query); }).ToList(), ct);
            if (ct.IsCancellationRequested) return;
            Rows = rows;
            OnPropertyChanged(nameof(SelectedRow));
        }
        catch (OperationCanceledException) { }
    }
}
