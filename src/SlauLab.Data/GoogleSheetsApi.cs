using ClosedXML.Excel;
using SlauLab.Data.GoogleAuth;
using System.Net.Http.Headers;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace SlauLab.Data;

public sealed class GoogleSheetsApi
{
    private const string Endpoint = "https://sheets.googleapis.com/v4/spreadsheets";
    internal const string Unknown = "Не удалось подтвердить создание таблицы. Проверьте Google Диск перед повторным экспортом.";
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxResponseDrainSize = 0
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private readonly HttpClient http;
    private readonly Func<bool, CancellationToken, Task<string>> getToken;
    private readonly TimeSpan timeout;

    public GoogleSheetsApi(Func<GoogleAuthorization> auth)
        : this(Client, (refresh, ct) => refresh ? auth().RefreshAfterUnauthorizedAsync(ct)
            : auth().GetAccessTokenAsync(ct), TimeSpan.FromSeconds(30)) { }

    internal GoogleSheetsApi(HttpClient http, Func<bool, CancellationToken, Task<string>> getToken, TimeSpan timeout)
    {
        this.http = http;
        this.getToken = getToken;
        this.timeout = timeout;
    }

    private sealed class ApiError(string message) : Exception(message);

    internal async Task<(SystemTable? Table, string? Error)> ReadAsync(string id, int? gid, CancellationToken token)
    {
        try
        {
            var book = await SendAsync($"/{id}?fields=sheets(properties(sheetId,index,title))", null, token).ConfigureAwait(false);
            var sheet = book.GetProperty("sheets").EnumerateArray().Select(s => s.GetProperty("properties"))
                .FirstOrDefault(p => gid.HasValue
                    ? p.GetProperty("sheetId").GetInt32() == gid.Value
                    : !p.TryGetProperty("index", out var index) || index.GetInt32() == 0);
            if (sheet.ValueKind == JsonValueKind.Undefined)
                return (null, "Выбранный лист не найден. Проверьте gid в ссылке.");

            string? name = sheet.GetProperty("title").GetString();
            if (string.IsNullOrEmpty(name)) return (null, "Не удалось определить имя выбранного листа.");
            string range = Uri.EscapeDataString("'" + name.Replace("'", "''") + "'");
            var data = await SendAsync($"/{id}/values/{range}?majorDimension=ROWS&valueRenderOption=UNFORMATTED_VALUE&dateTimeRenderOption=FORMATTED_STRING",
                null, token).ConfigureAwait(false);
            if (!data.TryGetProperty("values", out var rows) || rows.GetArrayLength() == 0)
                return (null, "Выбранный лист пуст.");
            int n = rows.GetArrayLength();
            if (n is < 2 or > 50) return (null, "Нужны от 2 до 50 строк без заголовков.");
            int columns = rows.EnumerateArray().Max(r => r.GetArrayLength());
            return SystemTableReader.Read(n, columns, (i, j) =>
            {
                var row = rows[i - 1];
                if (row.GetArrayLength() < j) return (null, null);
                var cell = row[j - 1];
                if (cell.ValueKind == JsonValueKind.Number && SystemTableReader.TryStoredNumber(cell.GetRawText(), out double value))
                    return (NumericInput.Format(value), null);
                return (cell.ValueKind == JsonValueKind.String ? cell.GetString() : null, null);
            }, token);
        }
        catch (ApiError ex) { return (null, ex.Message); }
        catch (GoogleAuthException ex) { return (null, ex.Message); }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return (null, "Некорректный ответ Google Таблиц.");
        }
    }

    internal async Task<(Uri? Url, string? Error)> CreateAsync(ExportSnapshot table, CancellationToken token)
    {
        var (payload, error) = GoogleSheetDocument.Build(table, token);
        if (payload == null) return (null, error);
        try
        {
            var response = await SendAsync("?fields=spreadsheetId", payload, token).ConfigureAwait(false);
            string? id = response.GetProperty("spreadsheetId").GetString();
            if (string.IsNullOrEmpty(id) || id.Length > 256 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return (null, Unknown);
            return (new Uri($"https://docs.google.com/spreadsheets/d/{id}/edit"), null);
        }
        catch (ApiError ex) { return (null, ex.Message); }
        catch (GoogleAuthException ex) { return (null, ex.Message); }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException) { return (null, Unknown); }
    }

    private async Task<JsonElement> SendAsync(string suffix, byte[]? body, CancellationToken token)
    {
        bool create = body != null;
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            string access = await getToken(attempt != 0, token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(create ? HttpMethod.Post : HttpMethod.Get, Endpoint + suffix);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            if (body != null)
                request.Content = new ByteArrayContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            token.ThrowIfCancellationRequested();
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                    .ConfigureAwait(false);
                // Only an explicit authentication rejection permits a second POST.
                if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0) continue;
                if (!response.IsSuccessStatusCode)
                    throw new ApiError(response.StatusCode switch
                    {
                        HttpStatusCode.Unauthorized => "Google отклонил токен. Повторите вход.",
                        HttpStatusCode.Forbidden => "Нет доступа. Проверьте разрешения аккаунта и доступность Google Sheets API.",
                        HttpStatusCode.NotFound => "Таблица не найдена или недоступна этому аккаунту.",
                        HttpStatusCode.TooManyRequests => "Превышен лимит запросов Google. Повторите позже.",
                        HttpStatusCode.BadRequest => "Google отклонил данные или диапазон листа.",
                        _ => create ? Unknown : $"Ошибка Google Sheets API (HTTP {(int)response.StatusCode})."
                    });

                await response.Content.LoadIntoBufferAsync(5 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
                byte[] json = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
                return JsonSerializer.Deserialize<JsonElement>(json);
            }
            catch (OperationCanceledException) when (create)
            {
                throw new ApiError(Unknown);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new ApiError("Истекло время ожидания Google Sheets API.");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException)
            {
                throw new ApiError(create ? Unknown : "Не удалось прочитать ответ Google. Проверьте сеть и размер таблицы (до 5 МиБ).");
            }
        }
    }
}

