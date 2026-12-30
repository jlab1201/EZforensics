using System.Windows.Controls;

namespace EzForensics.App.Views.Cloud;

public partial class CloudProfileFields : UserControl
{
    public CloudProfileFields() => InitializeComponent();

    public void FocusName() => NameBox.Focus();
}
