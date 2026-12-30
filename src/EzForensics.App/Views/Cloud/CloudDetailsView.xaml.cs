using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using EzForensics.App.Services;
using EzForensics.App.ViewModels;
using EzForensics.App.ViewModels.Cloud;

namespace EzForensics.App.Views.Cloud;

public partial class CloudDetailsView : UserControl
{
    public CloudDetailsView() => InitializeComponent();

    /// <summary>The flags of Settings, as in Analyze's Flag menu.</summary>
    private void Flag_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (DataContext is not CloudDetailsViewModel vm) return;
        var menu = FlagButton.ContextMenu!;
        menu.Items.Clear();
        MenuItem Item(string id, string header, string? flag)
        {
            var item = new MenuItem { Header = new TextBlock { Text = header }, FontWeight = vm.FlagId == flag ? FontWeights.SemiBold : FontWeights.Normal };
            AutomationProperties.SetAutomationId(item, "Cloud.Flag." + id);
            item.Click += (_, _) => vm.SetFlag(flag);
            menu.Items.Add(item);
            return item;
        }
        foreach (var f in AppServices.Current.Settings.Flags)
            Item(f.Id, f.Label, f.Id).Icon = new Border { Style = (Style)FindResource("FlagSwatch"), Background = FlagBrushes.For(f.Color) };
        menu.Items.Add(new Separator());
        Item("Clear", "Clear flag", null).IsEnabled = vm.FlagId != null;
    }
}
