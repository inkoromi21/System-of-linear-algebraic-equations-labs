using System.Numerics;

namespace SlauLab.Core;

internal static class EliminationChecks
{
    // A'ij = Aij·2^(-ri-cj), B'i = Bi·2^(-ri-b). Восстановление Xj = Yj·2^(b-cj).
    // Показатели определяются до масштабирования, чтобы не потерять малый столбец.
    internal static SolveResult? FillScaledRows(LinearSystem system, double[,] rows, int[] restore, CancellationToken token)
        => FillScaledRows(system, rows, restore, token, out _);

    internal static SolveResult? FillScaledRows(LinearSystem system, double[,] rows, int[] restore,
        CancellationToken token, out int determinantExponent)
    {
        determinantExponent = 0;
        int n = system.Size;
        var row = new int[n];
        var column = new int[n + 1];
        Array.Fill(column, int.MinValue);
        int minB = int.MaxValue;
        for (int i = 0; i < n; i++)
        {
            double scale = 0;
            for (int j = 0; j < n; j++)
                scale = Math.Max(scale, Math.Abs(system[i, j]));
            if (scale == 0 && system.B[i] != 0)
                return SolveResult.Inconsistent;
            row[i] = scale == 0 ? 0 : Math.ILogB(scale);
            for (int j = 0; j <= n; j++)
            {
                double value = j == n ? system.B[i] : system[i, j];
                if (value == 0)
                    continue;
                int power = Math.ILogB(value) - row[i];
                column[j] = Math.Max(column[j], power);
                if (j == n)
                    minB = Math.Min(minB, power);
            }
        }
        for (int j = 0; j <= n; j++)
            if (column[j] == int.MinValue)
                column[j] = 0;
        // Не сдвигаем малые B в субнормальную область ради нормировки больших.
        if (minB != int.MaxValue)
            column[n] = Math.Max(column[n] - 1023, Math.Min(column[n], minB + 1022));

        for (int i = 0; i < n; i++)
        {
            determinantExponent += row[i] + column[i];
            restore[i] = column[n] - column[i];
            for (int j = 0; j <= n; j++)
            {
                double value = j == n ? system.B[i] : system[i, j];
                int shift = row[i] + column[j];
                double scaled = Math.ScaleB(value, -shift);
                if (!double.IsFinite(scaled) || Math.ScaleB(scaled, shift) != value)
                    return CheckRank(system, token);
                rows[i, j] = scaled;
            }
        }
        return null;
    }

    // При равном максимуме выбираем последнюю строку: на матрице Уилкинсона
    // выбор первой при каждом равенстве даёт рост последнего столбца в 2^(n-1) раз.
    internal static int PivotRow(double[,] rows, int first, int column)
    {
        int pivot = first;
        for (int i = first + 1; i < rows.GetLength(0); i++)
            if (Math.Abs(rows[i, column]) >= Math.Abs(rows[pivot, column]))
                pivot = i;
        return pivot;
    }

