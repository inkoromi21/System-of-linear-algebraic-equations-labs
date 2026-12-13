using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Http;

namespace SlauLab.Data.GoogleAuth;

public sealed class GoogleAuthException(string message) : Exception(message);

public sealed class GoogleAuthorization
{
    internal const string Read = "https://www.googleapis.com/auth/spreadsheets.readonly";
    internal const string Create = "https://www.googleapis.com/auth/drive.file";
    private static readonly string[] Scopes = [Read, Create];
    private readonly Func<ClientSecrets> configuration;
    private readonly ITokenStore store;
    private readonly Action<Uri> launch;
    private readonly Func<HttpMessageHandler> transport;
    private readonly TimeSpan timeout;
    private readonly string? directory;
    private readonly SemaphoreSlim gate = new(1, 1);

    [SupportedOSPlatform("windows")]
    public static GoogleAuthorization ForCurrentUser()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) throw new GoogleAuthException("Недоступен локальный профиль Windows.");
        string folder = Path.Combine(root, "SlauLab", "Google");
        return new(() => ReadConfiguration(Path.Combine(folder, "client.json")), new WindowsTokenStore(folder),
            OpenBrowser, () => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false },
            TimeSpan.FromMinutes(3), folder);
    }

    internal GoogleAuthorization(Func<ClientSecrets> configuration, ITokenStore store, Action<Uri> launch,
        Func<HttpMessageHandler> transport, TimeSpan timeout, string? directory = null)
    {
        this.configuration = configuration;
        this.store = store;
        this.launch = launch;
        this.transport = transport;
        this.timeout = timeout;
        this.directory = directory;
    }

    internal static ClientSecrets ReadConfiguration(string path)
    {
        if (!File.Exists(path))
            throw new GoogleAuthException(@"Не найден %LOCALAPPDATA%\SlauLab\Google\client.json. Сохраните конфигурацию Google Desktop App.");
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 65536) throw new InvalidDataException();
            using var json = JsonDocument.Parse(stream);
            var app = json.RootElement.GetProperty("installed");
            string? id = app.GetProperty("client_id").GetString();
            if (string.IsNullOrWhiteSpace(id) || !id.EndsWith(".apps.googleusercontent.com", StringComparison.Ordinal)
                || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
                throw new InvalidDataException();
            // The file cannot override the browser, callback or token endpoints.
            return new ClientSecrets
            {
                ClientId = id,
                ClientSecret = app.TryGetProperty("client_secret", out var secret) ? secret.GetString() : null
            };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new GoogleAuthException("Проверьте client.json. Нужен JSON клиента Google типа Desktop App.");
        }
    }

    public Task<string> GetAccessTokenAsync(CancellationToken token = default) =>
        RunAsync(ct => AcquireAsync(false, false, ct), token);

    public Task<string> RefreshAfterUnauthorizedAsync(CancellationToken token = default) =>
        RunAsync(ct => AcquireAsync(false, true, ct), token);

    public Task<string> SignInAgainAsync(CancellationToken token = default) =>
        RunAsync(ct => AcquireAsync(true, false, ct), token);

    public Task ForgetAsync(CancellationToken token = default) =>
        RunAsync(_ => { store.Delete(); return Task.FromResult(true); }, token);

    private async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken token)
    {
        if (!await gate.WaitAsync(0, token).ConfigureAwait(false))
            throw new GoogleAuthException("Уже выполняется операция входа Google.");
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            return await Task.Run(async () =>
            {
                using var handle = LockProfile();
                deadline.Token.ThrowIfCancellationRequested();
                return await operation(deadline.Token).ConfigureAwait(false);
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (GoogleAuthException) { throw; }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
        catch (OperationCanceledException)
        {
            throw new GoogleAuthException("Истекло время входа. Если вкладка была закрыта, повторите вход.");
        }
        catch (HttpRequestException)
        {
            throw new GoogleAuthException("Нет ответа от Google. Проверьте подключение к интернету.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // No provider error payload, exception chain or callback URL leaves this boundary.
            throw new GoogleAuthException("Ошибка входа Google. Проверьте настройки и доступ к защищённому хранилищу Windows.");
        }
        finally { gate.Release(); }
    }

    private FileStream? LockProfile()
    {
        if (directory == null) return null;
        Directory.CreateDirectory(directory);
        try { return File.Open(Path.Combine(directory, "oauth.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new GoogleAuthException("Хранилище Google занято. Завершите вход в другом экземпляре приложения."); }
    }

    private async Task<string> AcquireAsync(bool signIn, bool rejected, CancellationToken token)
    {
        var client = configuration();
        var cached = signIn ? null : store.Read();
        if (cached != null && (cached.ClientId != client.ClientId || cached.Scopes == null
            || !Scopes.All(cached.Scopes.Contains) || string.IsNullOrWhiteSpace(cached.Refresh)))
        {
            store.Delete();
            cached = null;
        }
        // Never reuse a rejected bearer after a transient refresh failure.
        if (rejected && cached != null)
        {
            cached.Access = string.Empty;
            store.Write(cached);
        }
        if (cached != null && cached.Expires > DateTimeOffset.UtcNow.AddMinutes(1)
            && !string.IsNullOrWhiteSpace(cached.Access))
            return cached.Access;

        using var flow = new PkceGoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = client, Scopes = Scopes, Prompt = "consent select_account",
            HttpClientFactory = new TokenClientFactory(transport)
        });
        TokenResponse result;
        try
        {
            if (cached == null)
            {
                var (code, verifier, redirectUri) = await RequestCodeAsync(flow, token).ConfigureAwait(false);
                using var exchange = ShortDeadline(token);
                result = await flow.ExchangeCodeForTokenAsync("current", code, verifier, redirectUri, exchange.Token)
                    .ConfigureAwait(false);
            }
            else
            {
                using var exchange = ShortDeadline(token);
                result = await flow.RefreshTokenAsync("current", cached.Refresh, exchange.Token).ConfigureAwait(false);
            }
        }
        catch (TokenResponseException ex) when (ex.Error?.Error == "invalid_grant")
        {
            if (cached != null) store.Delete();
            throw new GoogleAuthException("Доступ истёк или отозван. Повторите вход в Google.");
        }
        catch (TokenResponseException)
        {
            throw new GoogleAuthException("Google отклонил запрос. Проверьте настройки клиента и согласие на доступ.");
        }

        token.ThrowIfCancellationRequested();
        string? refresh = string.IsNullOrWhiteSpace(result.RefreshToken) ? cached?.Refresh : result.RefreshToken;
        if (string.IsNullOrWhiteSpace(result.AccessToken) || string.IsNullOrWhiteSpace(refresh)
            || !string.Equals(result.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase)
            || result.ExpiresInSeconds is null or <= 0 or > 86400)
            throw new GoogleAuthException("Google вернул недействительные данные доступа. Повторите вход.");
        var granted = result.Scope?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? cached?.Scopes;
        if (granted == null || !Scopes.All(granted.Contains))
        {
            if (cached != null) store.Delete();
            throw new GoogleAuthException("Предоставлены не все необходимые разрешения. Повторите вход.");
        }

        store.Write(new StoredTokens
        {
            ClientId = client.ClientId, Access = result.AccessToken, Refresh = refresh,
            Expires = DateTimeOffset.UtcNow.AddSeconds(result.ExpiresInSeconds.Value), Scopes = Scopes
        });
        return result.AccessToken;
    }

    private async Task<(string Code, string Verifier, string RedirectUri)> RequestCodeAsync(
        PkceGoogleAuthorizationCodeFlow flow, CancellationToken token)
    {
        using var callback = new LoopbackCallback();
        var request = (GoogleAuthorizationCodeRequestUrl)flow.CreateAuthorizationCodeRequest(callback.RedirectUri, out var verifier);
        if (request.CodeChallengeMethod != "S256" || string.IsNullOrEmpty(request.CodeChallenge))
            throw new GoogleAuthException("Не удалось создать защищённый запрос PKCE.");
        request.State = callback.State;
        request.AccessType = "offline";
        var url = request.Build();
        if (url.Scheme != "https" || url.Host != "accounts.google.com" || !url.IsDefaultPort)
            throw new GoogleAuthException("Недопустимый адрес входа Google.");
        token.ThrowIfCancellationRequested();
        launch(url);
        string code = await callback.ReceiveAsync(token).ConfigureAwait(false);
        return (code, verifier, callback.RedirectUri);
    }

    private static CancellationTokenSource ShortDeadline(CancellationToken token)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        return deadline;
    }

    private static void OpenBrowser(Uri url)
    {
        try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new GoogleAuthException("Не удалось открыть системный браузер Windows.");
        }
    }

    private sealed class TokenClientFactory(Func<HttpMessageHandler> create) : HttpClientFactory
    {
        protected override HttpMessageHandler CreateHandler(CreateHttpClientArgs args) => new TokenHandler(create());
    }

    private sealed class TokenHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsoluteUri != "https://oauth2.googleapis.com/token")
                throw new GoogleAuthException("Недопустимый адрес обмена токенов.");
            var response = await base.SendAsync(request, token).ConfigureAwait(false);
            try
            {
                if ((int)response.StatusCode is >= 300 and < 400)
                    throw new GoogleAuthException("Перенаправление при обмене токенов запрещено.");
                await response.Content.LoadIntoBufferAsync(32768, token).ConfigureAwait(false);
                return response;
            }
            catch
            {
                response.Dispose();
                throw;
            }
        }
    }
}
