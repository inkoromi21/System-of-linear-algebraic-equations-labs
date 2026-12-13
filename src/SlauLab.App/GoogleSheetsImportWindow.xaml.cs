using System.Windows;
using System.Windows.Media;
using SlauLab.Data;

namespace SlauLab.App;

public partial class GoogleSheetsImportWindow : Window
{
    private readonly SystemSession session;

    public GoogleSheetsImportWindow(SystemSession session)
    {
        this.session = session;
        InitializeComponent();
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        if (session.IsBusy) return;
        ImportButton.IsEnabled = LinkText.IsEnabled = false;
        Status.Visibility = Visibility.Visible;
        Status.Foreground = Foreground;
        Status.Text = "Загрузка таблицы…";
        try
        {
            var (applied, error) = await session.ImportGoogleSheetsAsync(LinkText.Text, ((App)Application.Current).Sheets);
            if (!IsLoaded) return;
            if (applied) DialogResult = true;
            else ShowError(error ?? "Импорт отменён.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (IsLoaded) ShowError("Не удалось импортировать таблицу. Проверьте ссылку и данные листа.");
        }
        finally
        {
            if (IsLoaded) ImportButton.IsEnabled = LinkText.IsEnabled = true;
        }
    }

    private void ShowError(string error)
    {
        Status.Foreground = Brushes.Firebrick;
        Status.Text = error;
    }

    protected override void OnClosed(EventArgs e)
    {
        if (!ImportButton.IsEnabled) session.CancelPending();
        base.OnClosed(e);
    }
}
