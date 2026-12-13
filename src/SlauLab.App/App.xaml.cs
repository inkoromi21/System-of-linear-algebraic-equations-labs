using System.Windows;
using SlauLab.Data;
using SlauLab.Data.GoogleAuth;

namespace SlauLab.App;

public partial class App : Application
{
    private readonly Lazy<GoogleAuthorization> google = new(GoogleAuthorization.ForCurrentUser);
    internal GoogleAuthorization Google => google.Value;

    private GoogleSheetsApi? sheets;
    internal GoogleSheetsApi Sheets => sheets ??= new GoogleSheetsApi(() => Google);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is ["--google-auth-check" or "--google-auth-relogin" or "--google-auth-clear"])
            new GoogleAuthCheckWindow(e.Args[0]).Show();
        else
            new MainWindow().Show();
    }
}
