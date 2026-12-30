using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EzForensics.App.Services;
using EzForensics.App.ViewModels.Cloud;

namespace EzForensics.App.Views.Cloud;

public partial class CloudScanWindow : Window, IScanSecrets
{
    public CloudScanWindow(CloudScanViewModel vm)
    {
        InitializeComponent();
        Services.WindowChrome.HideIcon(this);
        Appearance.Attach(this);
        DataContext = vm;
        vm.Secrets = this;
        foreach (var box in new FrameworkElement[] { KeyIdBox, SecretBox, TokenBox }) DataObject.AddPastingHandler(box, OnPaste);
        SecretBox.PasswordChanged += (_, _) => { Hint(SecretBox, SecretHint); vm.KeysChanged(); };
        TokenBox.PasswordChanged += (_, _) => { Hint(TokenBox, TokenHint); vm.KeysChanged(); };
        vm.CloseRequested += Close;
        Closed += (_, _) => vm.Close();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; Close(); } };
        Loaded += (_, _) => Fields.FocusName();
    }

    string IScanSecrets.Secret => SecretBox.Password;
    string IScanSecrets.Token => TokenBox.Password;

    void IScanSecrets.Clear()
    {
        SecretBox.Clear();
        TokenBox.Clear();
    }

    private static void Hint(PasswordBox box, TextBlock hint) =>
        hint.Visibility = box.SecurePassword.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>A copied key often brings spaces or line breaks; a box takes one line, so a break in front would leave it empty.</summary>
    private static void OnPaste(object sender, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is string text && text != text.Trim())
            e.DataObject = new DataObject(DataFormats.UnicodeText, text.Trim());
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();
}
