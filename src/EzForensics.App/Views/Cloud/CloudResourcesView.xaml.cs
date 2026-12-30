using System.Windows.Controls;
using System.Windows.Threading;

namespace EzForensics.App.Views.Cloud;

public partial class CloudResourcesView : UserControl
{
    public CloudResourcesView()
    {
        InitializeComponent();
        // a resource picked in the details panel may be far down the list
        Table.SelectionChanged += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Background,
            () => { if (Table.SelectedItem is { } row) Table.ScrollIntoView(row); });
    }
}
