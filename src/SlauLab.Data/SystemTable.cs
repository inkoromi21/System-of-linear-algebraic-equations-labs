using ClosedXML.Excel;
using SlauLab.Core;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SlauLab.Data;

public sealed class SystemTable
{
    public int Size => Rows.Count;
    public IReadOnlyList<MatrixInputRow> Rows { get; }
    public IReadOnlyList<ResultRow> Results { get; private set; }
    internal event Action? Changed;

    internal void ResetResults() => Results = Results.Select(r => new ResultRow(r.Label)).ToArray();

    internal void Display(IReadOnlyList<MethodRun> runs, int digits)
    {
        ResetResults();
        foreach (var run in runs)
        {
            if (run.Result?.Solution is { } solution)
            {
                for (int i = 0; i < Size; i++)
                    Results[i].Set(run.Method, ResultDisplay.Component(solution[i], digits));
            }
            else
                Results[0].Set(run.Method, ResultDisplay.Status(run.Result?.Status));

            Results[^1].Set(run.Method, ResultDisplay.Time(run.Microseconds));
        }
    }

    public SystemTable() : this(3, null) { }

    internal SystemTable(int size, SystemTable? previous)
    {
        var rows = new MatrixInputRow[size];
        var results = new ResultRow[size + 1];
        for (int i = 0; i < size; i++)
        {
            var row = new MatrixInputRow(i + 1, size);
            if (previous != null && i < previous.Size)
            {
                var old = previous.Rows[i];
                for (int j = 0; j < Math.Min(size, previous.Size); j++) row.A[j] = old.A[j];
                row.B = old.B;
            }

            row.Changed = () => Changed?.Invoke();
            rows[i] = row;
            results[i] = new ResultRow("x" + Subscript(i + 1));
        }

        results[size] = new ResultRow("Время, мкс");
        Rows = rows;
        Results = results;
    }

    public SystemTable Resize(string text)
    {
        if (!NumericInput.TryInteger(NumericField.Size, text, out int size)
            || size == Size)
            return this;

        return new SystemTable(size, this);
    }

    public static string Subscript(int number) =>
        new(number.ToString(CultureInfo.InvariantCulture).Select(c => "₀₁₂₃₄₅₆₇₈₉"[c - '0']).ToArray());
}

public sealed class MatrixInputRow
{
    internal Action? Changed { get; set; }
    public int Number { get; }
    public Coefficients A { get; }
    public string B
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            Changed?.Invoke();
        }
    } = "";

    internal MatrixInputRow(int number, int size)
    {
        Number = number;
        A = new Coefficients(size, () => Changed?.Invoke());
    }
}

public sealed class Coefficients(int size, Action changed) : IReadOnlyList<string>
{
    private readonly string[] values = Enumerable.Repeat("", size).ToArray();
    public int Count => values.Length;
    public int Length => Count;
    public string this[int index]
    {
        get => values[index];
        set
        {
            if (values[index] == value) return;
            values[index] = value;
            changed();
        }
    }

    public IEnumerator<string> GetEnumerator() => ((IEnumerable<string>)values).GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

public sealed record ResultRow(string Label)
{
    public string Gaussian { get; set; } = "";
    public string Jordan { get; set; } = "";
    public string Cramer { get; set; } = "";

    internal void Set(SolutionMethod method, string text)
    {
        switch (method)
        {
            case SolutionMethod.GaussianElimination: Gaussian = text; break;
            case SolutionMethod.GaussJordan: Jordan = text; break;
            case SolutionMethod.Cramer: Cramer = text; break;
        }
    }
}

public enum NumericField { Decimal, Size, DecimalPlaces }

public static class NumericInput
{
    private static readonly Regex DecimalSyntax = new(
        @"\A[+-]?[0-9]*(?:[.,][0-9]*)?\z", RegexOptions.NonBacktracking);

    public static bool TryInteger(NumericField field, string text, out int value)
    {
        value = 0;
        return text.All(char.IsAsciiDigit)
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value)
            && field switch
            {
                NumericField.Size => value is >= 2 and <= 50,
                NumericField.DecimalPlaces => value is >= 0 and <= 15,
                _ => false
            };
    }

    public static bool TryNumber(string text, out double value)
    {
        value = 0;
        if (text.Length == 0 || !char.IsAsciiDigit(text[^1]) || !DecimalSyntax.IsMatch(text))
            return false;

        return TryFinite(text, out value);
    }

    private static bool TryFinite(string text, out double value)
    {
        const NumberStyles styles = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        return double.TryParse(text.Replace(',', '.'), styles, CultureInfo.InvariantCulture, out value)
            && double.IsFinite(value)
            && (value != 0 || !text.Any(c => c is >= '1' and <= '9'));
    }

    public static bool AcceptInsertion(NumericField field, string current, int start, int length,
        string inserted, bool paste)
    {
        string candidate = current.Remove(start, length).Insert(start, inserted);
        if (field != NumericField.Decimal)
        {
            // Validate the whole typed size on commit. Dropping the 1 in 51 would apply 5.
            return paste ? TryInteger(field, candidate, out _) : candidate.All(char.IsAsciiDigit);
        }

        if (paste) return TryNumber(candidate, out _);
        if (!DecimalSyntax.IsMatch(candidate)) return false;
        return !candidate.Any(char.IsAsciiDigit) || TryFinite(candidate, out _);
    }

    public static bool IsValidRange(string from, string to) =>
        TryNumber(from, out double min) && TryNumber(to, out double max) && min <= max;

    // The editor disallows exponents. Keep the round-trip digits even for subnormals.
    internal static string Format(double value)
    {
        if (double.IsInteger(value)) return value.ToString("F0", CultureInfo.InvariantCulture);
        string text = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        int e = text.IndexOf('E');
        if (e >= 0)
        {
            int exponent = int.Parse(text.AsSpan(e + 1), CultureInfo.InvariantCulture);
            text = "0," + new string('0', -exponent - 1) + text[..e].Replace(".", "");
        }
        return (value < 0 ? "-" : "") + text.Replace('.', ',');
    }
}

internal static class SystemTableReader
{
    // XML and JSON numbers can have exponents. A nonzero mantissa must not silently become zero.
    internal static bool TryStoredNumber(string text, out double value)
    {
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
            || !double.IsFinite(value)) return false;
        if (value != 0) return true;
        int exponent = text.AsSpan().IndexOfAny('e', 'E');
        var mantissa = exponent < 0 ? text.AsSpan() : text.AsSpan(0, exponent);
        return !mantissa.ContainsAnyInRange('1', '9');
    }

    internal static (SystemTable? Table, string? Error) Read(int n, int columns,
        Func<int, int, (string? Text, string? Error)> readCell, CancellationToken token)
    {
        if (n is < LinearSystem.MinSize or > LinearSystem.MaxSize || columns != n + 1)
            return (null, $"От A1 найдено {n} строк и {columns} столбцов. Нужны от 2 до 50 строк, столбцов на один больше, без заголовков. Последний столбец — B.");

        var table = new SystemTable(n, null);
        for (int i = 1; i <= n; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = table.Rows[i - 1];
            for (int j = 1; j <= columns; j++)
            {
                var (text, error) = readCell(i, j);
                if (error != null) return (null, error);
                if (text == null || !NumericInput.TryNumber(text, out _))
                    return (null, $"Ячейка {XLHelper.GetColumnLetterFromNumber(j)}{i} пуста или содержит недопустимое значение. Требуется конечное число.");
                if (j == columns) row.B = text;
                else row.A[j - 1] = text;
            }
        }
        return (table, null);
    }
}
