using SlauLab.Core;

namespace SlauLab.Data;

public static class SystemGenerator
{
    public const int MaxRandomAttempts = 8;

    public static (SystemTable? Table, string? Error) Generate(
        int size, string from, string to, bool fractional, Random random,
        CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (size is < LinearSystem.MinSize or > LinearSystem.MaxSize)
            return (null, "Размер матрицы должен быть от 2 до 50.");
        if (!NumericInput.TryNumber(from, out double min) ||
            !NumericInput.TryNumber(to, out double max) || min > max)
            return (null, "Введите две границы. Значение «От» не должно превышать «До».");

        if (!fractional)
        {
            min = Math.Ceiling(min);
            max = Math.Floor(max);
            if (min > max)
                return (null, "В диапазоне нет целых чисел. Измените границы или разрешите дробные числа.");
        }
        if (min == max)
            return (null, "Для невырожденной матрицы нужны хотя бы два разных допустимых числа. Расширьте диапазон.");

        double Sample()
        {
            token.ThrowIfCancellationRequested();
            const double exactInteger = 1L << 53;
            if (!fractional && min >= -exactInteger && max <= exactInteger)
                return random.NextInt64((long)min, (long)max + 1);

            // Include both endpoints. Opposite signs can overflow max - min.
            double t = random.Next() / (double)(int.MaxValue - 1);
            double value = min < 0 && max > 0
                ? Math.FusedMultiplyAdd(t, max, (1 - t) * min)
                : t <= 0.5
                    ? Math.FusedMultiplyAdd(t, max - min, min)
                    : Math.FusedMultiplyAdd(t - 1, max - min, max);
            return Math.Clamp(fractional ? value : Math.Round(value), min, max);
        }

        var a = new double[size, size];
        bool accepted = false;
        for (int attempt = 0; attempt < MaxRandomAttempts; attempt++)
        {
            for (int i = 0; i < size; i++)
                for (int j = 0; j < size; j++)
                    a[i, j] = Sample();

            var status = LuDeterminant.Compute(a, token).Status;
            if (status == DeterminantStatus.NonZero)
            {
                accepted = true;
                break;
            }
            if (status == DeterminantStatus.NumericalUncertainty) break;
        }

        if (!accepted)
        {
            // Subtract the last row from all others. Up to permutation the
            // determinant is common * (other - common)^(size - 1), always nonzero.
            double common = Math.Abs(max) >= Math.Abs(min) ? max : min;
            double other = common == max ? min : max;
            int[] columns = Enumerable.Range(0, size).ToArray();
            random.Shuffle(columns);
            for (int i = 0; i < size; i++)
                for (int j = 0; j < size; j++)
                    a[i, j] = i < size - 1 && j == columns[i] ? other : common;
        }

        var table = new SystemTable(size, null);
        for (int i = 0; i < size; i++)
        {
            token.ThrowIfCancellationRequested();
            for (int j = 0; j < size; j++)
                table.Rows[i].A[j] = NumericInput.Format(a[i, j]);
            table.Rows[i].B = NumericInput.Format(Sample());
        }
        return (table, null);
    }
}
