using ClosedXML.Excel;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;
using DocumentFormat.OpenXml;
using System.IO.Compression;
using System.Xml.Linq;

namespace SlauLab.Data;

public static class ExcelSystemImporter
{
    private const int MaxFileSize = 32 * 1024 * 1024;
    private const int MaxExpandedSize = 128 * 1024 * 1024;
    private const string Unreadable = "Не удалось прочитать книгу Excel. Файл повреждён, защищён паролем или имеет неверный формат.";

    public static (SystemTable? Table, string? Error) Import(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return (null, "Выберите книгу Excel в формате .xlsx.");

        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length == 0) return (null, "Файл Excel пуст.");
            if (stream.Length > MaxFileSize || ExceedsExpandedLimit(stream, token))
                return (null, "Слишком большая книга Excel. Допустимо 32 МиБ для файла и 128 МиБ после распаковки.");

            stream.Position = 0;
            token.ThrowIfCancellationRequested();
            using var workbook = new XLWorkbook(stream);
            token.ThrowIfCancellationRequested();
            var sheet = workbook.Worksheets.MinBy(s => s.Position);
            if (sheet == null) return (null, "В книге нет рабочих листов.");
            var result = ReadSheet(sheet, token);
            if (result.Table == null) return result;

            // ClosedXML has already converted numeric cells to double. Verify the original
            // literals of the selected worksheet before accepting the candidate.
            stream.Position = 0;
            using var document = SpreadsheetDocument.Open(stream, false);
            var book = document.WorkbookPart!;
            var part = book.Workbook.Sheets!.Elements<Sheet>()
                .Select(s => book.GetPartById(s.Id!.Value!)).OfType<WorksheetPart>().First();
            using var reader = OpenXmlReader.Create(part);
            while (reader.Read())
            {
                token.ThrowIfCancellationRequested();
                if (!reader.IsStartElement || reader.ElementType != typeof(Cell)) continue;
                var cell = (Cell)reader.LoadCurrentElement()!;
                if (cell.DataType != null && cell.DataType.Value != CellValues.Number) continue;
                if (cell.CellValue is { } raw && !SystemTableReader.TryStoredNumber(raw.Text, out _))
                    return (null, $"Число в ячейке {cell.CellReference} невозможно представить без потери значения.");
            }
            return result;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return (null, ex switch
            {
                FileNotFoundException or DirectoryNotFoundException => "Файл Excel не найден.",
                UnauthorizedAccessException => "Нет доступа к файлу Excel.",
                IOException => "Не удалось открыть файл Excel. Проверьте доступ к файлу и не занят ли он другой программой.",
                _ => Unreadable
            });
        }
    }

    private static bool ExceedsExpandedLimit(Stream stream, CancellationToken token)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        long remaining = MaxExpandedSize;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            remaining -= entry.Length;
            if (remaining < 0) return true;
        }

        // Do not accept a macro-enabled workbook or a template renamed to .xlsx.
        using var types = archive.GetEntry("[Content_Types].xml")?.Open() ?? throw new InvalidDataException();
        const string workbookType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml";
        if (!XDocument.Load(types).Root!.Elements().Any(e => (string?)e.Attribute("ContentType") == workbookType))
            throw new InvalidDataException();
        return false;
    }

    private static (SystemTable? Table, string? Error) ReadSheet(IXLWorksheet sheet, CancellationToken token)
    {
        var used = sheet.RangeUsed(XLCellsUsedOptions.Contents);
        if (used == null) return (null, "Первый лист Excel пуст.");
        int n = used.RangeAddress.LastAddress.RowNumber;
        int columns = used.RangeAddress.LastAddress.ColumnNumber;
        if (sheet.MergedRanges.Any())
            return (null, "На первом листе не должно быть объединённых ячеек.");

        return SystemTableReader.Read(n, columns, (i, j) =>
        {
            var cell = sheet.Cell(i, j);
            if (cell.HasFormula)
                return (null, $"Ячейка {cell.Address} содержит формулу. Вставьте её числовое значение.");
            var value = cell.CachedValue;
            if (value.IsNumber && double.IsFinite(value.GetNumber()))
                return (NumericInput.Format(value.GetNumber()), null);
            return (value.IsText ? value.GetText() : null, null);
        }, token);
    }
}

