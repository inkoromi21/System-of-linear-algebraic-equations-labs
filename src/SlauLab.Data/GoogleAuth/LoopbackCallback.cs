using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace SlauLab.Data.GoogleAuth;

internal sealed class LoopbackCallback : IDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    internal string RedirectUri { get; }
    internal string State { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    internal LoopbackCallback()
    {
        listener.ExclusiveAddressUse = true;
        listener.Start(4);
        RedirectUri = $"http://{listener.LocalEndpoint}/";
    }

    public void Dispose() => listener.Stop();

    internal async Task<string> ReceiveAsync(CancellationToken token)
    {
        while (true)
        {
            using var connection = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var stream = connection.GetStream();
            string? request;
            try
            {
                request = await ReadHeadersAsync(stream, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
            catch (IOException) { continue; }
            if (request == null) continue;
            string[] lines = request.Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length != 3 || parts[0] != "GET" || !parts[1].StartsWith("/?", StringComparison.Ordinal)
                || parts[2] != "HTTP/1.1") continue;
            var hosts = lines.Where(x => x.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (hosts.Length != 1 || hosts[0][5..].Trim() != listener.LocalEndpoint.ToString()) continue;

            string code;
            try { code = Validate(parts[1][1..], State); }
            catch (GoogleAuthException)
            {
                await RespondAsync(stream, false, timeout.Token).ConfigureAwait(false);
                throw;
            }
            await RespondAsync(stream, true, timeout.Token).ConfigureAwait(false);
            return code;
        }
    }

    internal static string Validate(string query, string state)
    {
        var parameters = HttpUtility.ParseQueryString(query);
        var states = parameters.GetValues("state");
        if (states is not [var received] || !CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(received), Encoding.UTF8.GetBytes(state)))
            throw new GoogleAuthException("Ответ браузера не соответствует запросу входа. Повторите вход.");
        if (parameters.GetValues("error") != null)
            throw new GoogleAuthException("Google не предоставил доступ. Проверьте согласие и список тестовых пользователей.");
        if (parameters.GetValues("code") is not [var code] || string.IsNullOrWhiteSpace(code))
            throw new GoogleAuthException("Google не вернул корректный код авторизации.");
        return code;
    }

    private static async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken token)
    {
        var buffer = new byte[16384];
        int length = 0;
        while (length < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(length), token).ConfigureAwait(false);
            if (read == 0) return null;
            int start = Math.Max(0, length - 3);
            length += read;
            int end = buffer.AsSpan(start, length - start).IndexOf("\r\n\r\n"u8);
            if (end >= 0) return Encoding.ASCII.GetString(buffer, 0, start + end);
        }
        return null;
    }

    private static async Task RespondAsync(NetworkStream stream, bool success, CancellationToken token)
    {
        string status = success ? "200 OK" : "400 Bad Request";
        string text = success ? "Ответ получен. Вернитесь в приложение СЛАУ." : "Вход не выполнен. Вернитесь в приложение СЛАУ.";
        string response = $"HTTP/1.1 {status}\r\nContent-Type: text/plain; charset=utf-8\r\nCache-Control: no-store\r\n" +
            $"Referrer-Policy: no-referrer\r\nConnection: close\r\n\r\n{text}";
        try { await stream.WriteAsync(Encoding.UTF8.GetBytes(response), token).ConfigureAwait(false); }
        catch (IOException) { } // Browser tab closed after the callback.
    }
}
