using System;
using System.Linq;
using System.Windows;
using Microsoft.Win32;
using TjClient.Core;

namespace TjClient.Wpf;

public partial class FolderEditor : Window
{
    private readonly JournalFolder? original;
    public JournalFolder? Result { get; private set; }

    public FolderEditor(JournalFolder? folder)
    {
        InitializeComponent();
        original = folder;
        PathBox.Text = folder?.Path ?? "";
        LabelBox.Text = folder?.Label ?? "";
        OtherAccount.IsChecked = !string.IsNullOrEmpty(folder?.UserName);
        LoginBox.Text = folder?.UserName ?? "";
        Remember.IsChecked = folder?.SavedPassword != null;
        RemoveButton.Visibility = folder == null ? Visibility.Collapsed : Visibility.Visible;
        if (folder?.SavedPassword != null || folder?.SessionPassword != null)
            SecretBox.ToolTip = "Оставьте поле пустым, чтобы использовать прежний пароль для этой папки и логина.";
    }

    private void Browse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "Выберите папку технологического журнала" };
        if (dialog.ShowDialog(this) == true) PathBox.Text = dialog.FolderName;
    }

    private void Remove(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Убрать эту папку из наблюдения?", Title, MessageBoxButton.YesNo) == MessageBoxResult.Yes)
            DialogResult = true;
    }

    private void Accept(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = JournalFolder.Normalize(PathBox.Text.Trim());
            var label = JournalFolder.NormalizeLabel(LabelBox.Text);
            var folder = new JournalFolder(path, Label: label);
            if (OtherAccount.IsChecked == true)
            {
                var login = LoginBox.Text.Trim();
                if (login.Length == 0 || login.Split('\\').Any(string.IsNullOrWhiteSpace))
                    throw new ArgumentException("Введите логин для доступа к общей папке.");
                using var secret = SecretBox.SecurePassword;
                var sameAccount = original != null && string.Equals(path, original.Path, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(login, original.UserName, StringComparison.OrdinalIgnoreCase);
                var password = secret.Length > 0 ? JournalFolder.ProtectPassword(secret)
                    : sameAccount ? original!.SavedPassword ?? original.SessionPassword : null;
                if (password == null) throw new ArgumentException("Введите пароль для этой папки и логина.");
                folder = Remember.IsChecked == true ? new(path, login, password, label) : new(path, login, Label: label) { SessionPassword = password };
            }
            JournalFolder.Validate([folder]);
            Result = folder;
            DialogResult = true;
        }
        catch (Exception error) when (error is ArgumentException or System.IO.IOException or System.Security.Cryptography.CryptographicException)
        {
            ErrorText.Text = error is ArgumentException ? error.Message : "Не удалось сохранить настройки папки.";
        }
    }
}
