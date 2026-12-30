using System.Windows;
using System.Windows.Controls;

namespace EzForensics.App.Views.Cloud;

public partial class CloudGraphPane : UserControl
{
    public CloudGraphPane() => InitializeComponent();

    private void ZoomIn_Click(object sender, RoutedEventArgs e) => Canvas.ZoomBy(1.2);
    private void ZoomOut_Click(object sender, RoutedEventArgs e) => Canvas.ZoomBy(1 / 1.2);
    private void Fit_Click(object sender, RoutedEventArgs e) => Canvas.Fit();
}