internal static class ExcelSystemExporter
{
    // Excel numeric literals do not support subnormals or the full upper range of double.
    private static bool FitsExcel(double value) =>
        value == 0 || Math.Abs(value) is >= 2.2251e-308 and <= 9.99999999999999e307;

    internal static string? Save(string path, ExportSnapshot table, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(path) || !string.Equals(Path.GetExtension(path), ".xlsx", StringComparison.OrdinalIgnoreCase))
            return "Для экспорта выберите файл с расширением .xlsx.";

        string? temporary = null;
        try
        {
            token.ThrowIfCancellationRequested();
            using var book = new XLWorkbook();
            var error = WriteInputs(book.AddWorksheet("Исходные данные"), table, token)
                ?? WriteResults(book.AddWorksheet("Результаты"), table.Size, table.Results);
            if (error != null) return error;

            token.ThrowIfCancellationRequested();
            string target = Path.GetFullPath(path);
            string staging = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                temporary = staging;
                book.SaveAs(stream);
            }

            // On Unix a rename alone can replace a file held open exclusively.
            if (File.Exists(target))
            {
                using var check = File.Open(target, FileMode.Open, FileAccess.Write, FileShare.None);
            }
            token.ThrowIfCancellationRequested();
            File.Move(staging, target, overwrite: true);
            temporary = null;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "Нет прав для записи файла Excel. Выберите другую папку.";
        }
        catch (DirectoryNotFoundException)
        {
            return "Папка для сохранения файла Excel не найдена.";
        }
        catch (IOException)
        {
            return "Не удалось записать файл Excel. Закройте открытую книгу и проверьте доступ к папке и свободное место.";
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return "Не удалось создать книгу Excel. Проверьте имя файла и папку.";
        }
        finally
        {
            if (temporary != null)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    private static string? WriteInputs(IXLWorksheet sheet, ExportSnapshot table, CancellationToken token)
    {
        int n = table.Size;
        for (int i = 1; i <= n; i++)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 1; j <= n + 1; j++)
            {
                string text = table[i - 1, j - 1];
                var cell = sheet.Cell(i, j);
                if (!NumericInput.TryNumber(text, out double value))
                    return $"Ячейка {cell.Address} пуста или содержит некорректное число.";
                if (!FitsExcel(value))
                    return $"Число в ячейке {cell.Address} выходит за допустимый диапазон Excel.";
                cell.Value = value;
            }
        }
        sheet.Columns(1, n + 1).Width = 23;
        StyleGrid(sheet.Range(1, 1, n, n + 1));
        sheet.Range(1, n + 1, n, n + 1).Style.Fill.BackgroundColor = XLColor.FromHtml("#E8F2FE");
        return null;
    }

    private static string? WriteResults(IXLWorksheet sheet, int n, IReadOnlyList<MethodRun> results)
    {
        var error = SpreadsheetResults.Build(n, results, out var cells);
        if (error != null) return error;
        for (int i = 0; i < n + 3; i++)
            for (int j = 0; j < 4; j++)
            {
                if (cells[i, j] is double number)
                {
                    if (!FitsExcel(number)) return "Результат выходит за допустимый диапазон Excel.";
                    sheet.Cell(i + 1, j + 1).Value = number;
                }
                else if (cells[i, j] is string text) sheet.Cell(i + 1, j + 1).Value = text;
            }

        sheet.Column(1).Width = 16;
        sheet.Columns(2, 4).Width = 34;
        StyleGrid(sheet.Range(1, 1, n + 3, 4));
        var header = sheet.Range(1, 1, 1, 4).Style;
        header.Fill.BackgroundColor = XLColor.FromHtml("#E9EBED");
        header.Font.Bold = true;
        header.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        sheet.Range(n + 2, 1, n + 2, 4).Style.Border.TopBorder = XLBorderStyleValues.Medium;
        return null;
    }

    private static void StyleGrid(IXLRange range)
    {
        var border = range.Style.Border;
        border.OutsideBorder = XLBorderStyleValues.Thin;
        border.InsideBorder = XLBorderStyleValues.Thin;
        border.OutsideBorderColor = XLColor.FromHtml("#BFC8D1");
        border.InsideBorderColor = XLColor.FromHtml("#D5D9DF");
    }
}
