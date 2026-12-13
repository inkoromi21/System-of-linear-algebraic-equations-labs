using System.Numerics;

namespace SlauLab.Core;

/// <summary>Неизменяемый снимок исходной системы AX = B.</summary>
public sealed class LinearSystem
{
    public const int MinSize = 2;
    public const int MaxSize = 50;

    private readonly double[,] coefficients;
    public int Size => coefficients.GetLength(0);
    public double this[int row, int column] => coefficients[row, column];
    public IReadOnlyList<double> B { get; }
    public NumericalTolerance Tolerance { get; }

    public LinearSystem(double[,] a, double[] b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        int n = a.GetLength(0);
        if (n is < MinSize or > MaxSize || a.GetLength(1) != n ||
            a.GetLowerBound(0) != 0 || a.GetLowerBound(1) != 0)
        {
            throw new ArgumentException("Ожидается квадратная матрица порядка от 2 до 50 с индексами от нуля.", nameof(a));
        }

        coefficients = (double[,])a.Clone();
        B = Array.AsReadOnly(CopyVector(b, nameof(b)));

        double scale = 0;
        foreach (double value in coefficients)
        {
            if (!double.IsFinite(value))
                throw new ArgumentException("Коэффициенты A должны быть конечными.", nameof(a));
            scale = Math.Max(scale, Math.Abs(value));
        }

        Tolerance = new NumericalTolerance(n, scale, B.Max(value => Math.Abs(value)));
    }

    internal double[] CopyVector(IReadOnlyList<double> vector, string parameter)
    {
        ArgumentNullException.ThrowIfNull(vector, parameter);
        if (vector.Count != Size)
            throw new ArgumentException("Длина вектора должна совпадать с порядком матрицы.", parameter);

        var copy = vector.ToArray();
        if (Array.Exists(copy, value => !double.IsFinite(value)))
            throw new ArgumentException("Компоненты вектора должны быть конечными.", parameter);
        return copy;
    }

    /// <summary>Точное скалярное произведение и вычитание B с одним округлением строки.</summary>
    public double[] ComputeResidual(IReadOnlyList<double> x)
        => ComputeResidual(x, out _);

    internal double[] ComputeResidual(IReadOnlyList<double> x, out bool reliable)
    {
        reliable = true;
        var values = CopyVector(x, nameof(x)).Select(BinaryArithmetic.Units).ToArray();
        var residual = new double[Size];
        for (int i = 0; i < Size; i++)
        {
            // Единица произведения двух двоичных дробей — 2^-2148.
            var sum = -BinaryArithmetic.Units(B[i]) << 1074;
            var scale = BigInteger.Abs(sum);
            for (int j = 0; j < Size; j++)
            {
                if (coefficients[i, j] == 0 || values[j].IsZero)
                    continue;
                var term = BinaryArithmetic.Units(coefficients[i, j]) * values[j];
                sum += term;
                scale = BigInteger.Max(scale, BigInteger.Abs(term));
            }

            // Проверяем |r| ≤ (n+1)·max(|b|, |aⱼxⱼ|)·Relative до округления:
            // даже ненулевая ошибка может быть меньше половины шага double.
            if ((BigInteger.Abs(sum) << 52) > scale * (Size + 1) * Size)
                reliable = false;

            residual[i] = BinaryArithmetic.Round(sum, -2148);
            if (!double.IsFinite(residual[i]))
                throw new ArithmeticException($"Переполнение при вычислении невязки в строке {i + 1}.");
        }
        return residual;
    }
}

/// <summary>Оценка малости относительно исходных данных. Сама по себе не определяет ранг.</summary>
public sealed class NumericalTolerance
{
    public double Relative { get; }
    public double MatrixScale { get; }
    public double RightHandSideScale { get; }

    internal NumericalTolerance(int size, double matrixScale, double rightHandSideScale)
    {
        // Расстояние от 1 до следующего double, умноженное на порядок системы.
        Relative = size * (Math.BitIncrement(1.0) - 1.0);
        MatrixScale = matrixScale;
        RightHandSideScale = rightHandSideScale;
    }

    public bool IsSmallCoefficient(double value) => IsSmall(value, MatrixScale);
    public bool IsSmallRightHandSide(double value) => IsSmall(value, RightHandSideScale);

    private bool IsSmall(double value, double scale)
    {
        if (!double.IsFinite(value))
            throw new ArithmeticException("Нельзя оценить малость неконечного числа.");

        // Деление избегает округления порога до нуля для очень малых масштабов.
        double magnitude = Math.Abs(value);
        return magnitude == 0 || (magnitude <= scale && magnitude / scale <= Relative);
    }
}