internal static class GoogleSheetDocument
{
    private static readonly JsonSerializerOptions Options = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly object Plain = Format();
    private static readonly object RightSide = Format(fill: 0xE8F2FE);
    private static readonly object Header = Format(fill: 0xE9EBED, header: true);
    private static readonly object Timing = Format(timing: true);

    internal static (byte[]? Payload, string? Error) Build(ExportSnapshot table, CancellationToken token)
    {
        int n = table.Size;
        var inputs = new object?[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 0; j <= n; j++)
            {
                if (!NumericInput.TryNumber(table[i, j], out var value))
                    return (null, $"Ячейка {XLHelper.GetColumnLetterFromNumber(j + 1)}{i + 1} пуста или содержит некорректное число.");
                inputs[i, j] = value;
            }
        }

        string? error = SpreadsheetResults.Build(n, table.Results, out var comparison);
        if (error != null) return (null, error);
        var document = new
        {
            properties = new { title = $"СЛАУ {n} × {n} — {DateTime.Now:dd.MM.yyyy HH-mm-ss}" },
            sheets = new[] { Sheet("Исходные данные", 0, inputs), Sheet("Результаты", 1, comparison) }
        };
        return (JsonSerializer.SerializeToUtf8Bytes(document, Options), null);
    }

    private static object Sheet(string title, int index, object?[,] cells)
    {
        int rowCount = cells.GetLength(0), columnCount = cells.GetLength(1);
        var rowData = new object[rowCount];
        for (int i = 0; i < rowCount; i++)
        {
            var values = new object[columnCount];
            for (int j = 0; j < columnCount; j++)
            {
                object? value = cells[i, j] switch
                {
                    double number => new { numberValue = number },
                    string text => new { stringValue = text },
                    _ => null
                };
                object format = index == 0 ? (j == columnCount - 1 ? RightSide : Plain)
                    : i == 0 ? Header : i == rowCount - 2 ? Timing : Plain;
                values[j] = new { userEnteredValue = value, userEnteredFormat = format };
            }
            rowData[i] = new { values };
        }
        var columnMetadata = Enumerable.Range(0, columnCount)
            .Select(j => new { pixelSize = index == 0 ? 168 : j == 0 ? 118 : 252 });
        return new
        {
            properties = new { title, index, gridProperties = new { rowCount, columnCount } },
            data = new[] { new { rowData, columnMetadata } }
        };
    }

    private static object Format(int? fill = null, bool header = false, bool timing = false)
    {
        static object Color(int rgb) => new
        {
            rgbColor = new { red = (rgb >> 16) / 255.0, green = ((rgb >> 8) & 255) / 255.0, blue = (rgb & 255) / 255.0 }
        };
        var line = new { style = "SOLID", colorStyle = Color(0xD5D9DF) };
        return new
        {
            borders = new { top = timing ? line with { style = "SOLID_MEDIUM" } : line, bottom = line, left = line, right = line },
            backgroundColorStyle = fill.HasValue ? Color(fill.Value) : null,
            textFormat = header ? new { bold = true } : null,
            horizontalAlignment = header ? "CENTER" : null
        };
    }
}
