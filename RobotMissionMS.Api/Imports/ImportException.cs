using RobotMissionMS.Api.Contracts;

namespace RobotMissionMS.Api.Imports;

/// <summary>A file or draft that cannot be used, with the answer for the client.</summary>
public sealed class ImportException(FrontendProblem problem) : Exception(problem.Code)
{
    public FrontendProblem Problem { get; } = problem;
}
