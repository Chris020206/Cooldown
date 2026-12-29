using System.Windows;
using Cooldown.Desktop.Views;

namespace Cooldown.Desktop.Services;

public interface IConfirmationService
{
    bool Confirm(string title, string message, string confirmText);
}

public sealed class DialogConfirmationService : IConfirmationService
{
    public bool Confirm(string title, string message, string confirmText)
    {
        var dialog = new ConfirmDialog(title, message, confirmText)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        return dialog.ShowDialog() == true;
    }
}
