using System.Windows;
using SlauLab.Data.GoogleAuth;

namespace SlauLab.App;

public partial class GoogleAuthCheckWindow : Window
{
    private readonly string command;
    private CancellationTokenSource? active;

    internal GoogleAuthCheckWindow(string command)
    {
        this.command = command;
        InitializeComponent();
    }

    private async void CheckAccess(object sender, RoutedEventArgs e)
    {
        Loaded -= CheckAccess;
        using var cancellation = new CancellationTokenSource();
        active = cancellation;
        Status.Text = "Проверка доступа. Если открылся браузер, завершите вход в течение трёх минут.";
        try
        {
            var service = ((App)Application.Current).Google;
            if (command == "--google-auth-clear")
            {
                await service.ForgetAsync(cancellation.Token);
                Status.Text = "Сохранённые на этом компьютере токены удалены.";
            }
            else
            {
                if (command == "--google-auth-relogin")
                    await service.SignInAgainAsync(cancellation.Token);
                else
                    await service.GetAccessTokenAsync(cancellation.Token);
                Status.Text = "Токен Google доступен. Доступ к конкретным таблицам не проверялся.";
            }
        }
        catch (OperationCanceledException) { Status.Text = "Вход отменён."; }
        catch (GoogleAuthException error) { Status.Text = error.Message; }
        finally
        {
            CloseButton.Content = "Закрыть";
            active = null;
        }
    }

    private void CloseClick(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        active?.Cancel();
        base.OnClosed(e);
    }
}
