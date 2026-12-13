using static SlauLab.Core.EliminationChecks;

namespace SlauLab.Core;

public sealed class GaussianEliminationSolver : ILinearSystemSolver
{
    public SolutionMethod Method => SolutionMethod.GaussianElimination;

    public SolveResult Solve(LinearSystem system, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(system);
        cancellationToken.ThrowIfCancellationRequested();
        int n = system.Size;
        var rows = new double[n, n + 1];
        var restore = new int[n];
        if (FillScaledRows(system, rows, restore, cancellationToken) is { } failure)
            return failure;

        // После нормировки максимумы ненулевых строк лежат в [1, 2).
        // При риске потери примерно половины значащих цифр проверяем ранг отдельно.
        double guard = Math.Sqrt(system.Tolerance.Relative);
        double norm = MatrixNorm(rows);
        double largest = 1;
        for (int k = 0; k < n; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pivot = PivotRow(rows, k, k);

            if (Math.Abs(rows[pivot, k]) <= guard * largest)
                return CheckRank(system, cancellationToken);

            if (pivot != k)
                for (int j = 0; j <= n; j++)
                    (rows[k, j], rows[pivot, j]) = (rows[pivot, j], rows[k, j]);

            for (int i = k + 1; i < n; i++)
            {
                if (rows[i, k] == 0)
                    continue;
                double factor = rows[i, k] / rows[k, k];
                if (!ReliableMultiplier(rows[i, k], rows[k, k], factor))
                    return CheckRank(system, cancellationToken);
                rows[i, k] = factor;
                for (int j = k + 1; j <= n; j++)
                {
                    if (!TrySubtractProduct(rows[i, j], factor, rows[k, j], out double value))
                        return CheckRank(system, cancellationToken);
                    rows[i, j] = value;
                    if (j < n)
                        largest = Math.Max(largest, Math.Abs(value));
                }
            }
        }

        if (IsIllConditioned(rows, norm, guard, cancellationToken))
            return CheckRank(system, cancellationToken);
        var x = new double[n];
        for (int i = n - 1; i >= 0; i--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            double rhs = rows[i, n];
            for (int j = i + 1; j < n; j++)
            {
                if (!TrySubtractProduct(rhs, rows[i, j], x[j], out rhs))
                    return CheckRank(system, cancellationToken);
            }
            x[i] = rhs / rows[i, i];
            if (!double.IsFinite(x[i]) || (rhs != 0 && x[i] == 0))
                return CheckRank(system, cancellationToken);
        }

        return ValidateSolution(system, x, restore);
    }
}

public sealed class GaussJordanSolver : ILinearSystemSolver
{
    public SolutionMethod Method => SolutionMethod.GaussJordan;

    public SolveResult Solve(LinearSystem system, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(system);
        cancellationToken.ThrowIfCancellationRequested();
        int n = system.Size;
        // [A | B | I]. Последний блок отслеживает усиление возмущений правой части.
        int width = 2 * n + 1;
        var rows = new double[n, width];
        var restore = new int[n];
        if (FillScaledRows(system, rows, restore, cancellationToken) is { } failure)
            return failure;

        double norm = MatrixNorm(rows);
        for (int i = 0; i < n; i++)
            rows[i, n + 1 + i] = 1;

        double guard = Math.Sqrt(system.Tolerance.Relative);
        double largest = 1;
        int rank = 0;
        for (int col = 0; col < n; col++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pivot = PivotRow(rows, rank, col);

            double divisor = rows[pivot, col];
            if (Math.Abs(divisor) <= guard * largest)
                continue;

            for (int j = 0; j < width; j++)
            {
                if (pivot != rank)
                    (rows[rank, j], rows[pivot, j]) = (rows[pivot, j], rows[rank, j]);

                double original = rows[rank, j];
                double value = original / divisor;
                if (!double.IsFinite(value) || (original != 0 && value == 0))
                    return CheckRank(system, cancellationToken);
                rows[rank, j] = value;
            }

            for (int i = 0; i < n; i++)
            {
                double factor = rows[i, col];
                if (i == rank || factor == 0)
                    continue;
                for (int j = 0; j < width; j++)
                {
                    if (!TrySubtractProduct(rows[i, j], factor, rows[rank, j], out double value))
                        return CheckRank(system, cancellationToken);
                    rows[i, j] = value;
                    if (j < n)
                        largest = Math.Max(largest, Math.Abs(value));
                }
            }
            rank++;
        }

        if (rank < n)
            return CheckRank(system, cancellationToken);

        // При полном ранге получено [I | X | A⁻¹] для масштабированной системы.
        var x = new double[n];
        for (int i = 0; i < n; i++)
        {
            double rowNorm = 0;
            for (int j = n + 1; j < width; j++)
                rowNorm += Math.Abs(rows[i, j]);
            if (norm * rowNorm * guard >= 1)
                return CheckRank(system, cancellationToken);
            x[i] = rows[i, n];
        }
        return ValidateSolution(system, x, restore);
    }
}
