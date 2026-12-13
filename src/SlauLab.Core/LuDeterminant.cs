using System.Numerics;

namespace SlauLab.Core;

public static class LuDeterminant
{
    /// <summary>LU с частичным выбором главного элемента. O(n³) операций, O(n²) памяти.</summary>
    public static ScaledDeterminant Compute(double[,] matrix, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(matrix);
        cancellationToken.ThrowIfCancellationRequested();
        int n = matrix.GetLength(0);
        if (n is < LinearSystem.MinSize or > LinearSystem.MaxSize)
            throw new ArgumentOutOfRangeException(nameof(matrix));

        // Однородная система даёт общую валидацию и точную проверку спорного ранга A.
        return Factor(new LinearSystem(matrix, new double[n]), Purpose.Standalone, cancellationToken);
    }

    private enum Purpose { Standalone, Denominator, Numerator }

    internal static ScaledDeterminant ComputeDenominator(double[,] matrix, CancellationToken token)
        => Factor(new LinearSystem(matrix, new double[matrix.GetLength(0)]), Purpose.Denominator, token);

    internal static ScaledDeterminant ComputeNumerator(double[,] matrix, CancellationToken token)
        => Factor(new LinearSystem(matrix, new double[matrix.GetLength(0)]), Purpose.Numerator, token);

    private static ScaledDeterminant Factor(LinearSystem system, Purpose purpose, CancellationToken cancellationToken)
    {
        int n = system.Size;
        var lu = new double[n, n + 1];
        var failure = EliminationChecks.FillScaledRows(system, lu, new int[n], cancellationToken, out int exponent);
        if (failure != null)
            return failure.Status == SolveStatus.InfinitelyManySolutions
                ? ScaledDeterminant.Zero
                : ScaledDeterminant.Uncertain;

        double guard = Math.Sqrt(system.Tolerance.Relative);
        double norm = EliminationChecks.MatrixNorm(lu);
        double largest = 1;
        int sign = 1;
        for (int k = 0; k < n; k++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int pivot = EliminationChecks.PivotRow(lu, k, k);

            if (Math.Abs(lu[pivot, k]) <= guard * largest)
                return ResolveAmbiguity();

            if (pivot != k)
            {
                for (int j = 0; j < n; j++)
                    (lu[k, j], lu[pivot, j]) = (lu[pivot, j], lu[k, j]);
                sign = -sign;
            }

            // Под диагональю храним L без единичной диагонали, на ней и выше — U.
            for (int i = k + 1; i < n; i++)
            {
                if (lu[i, k] == 0)
                    continue;
                double factor = lu[i, k] / lu[k, k];
                if (!EliminationChecks.ReliableMultiplier(lu[i, k], lu[k, k], factor))
                    return ResolveAmbiguity();
                lu[i, k] = factor;
                for (int j = k + 1; j < n; j++)
                {
                    if (!EliminationChecks.TrySubtractProduct(lu[i, j], factor, lu[k, j], out double value))
                        return ResolveAmbiguity();
                    lu[i, j] = value;
                    largest = Math.Max(largest, Math.Abs(value));
                }
            }
        }

        if (purpose == Purpose.Denominator && EliminationChecks.IsIllConditioned(lu, norm, guard, cancellationToken))
            return ResolveAmbiguity();

        var determinant = ScaledDeterminant.One.Multiply(sign, exponent);
        for (int i = 0; i < n; i++)
            determinant = determinant.Multiply(lu[i, i], 0);
        return determinant;

        ScaledDeterminant ResolveAmbiguity()
        {
            // Для знаменателя Крамер проверяет A и [A|B] вместе по исходной системе.
            if (purpose == Purpose.Denominator)
                return ScaledDeterminant.Uncertain;
            if (purpose == Purpose.Numerator)
                return ExactDeterminant(system, cancellationToken);
            return EliminationChecks.CheckRank(system, cancellationToken).Status == SolveStatus.InfinitelyManySolutions
                ? ScaledDeterminant.Zero
                : ScaledDeterminant.Uncertain;
        }
    }