    // Для P A' = LU получаем норму обратной матрицы по столбцам U^-1 L^-1.
    // Перестановка столбцов не меняет бесконечную норму. Вектор B здесь не участвует.
    internal static bool IsIllConditioned(double[,] lu, double norm, double guard, CancellationToken token)
    {
        int n = lu.GetLength(0);
        var sums = new double[n];
        var v = new double[n];
        for (int k = 0; k < n; k++)
        {
            token.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++)
            {
                double t = i == k ? 1 : 0;
                for (int j = 0; j < i; j++)
                    t = Math.FusedMultiplyAdd(-lu[i, j], v[j], t);
                v[i] = t;
            }
            for (int i = n - 1; i >= 0; i--)
            {
                double t = v[i];
                for (int j = i + 1; j < n; j++)
                    t = Math.FusedMultiplyAdd(-lu[i, j], v[j], t);
                v[i] = t / lu[i, i];
                sums[i] += Math.Abs(v[i]);
                if (!double.IsFinite(sums[i]) || norm * sums[i] * guard >= 1)
                    return true;
            }
        }
        return false;
    }

    internal static double MatrixNorm(double[,] rows)
    {
        int n = rows.GetLength(0);
        double norm = 0;
        for (int i = 0; i < n; i++)
        {
            double sum = 0;
            for (int j = 0; j < n; j++)
                sum += Math.Abs(rows[i, j]);
            norm = Math.Max(norm, sum);
        }
        return norm;
    }

    internal static SolveResult ValidateSolution(LinearSystem system, double[] x, int[] restore)
    {
        int n = system.Size;
        for (int i = 0; i < n; i++)
        {
            double value = Math.ScaleB(x[i], restore[i]);
            if (!double.IsFinite(value) || (value == 0 && x[i] != 0))
                return SolveResult.NumericalUncertainty;
            x[i] = value;
        }
        try
        {
            var result = SolveResult.Unique(system, x, out bool reliable);
            return reliable ? result : SolveResult.NumericalUncertainty;
        }
        catch (ArithmeticException)
        {
            return SolveResult.NumericalUncertainty;
        }
    }

    internal static bool ReliableMultiplier(double entry, double pivot, double factor)
    {
        if (double.IsNormal(factor))
            return true;
        // Субнормальный множитель допустим, если деление прошло без округления.
        return double.IsSubnormal(factor) &&
            BinaryArithmetic.Units(factor) * BinaryArithmetic.Units(pivot) == (BinaryArithmetic.Units(entry) << 1074);
    }

    internal static bool TrySubtractProduct(double value, double a, double b, out double result)
    {
        result = Math.FusedMultiplyAdd(-a, b, value);
        // Произведение двух ненулевых чисел может округлиться до нуля.
        return double.IsFinite(result) && (result != 0 || value != 0 || a == 0 || b == 0);
    }

    // Только диагностика спорного ранга. Каждый конечный double — двоичная дробь.
    // Убираем знаменатели по строкам и исключаем без округления, не вычисляя X.
    internal static SolveResult CheckRank(LinearSystem system, CancellationToken token)
    {
        int n = system.Size;
        var a = new BigInteger[n, n + 1];
        for (int i = 0; i < n; i++)
        {
            for (int j = 0; j <= n; j++)
            {
                a[i, j] = BinaryArithmetic.Units(j == n ? system.B[i] : system[i, j]);
            }
            ReduceRow(a, i, 0);
        }

        int rank = 0;
        for (int col = 0; col < n; col++)
        {
            token.ThrowIfCancellationRequested();
            int pivot = rank;
            while (pivot < n && a[pivot, col].IsZero)
                pivot++;
            if (pivot == n)
                continue;
            if (pivot != rank)
                for (int j = col; j <= n; j++)
                    (a[rank, j], a[pivot, j]) = (a[pivot, j], a[rank, j]);

            for (int i = rank + 1; i < n; i++)
            {
                token.ThrowIfCancellationRequested();
                if (a[i, col].IsZero)
                    continue;
                for (int j = col + 1; j <= n; j++)
                    a[i, j] = a[rank, col] * a[i, j] - a[i, col] * a[rank, j];
                a[i, col] = 0;
                ReduceRow(a, i, col + 1);
            }
            rank++;
        }

        if (rank == n)
            return SolveResult.NumericalUncertainty;
        for (int i = rank; i < n; i++)
            if (!a[i, n].IsZero)
                return SolveResult.Inconsistent;
        return SolveResult.InfinitelyManySolutions;
    }

    private static void ReduceRow(BigInteger[,] a, int row, int start)
    {
        BigInteger gcd = 0;
        for (int j = start; j < a.GetLength(1); j++)
        {
            gcd = BigInteger.GreatestCommonDivisor(gcd, a[row, j]);
            if (gcd.IsOne)
                return;
        }
        if (!gcd.IsZero)
            for (int j = start; j < a.GetLength(1); j++)
                a[row, j] /= gcd;
    }
}

internal static class BinaryArithmetic
{
    // Конечный double в виде целого числа единиц 2^-1074.
    internal static BigInteger Units(double value)
    {
        long bits = BitConverter.DoubleToInt64Bits(value);
        int biased = (int)((bits >> 52) & 2047);
        long fraction = bits & ((1L << 52) - 1);
        if (biased != 0)
            fraction |= 1L << 52;
        return new BigInteger(bits < 0 ? -fraction : fraction) << Math.Max(0, biased - 1);
    }

    // Округление к ближайшему, при равенстве — к чётному. Для субнормальных
    // результатов учитываем шаг 2^-1074 сразу, без двойного округления.
    internal static double Round(BigInteger value, int exponent)
    {
        if (value.IsZero)
            return 0;
        var magnitude = BigInteger.Abs(value);
        int shift = Math.Max(0, Math.Max((int)magnitude.GetBitLength() - 53, -1074 - exponent));
        var high = magnitude >> shift;
        if (shift > 0)
        {
            var half = BigInteger.One << (shift - 1);
            var low = magnitude - (high << shift);
            if (low > half || (low == half && !high.IsEven))
                high++;
        }
        return Math.ScaleB(value.Sign * (double)high, exponent + shift);
    }
}
