namespace SlauLab.Core;

/// <summary>Правило Крамера. Для невырожденной системы требуется n + 1 разложений LU.</summary>
public sealed class CramerSolver : ILinearSystemSolver
{
    public SolutionMethod Method => SolutionMethod.Cramer;

    public SolveResult Solve(LinearSystem system, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(system);
        cancellationToken.ThrowIfCancellationRequested();
        int n = system.Size;
        var rows = new double[n, n + 1];
        var restore = new int[n];
        if (EliminationChecks.FillScaledRows(system, rows, restore, cancellationToken) is { } failure)
            return failure;
        var matrix = new double[n, n];
        for (int i = 0; i < n; i++)
            for (int j = 0; j < n; j++)
                matrix[i, j] = rows[i, j];

        var denominator = LuDeterminant.ComputeDenominator(matrix, cancellationToken);
        if (denominator.Status != DeterminantStatus.NonZero)
            return EliminationChecks.CheckRank(system, cancellationToken);

        var result = Ratios(denominator, exact: false);
        if (result.Status != SolveStatus.NumericalUncertainty)
            return result;

        // При потере точности в частных заново вычисляем все определители
        // бездробным LU. Критерий обусловленности A уже проверен выше.
        return Ratios(LuDeterminant.ExactDeterminant(matrix, cancellationToken), exact: true);

        SolveResult Ratios(ScaledDeterminant divisor, bool exact)
        {
            var x = new double[n];
            for (int col = 0; col < n; col++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (int i = 0; i < n; i++)
                    matrix[i, col] = rows[i, n];

                var numerator = exact
                    ? LuDeterminant.ExactDeterminant(matrix, cancellationToken)
                    : LuDeterminant.ComputeNumerator(matrix, cancellationToken);
                for (int i = 0; i < n; i++)
                    matrix[i, col] = rows[i, col];
                if (!numerator.TryDivide(divisor, out x[col]))
                    return SolveResult.NumericalUncertainty;
            }
            return EliminationChecks.ValidateSolution(system, x, restore);
        }
    }
}
