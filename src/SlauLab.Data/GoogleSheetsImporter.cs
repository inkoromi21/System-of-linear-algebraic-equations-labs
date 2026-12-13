using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Http;
using System.Net;
using System.Text;
using Microsoft.VisualBasic.FileIO;
using SlauLab.Core;
using ImportResult = (SlauLab.Data.SystemTable? Table, string? Error);

namespace SlauLab.Data;

public static class GoogleSheetsImporter
{
    private sealed class AccessRequired : Exception;
    private const int MaxResponseBytes = 5 * 1024 * 1024;
    private const int MaxRedirects = 3;
    private const string AccessError = "Нет доступа к таблице или листу. Возможно, требуется авторизация. Для импорта нужен публичный доступ на просмотр.";
    private const string NetworkError = "Не удалось загрузить таблицу. Проверьте подключение к интернету";
    private const string SizeError = "Размер ответа Google Таблиц превышает 5 МиБ.";

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    internal static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        MaxResponseDrainSize = 0
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    public static Task<ImportResult> ImportAsync(string? link, CancellationToken cancellationToken = default) =>
        ImportAsync(link, Client, cancellationToken, TimeSpan.FromSeconds(15));

    internal static async Task<ImportResult> ImportAsync(
        string? link, HttpClient client, CancellationToken cancellationToken, TimeSpan timeout, GoogleSheetsApi? api = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!GoogleSheetsUrlParser.TryParse(link, out Uri? exportUrl, out string id, out int? gid))
        {
            return Failure("Укажите HTTPS-ссылку на Google Таблицу.");
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);

        try
        {
            ImportResult result = await DownloadAsync(client, exportUrl, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (AccessRequired)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return api == null ? Failure(AccessError) : await api.ReadAsync(id, gid, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure("Истекло время ожидания ответа Google Таблиц. Повторите попытку.");
        }
        catch (HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(NetworkError);
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(NetworkError);
        }
        catch (DecoderFallbackException)
        {
            return Failure("Ответ Google Таблиц содержит некорректный текст UTF-8.");
        }
    }

    private static async Task<ImportResult> DownloadAsync(HttpClient client, Uri exportUrl, CancellationToken cancellationToken)
    {
        Uri requestUrl = exportUrl;
        for (int redirects = 0; ; redirects++)
        {
            using HttpResponseMessage response = await client.GetAsync(
                requestUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
            {
                return await ReadResponseAsync(response, cancellationToken).ConfigureAwait(false);
            }

            if (response.Headers.Location is not Uri location || !Uri.TryCreate(requestUrl, location, out Uri? target))
            {
                return Failure("Google Таблицы вернули некорректное перенаправление.");
            }

            if (GoogleSheetsUrlParser.IsSignInRedirect(target))
            {
                throw new AccessRequired();
            }

            if (redirects == MaxRedirects || !GoogleSheetsUrlParser.IsExportRedirect(target, exportUrl))
            {
                return Failure("Не удалось перейти к CSV-экспорту Google Таблиц.");
            }

            requestUrl = target;
        }
    }

    private static async Task<ImportResult> ReadResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            throw new AccessRequired();
        }

        if (response.StatusCode == HttpStatusCode.BadRequest)
            return Failure("Таблица или выбранный лист недоступны. Проверьте ссылку, gid и права доступа.");

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return Failure($"Не удалось загрузить таблицу. Google Таблицы вернули HTTP {(int)response.StatusCode}.");
        }

        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, "text/html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mediaType, "application/xhtml+xml", StringComparison.OrdinalIgnoreCase))
        {
            throw new AccessRequired();
        }

        if (response.Content.Headers.ContentLength > MaxResponseBytes)
        {
            return Failure(SizeError);
        }

        using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var data = new MemoryStream();
        var buffer = new byte[16 * 1024];
        while (true)
        {
            int remaining = MaxResponseBytes - (int)data.Length;
            int readSize = Math.Min(buffer.Length, remaining + 1);
            int read = await stream.ReadAsync(buffer.AsMemory(0, readSize), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (read > remaining)
            {
                return Failure(SizeError);
            }

            data.Write(buffer, 0, read);
        }

        string csv = Utf8.GetString(data.GetBuffer(), 0, (int)data.Length);
        if (csv.TrimStart('\uFEFF').AsSpan().TrimStart().StartsWith("<", StringComparison.Ordinal))
        {
            throw new AccessRequired();
        }

        return ReadCsv(csv, cancellationToken);
    }

    private static ImportResult Failure(string message) => (null, message);

