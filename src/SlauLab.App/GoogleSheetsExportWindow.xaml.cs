using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using SlauLab.Data;

namespace SlauLab.App;

public partial class GoogleSheetsExportWindow : Window
{
    private readonly SystemSession session;
    private Uri? created;
    private bool pending;

    internal GoogleSheetsExportWindow(SystemSession session)
    {
        this.session = session;
        InitializeComponent();
    }

    private async void CreateSheet(object sender, RoutedEventArgs e)
    {
        Loaded -= CreateSheet;
        pending = true;
        try
        {
            var (url, error) = await session.ExportGoogleSheetsAsync(((App)Application.Current).Sheets);
            created = url;
            Status.Text = error ?? "Новая таблица создана.";
            if (url != null) OpenButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = "Не удалось подтвердить экспорт. Проверьте Google Диск перед повторной попыткой.";
        }
        finally
        {
            pending = false;
            CloseButton.Content = "Закрыть";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (pending)
        {
            e.Cancel = true;
            session.CancelPending();
            Status.Text = "Отмена экспорта…";
        }
        base.OnClosing(e);
    }

    private void OpenSheet(object sender, RoutedEventArgs e)
    {
        if (created == null) return;
        try
        {
            Process.Start(new ProcessStartInfo(created.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            Close();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            Status.Text = "Не удалось открыть браузер. Таблица сохранена на Google Диске.";
        }
    }
}
