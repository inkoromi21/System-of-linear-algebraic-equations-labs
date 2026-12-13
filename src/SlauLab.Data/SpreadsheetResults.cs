using SlauLab.Core;

namespace SlauLab.Data;

internal static class SpreadsheetResults
{
    private static readonly (SolutionMethod Method, string Label)[] Methods =
    [
        (SolutionMethod.GaussianElimination, "Гаусс"),
        (SolutionMethod.GaussJordan, "Жордан — Гаусс"),
        (SolutionMethod.Cramer, "Крамер")
    ];

    internal static string? Build(int n, IReadOnlyList<MethodRun> results, out object?[,] cells)
    {
        cells = new object?[n + 3, 4];
        cells[0, 0] = "X";
        for (int i = 1; i <= n; i++)
            cells[i, 0] = "x" + SystemTable.Subscript(i);
        cells[n + 1, 0] = "Время, мкс";
        cells[n + 2, 0] = "Статус";

        for (int j = 0; j < Methods.Length; j++)
        {
            int column = j + 1;
            var (method, label) = Methods[j];
            cells[0, column] = label;
            var measurement = results.SingleOrDefault(r => r.Method == method);
            if (measurement == null) continue;
            var result = measurement.Result;
            if (measurement.ElapsedTicks < 0 || result?.Status == SolveStatus.UniqueSolution && result.Solution?.Count != n)
                return $"Некорректные данные метода «{label}».";
            if (result?.Solution is { } solution)
            {
                for (int i = 0; i < n; i++)
                {
                    if (!double.IsFinite(solution[i]))
                        return $"Результат метода «{label}» для x{SystemTable.Subscript(i + 1)} должен быть конечным числом.";
                    cells[i + 1, column] = solution[i];
                }
            }
            cells[n + 1, column] = measurement.Microseconds;
            cells[n + 2, column] = ResultDisplay.Status(result?.Status);
        }

        return null;
    }
}

// Capture on the session's owning thread before dispatching either exporter.
internal sealed class ExportSnapshot
{
    private readonly string[,] inputs;
    internal int Size => inputs.GetLength(0);
    internal string this[int row, int column] => inputs[row, column];
    internal IReadOnlyList<MethodRun> Results { get; }

    internal ExportSnapshot(SystemSession session)
    {
        var table = session.Table;
        inputs = new string[table.Size, table.Size + 1];
        for (int i = 0; i < table.Size; i++)
        {
            for (int j = 0; j < table.Size; j++)
                inputs[i, j] = table.Rows[i].A[j];
            inputs[i, table.Size] = table.Rows[i].B;
        }
        // Completed batches and their SolveResult vectors are read-only and replaced as a unit.
        Results = session.LastCalculation;
    }
}
