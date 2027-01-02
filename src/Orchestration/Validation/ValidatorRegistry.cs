using fuseraft.Core;
using fuseraft.Core.Interfaces;
using fuseraft.Core.Models;

namespace fuseraft.Orchestration.Validation;

/// <summary>Builds the routing validators that gate checks run through <c>ContractEngine</c>.</summary>
internal static class ValidatorRegistry
{
    /// <summary>Builds one validator by name, or null when the name is unknown or its inputs are missing.</summary>
    public static IRoutingValidator? Build(
        string name,
        ValidationConfig? validation,
        string? requiredCommandPattern = null,
        string? shellFallbackPattern = null,
        string? sessionId = null)
    {
        // A path naming {session_id} is this session's own file (a serve daemon keeps the template and gates each task's run).
        string? Expand(string? p) => p is null || sessionId is null ? p : FuseraftPaths.ExpandSessionId(p, sessionId);
        var briefPath     = Expand(validation?.BriefPath);
        var changeLogPath = Expand(validation?.ChangeLogPath);

        if (name.Equals(ValidatorNames.RequireWriteFile, StringComparison.OrdinalIgnoreCase))
            return new AnyFileWrittenValidator(shellFallbackPattern: shellFallbackPattern, changeLogPath: changeLogPath, sessionId: sessionId);
        if (name.Equals(ValidatorNames.BlockOnConsecutiveFail, StringComparison.OrdinalIgnoreCase))
            return new ConsecutiveShellFailValidator(commandPattern: requiredCommandPattern, changeLogPath: changeLogPath, sessionId: sessionId);
        if (name.Equals(ValidatorNames.RequireReviewJudgement, StringComparison.OrdinalIgnoreCase))
            return new RequireReviewJudgementValidator(briefPath);
        if (name.Equals(ValidatorNames.RequireAcceptanceCriteriaPassed, StringComparison.OrdinalIgnoreCase) && briefPath is not null)
            return new RequireAcceptanceCriteriaPassedValidator(briefPath, changeLogPath,
                VerificationScope.ExcludedFiles(validation, a => sessionId is null ? a : FuseraftPaths.ExpandSessionId(a, sessionId)), validation?.WorkRoot, sessionId);
        if (name.Equals(ValidatorNames.RequireSessionContextWrite, StringComparison.OrdinalIgnoreCase))
            return new RequireSessionContextWriteValidator();
        return null;
    }
}
