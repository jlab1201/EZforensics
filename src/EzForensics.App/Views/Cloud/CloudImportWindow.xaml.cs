using System.Windows;
using System.Windows.Input;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;

namespace EzForensics.App.Views.Cloud;

public partial class CloudImportWindow : Window
{
    public CloudImportWindow(CloudImportViewModel vm)
    {
        InitializeComponent();
        Services.WindowChrome.HideIcon(this);
        Appearance.Attach(this);
        DataContext = vm;
        vm.CloseRequested += Close;
        Closed += (_, _) => vm.Close();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Loaded += (_, _) => Fields.FocusName();
    }
}