    private static ImportResult ReadCsv(string csv, CancellationToken token)
    {
        // A numeric cell cannot span lines. TextFieldParser alone skips blank records.
        using var lines = new StringReader(csv.TrimStart('\uFEFF'));
        var rows = new List<string[]>();
        while (lines.ReadLine() is { } line)
        {
            token.ThrowIfCancellationRequested();
            if (rows.Count >= LinearSystem.MaxSize)
                return Failure("Слишком много строк. Допустимо от 2 до 50.");
            if (string.IsNullOrWhiteSpace(line))
                return Failure($"Строка {rows.Count + 1} пуста.");
            // At most 51 fields, each with at most one quoted decimal comma.
            if (line.AsSpan().Count(',') > LinearSystem.MaxSize * 2 + 1)
                return Failure($"Слишком много разделителей в строке {rows.Count + 1}.");

            using var parser = new TextFieldParser(new StringReader(line))
            {
                TextFieldType = FieldType.Delimited,
                HasFieldsEnclosedInQuotes = true,
                TrimWhiteSpace = false
            };
            parser.SetDelimiters(",");
            try
            {
                var fields = parser.ReadFields();
                if (fields == null || rows.Count > 0 && fields.Length != rows[0].Length)
                    return Failure($"Неверное количество столбцов в строке {rows.Count + 1}.");
                rows.Add(fields);
            }
            catch (MalformedLineException)
            {
                return Failure($"Некорректный CSV в строке {rows.Count + 1}. Проверьте кавычки.");
            }
        }

        if (rows.Count == 0) return Failure("Выбранный лист пуст.");
        return SystemTableReader.Read(rows.Count, rows[0].Length,
            (i, j) => (rows[i - 1][j - 1], null), token);
    }
}

public static class GoogleSheetsUrlParser
{
    private const string SheetsHost = "docs.google.com";

    public static bool TryCreateExportUrl(string? link, [NotNullWhen(true)] out Uri? exportUrl) =>
        TryParse(link, out exportUrl, out _, out _);

    internal static bool TryParse(string? link, [NotNullWhen(true)] out Uri? exportUrl, out string id, out int? sheetId)
    {
        exportUrl = null;
        id = "";
        sheetId = null;
        if (!Uri.TryCreate(link?.Trim(), UriKind.Absolute, out Uri? source)
            || !IsStandardHttps(source) || !HasHost(source, SheetsHost))
        {
            return false;
        }

        string[] path = source.AbsolutePath.TrimEnd('/').Split('/');
        // Google also emits account-specific /spreadsheets/u/0/d/... links.
        int d = path.Length >= 5 && path[2] == "u" && path[3].Length > 0 && path[3].All(char.IsAsciiDigit) ? 4 : 2;
        if (path.Length < d + 2 || path.Length > d + 3 || path[1] != "spreadsheets" || path[d] != "d")
            return false;
        id = path[d + 1];
        string action = path.Length == d + 3 ? path[d + 2] : "";
        if (id.Length == 0 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            || action is not ("" or "edit" or "view" or "preview" or "copy" or "export"))
            return false;

        string[] query = source.Query.TrimStart('?').Split('&');
        string[] fragment = source.Fragment.TrimStart('#').Split('&');
        if ((action == "export" && !query.Contains("format=csv"))
            || !TryReadGid(query, out string? queryGid)
            || !TryReadGid(fragment, out string? fragmentGid)
            || queryGid != null && fragmentGid != null && queryGid != fragmentGid)
        {
            return false;
        }

        string? gid = queryGid ?? fragmentGid;
        if (gid != null) sheetId = int.Parse(gid, System.Globalization.CultureInfo.InvariantCulture);
        string gidParameter = gid is null ? string.Empty : $"&gid={gid}";
        exportUrl = new Uri($"https://{SheetsHost}/spreadsheets/d/{id}/export?format=csv{gidParameter}");
        return true;
    }

    internal static bool IsSignInRedirect(Uri target) =>
        HasHost(target, "accounts.google.com")
        || (HasHost(target, SheetsHost) && target.AbsolutePath.StartsWith("/ServiceLogin", StringComparison.OrdinalIgnoreCase));

    internal static bool IsExportRedirect(Uri target, Uri exportUrl)
    {
        if (!IsStandardHttps(target))
        {
            return false;
        }

        if (HasHost(target, SheetsHost))
        {
            return target.AbsolutePath == exportUrl.AbsolutePath;
        }

        const string prefix = "doc-";
        const string suffix = "-sheets.googleusercontent.com";
        string host = target.IdnHost;
        return HasHost(target, "sheets.googleusercontent.com")
            || (host.Length > prefix.Length + suffix.Length
                && host.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                && host[prefix.Length..^suffix.Length].All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));
    }

    private static bool IsStandardHttps(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0;

    private static bool HasHost(Uri uri, string host) => uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase);

    private static bool TryReadGid(string[] parameters, out string? gid)
    {
        gid = null;
        foreach (string parameter in parameters)
        {
            int separator = parameter.IndexOf('=');
            string name = separator < 0 ? parameter : parameter[..separator];
            if (!Uri.UnescapeDataString(name).Equals("gid", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string value = separator < 0 ? string.Empty : Uri.UnescapeDataString(parameter[(separator + 1)..]);
            if (gid is not null || value.Length == 0 || !value.All(char.IsAsciiDigit) || !int.TryParse(value, out _))
            {
                return false;
            }

            gid = value;
        }

        return true;
    }
}
