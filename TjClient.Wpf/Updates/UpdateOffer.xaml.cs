using System.Windows;

namespace TjClient.Wpf;

public partial class UpdateOffer : Window
{
    public UpdateOffer(string installed, string available)
    {
        InitializeComponent();
        InstalledVersion.Text = installed;
        AvailableVersion.Text = available;
        ContentRendered += (_, _) => Later.Focus();
    }

    private void Accept(object sender, RoutedEventArgs e) => DialogResult = true;
}