    // Малый det(Aj) может означать малый Xj при устойчивой A. Для уточнения
    // определителей используем бездробное LU (Барейс), сохраняя знаки перестановок.
    internal static ScaledDeterminant ExactDeterminant(double[,] matrix, CancellationToken token)
        => ExactDeterminant(new LinearSystem(matrix, new double[matrix.GetLength(0)]), token);

    private static ScaledDeterminant ExactDeterminant(LinearSystem system, CancellationToken token)
    {
        int n = system.Size;
        var a = new BigInteger[n, n];
        int exponent = 0;
        for (int i = 0; i < n; i++)
        {
            int shift = 2098;
            for (int j = 0; j < n; j++)
            {
                a[i, j] = BinaryArithmetic.Units(system[i, j]);
                if (!a[i, j].IsZero)
                    shift = Math.Min(shift, (int)BigInteger.TrailingZeroCount(a[i, j]));
            }
            if (shift == 2098)
                return ScaledDeterminant.Zero;
            exponent += shift - 1074;
            for (int j = 0; j < n; j++)
                a[i, j] >>= shift;
        }

        BigInteger previous = 1;
        int sign = 1;
        for (int k = 0; k < n - 1; k++)
        {
            int pivot = k;
            for (int i = k + 1; i < n; i++)
                if (BigInteger.Abs(a[i, k]) > BigInteger.Abs(a[pivot, k]))
                    pivot = i;
            if (a[pivot, k].IsZero)
                return ScaledDeterminant.Zero;
            if (pivot != k)
            {
                for (int j = k; j < n; j++)
                    (a[k, j], a[pivot, j]) = (a[pivot, j], a[k, j]);
                sign = -sign;
            }
            for (int i = k + 1; i < n; i++)
            {
                token.ThrowIfCancellationRequested();
                for (int j = k + 1; j < n; j++)
                    a[i, j] = (a[k, k] * a[i, j] - a[i, k] * a[k, j]) / previous;
            }
            previous = a[k, k];
        }

        var det = sign * a[n - 1, n - 1];
        if (det.IsZero)
            return ScaledDeterminant.Zero;
        int power = (int)BigInteger.Abs(det).GetBitLength() - 1;
        return ScaledDeterminant.One.Multiply(BinaryArithmetic.Round(det, -power), exponent + power);
    }
}

public enum DeterminantStatus
{
    NumericalUncertainty,
    Zero,
    NonZero
}

/// <summary>Для ненулевого определителя det = Mantissa × 2^Exponent, 1 ≤ |Mantissa| &lt; 2.</summary>
public readonly record struct ScaledDeterminant
{
    public DeterminantStatus Status { get; }
    public double Mantissa { get; }
    public int Exponent { get; }

    internal static ScaledDeterminant Zero => new(DeterminantStatus.Zero, 0, 0);
    internal static ScaledDeterminant Uncertain => default;
    internal static ScaledDeterminant One => new(DeterminantStatus.NonZero, 1, 0);

    private ScaledDeterminant(DeterminantStatus status, double mantissa, int exponent)
    {
        Status = status;
        Mantissa = mantissa;
        Exponent = exponent;
    }

    // В LU используются только конечные ненулевые множители.
    internal ScaledDeterminant Multiply(double factor, int exponent)
    {
        int shift = Math.ILogB(factor);
        double product = Mantissa * Math.ScaleB(factor, -shift);
        int adjustment = Math.ILogB(product);
        return new(DeterminantStatus.NonZero, Math.ScaleB(product, -adjustment),
            Exponent + exponent + shift + adjustment);
    }

    /// <summary>Делит мантиссы до восстановления масштаба. При отказе значение равно NaN.</summary>
    public bool TryDivide(ScaledDeterminant denominator, out double value)
    {
        value = double.NaN;
        if (denominator.Status != DeterminantStatus.NonZero || Status == DeterminantStatus.NumericalUncertainty)
            return false;
        if (Status == DeterminantStatus.Zero)
        {
            value = 0;
            return true;
        }

        double quotient = Math.ScaleB(Mantissa / denominator.Mantissa, Exponent - denominator.Exponent);
        if (!double.IsFinite(quotient) || quotient == 0)
            return false;
        value = quotient;
        return true;
    }
}
