

namespace SlauLab.Core;

public enum SolutionMethod
{
    GaussianElimination,
    GaussJordan,
    Cramer
}

public interface ILinearSystemSolver
{
    SolutionMethod Method { get; }
    SolveResult Solve(LinearSystem system, CancellationToken cancellationToken = default);
}

public enum SolveStatus
{
    UniqueSolution,
    Inconsistent,
    InfinitelyManySolutions,
    NumericalUncertainty
}

public sealed class SolveResult
{
    public SolveStatus Status { get; }
    public IReadOnlyList<double>? Solution { get; }
    public IReadOnlyList<double>? Residual { get; }

    private SolveResult(SolveStatus status, IReadOnlyList<double>? solution = null, IReadOnlyList<double>? residual = null)
    {
        Status = status;
        Solution = solution;
        Residual = residual;
    }

    public static SolveResult Unique(LinearSystem system, double[] solution)
        => Unique(system, solution, out _);

    internal static SolveResult Unique(LinearSystem system, double[] solution, out bool reliable)
    {
        ArgumentNullException.ThrowIfNull(system);
        var snapshot = Array.AsReadOnly(system.CopyVector(solution, nameof(solution)));
        return new(SolveStatus.UniqueSolution, snapshot, Array.AsReadOnly(system.ComputeResidual(snapshot, out reliable)));
    }

    public static SolveResult Inconsistent { get; } = new(SolveStatus.Inconsistent);
    public static SolveResult InfinitelyManySolutions { get; } = new(SolveStatus.InfinitelyManySolutions);
    public static SolveResult NumericalUncertainty { get; } = new(SolveStatus.NumericalUncertainty);
}
