using SlauLab.Core;
using System.Diagnostics;
using System.Globalization;

namespace SlauLab.Data;

public sealed record MethodRun(SolutionMethod Method, SolveResult? Result, long ElapsedTicks, string? Error)
{
    public double Microseconds => ElapsedTicks * 1_000_000d / Stopwatch.Frequency;
}

internal sealed class CalculationRunner(params ILinearSystemSolver[] solvers)
{
    internal static readonly CalculationRunner Default = new(
        new GaussianEliminationSolver(), new GaussJordanSolver(), new CramerSolver());

    // A cancelled worker may still be leaving Solve when the next run is requested.
    private readonly SemaphoreSlim serial = new(1, 1);
    private bool warmed;

    internal (IReadOnlyList<MethodRun>? Runs, string? Message) Run(SystemTable input, CancellationToken token)
    {
        int n = input.Size;
        var a = new double[n, n];
        var b = new double[n];
        for (int i = 0; i < n; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = input.Rows[i];
            for (int j = 0; j < n; j++)
                if (!NumericInput.TryNumber(row.A[j], out a[i, j]))
                    return (null, $"Строка {i + 1}, столбец A{SystemTable.Subscript(j + 1)}. Введите конечное число.");
            if (!NumericInput.TryNumber(row.B, out b[i]))
                return (null, $"Строка {i + 1}, столбец B. Введите конечное число.");
        }

        var system = new LinearSystem(a, b);
        serial.Wait(token);
        try
        {
            if (!warmed)
            {
                var sample = new LinearSystem(new double[,] { { 2, 1 }, { 1, 3 } }, [1, -2]);
                foreach (var solver in solvers)
                {
                    token.ThrowIfCancellationRequested();
                    // Discard both the sample result and its timing, even if a method fails.
                    Measure(solver, sample, token);
                }
                warmed = true;
            }

            var runs = new MethodRun[solvers.Length];
            for (int i = 0; i < solvers.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                runs[i] = Measure(solvers[i], system, token);
            }
            token.ThrowIfCancellationRequested();
            return (Array.AsReadOnly(runs), ResultComparison.Warning(system, runs));
        }
        finally { serial.Release(); }
    }

    private static MethodRun Measure(ILinearSystemSolver solver, LinearSystem system, CancellationToken token)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            var result = solver.Solve(system, token);
            long ticks = Stopwatch.GetTimestamp() - start;
            return new MethodRun(solver.Method, result, ticks, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            long ticks = Stopwatch.GetTimestamp() - start;
            return new MethodRun(solver.Method, null, ticks, error.GetType().Name);
        }
    }
}

internal static class ResultComparison
{
    private static string Name(MethodRun run) => run.Method switch
    {
        SolutionMethod.GaussianElimination => "Гаусс",
        SolutionMethod.GaussJordan => "Жордан — Гаусс",
        SolutionMethod.Cramer => "Крамер",
        _ => throw new ArgumentOutOfRangeException()
    };

    internal static string? Warning(LinearSystem system, IReadOnlyList<MethodRun> runs)
    {
        var warnings = new List<string>();
        if (runs.Any(r => r.Result == null) || runs.Select(r => r.Result?.Status).Distinct().Count() > 1)
            warnings.Add(string.Join(Environment.NewLine, runs.Select(r =>
                $"{Name(r)} — {ResultDisplay.Status(r.Result?.Status)}.")));

        for (int i = 0; i < runs.Count; i++)
        {
            var current = runs[i];
            if (current.Result?.Solution is not { } x) continue;
            int row = ExcessResidual(system, x, current.Result.Residual!);
            if (row >= 0)
                warnings.Add($"{Name(current)} — велика невязка в строке {row + 1}.");

            for (int j = 0; j < i; j++)
            {
                if (runs[j].Result?.Solution is not { } y) continue;
                // Allow roundoff from independent elimination paths near zero.
                // Cap the absolute scale at one and shrink it for uniformly tiny solutions.
                double scale = Math.Max(x.Max(Math.Abs), y.Max(Math.Abs));
                double absolute = 64 * system.Tolerance.Relative * Math.Min(1, scale);
                // sqrt(machine epsilon) retains about eight significant digits.
                double relative = Math.Sqrt(Math.BitIncrement(1d) - 1d);
                for (int k = 0; k < x.Count; k++)
                {
                    if (Math.Abs(x[k] - y[k]) <= absolute + relative * Math.Max(Math.Abs(x[k]), Math.Abs(y[k])))
                        continue;
                    warnings.Add($"«{Name(runs[j])}» и «{Name(current)}» расходятся по x{SystemTable.Subscript(k + 1)}.");
                    break;
                }
            }
        }
        return warnings.Count == 0 ? null : string.Join(Environment.NewLine, warnings);
    }

    private static int ExcessResidual(LinearSystem system, IReadOnlyList<double> x, IReadOnlyList<double> residual)
    {
        // Same row scale as LinearSystem.ComputeResidual, allowing for rounding to double.
        double tolerance = (system.Size + 1) * system.Tolerance.Relative;
        for (int i = 0; i < system.Size; i++)
        {
            if (residual[i] == 0) continue;
            double bound = Math.Abs(system.B[i]) * tolerance;
            for (int j = 0; j < system.Size; j++)
            {
                double a = Math.Abs(system[i, j]), b = Math.Abs(x[j]);
                double product = a * b;
                bound = Math.Max(bound, double.IsFinite(product) ? product * tolerance : (a * tolerance) * b);
            }
            if (Math.Abs(residual[i]) > Math.BitIncrement(bound)) return i;
        }
        return -1;
    }
}

internal static class ResultDisplay
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    internal static string Component(double value, int digits)
    {
        if (!double.IsFinite(value)) return "—";
        double magnitude = Math.Abs(value);
        if (magnitude >= 1e9 || magnitude is > 0 and < 1e-6)
            return value.ToString($"E{digits}", Russian);

        string text = value.ToString($"F{digits}", Russian);
        return text.StartsWith('-') && double.Parse(text, Russian) == 0 ? text[1..] : text;
    }

    internal static string Time(double microseconds)
    {
        if (!double.IsFinite(microseconds) || microseconds < 0) return "—";
        return microseconds.ToString(microseconds is > 0 and < 0.001 ? "E2" : "0.###", Russian);
    }

    internal static string Status(SolveStatus? status) => status switch
    {
        SolveStatus.UniqueSolution => "Единственное решение",
        SolveStatus.Inconsistent => "Система несовместна",
        SolveStatus.InfinitelyManySolutions => "Бесконечно много решений",
        SolveStatus.NumericalUncertainty => "Численная неопределённость",
        _ => "Ошибка"
    };
}
