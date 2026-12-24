using System;
using System.Threading.Tasks;

namespace Reader.Views;

internal static class ImportErrorDialog
{
    public static Task ShowAsync(Exception error)
    {
        return App.MainWindow is MainWindow mainWindow
            ? mainWindow.ShowImportErrorAsync(error)
            : Task.CompletedTask;
    }
}
