using SSDWatch.Models;

namespace SSDWatch.Advisories
{
    public sealed class AdvisoryContext
    {
        public Dictionary<string, string> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string ResolveTokens(string? input)
        {
            if (string.IsNullOrEmpty(input))
                return string.Empty;

            string expanded = Environment.ExpandEnvironmentVariables(input);
            foreach (var kvp in Variables)
            {
                expanded = expanded.Replace($"{{{kvp.Key}}}", kvp.Value, StringComparison.OrdinalIgnoreCase);
            }
            expanded = expanded.Replace("{TempDir}", Path.GetTempPath().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
            return expanded;
        }
    }

    public sealed record CheckEvaluationResult(
        bool Matched,
        string? DetectedVersion,
        string? InstallLocation,
        string Details,
        /// <summary>Was the thing being checked present at all? Null = infer from DetectedVersion / Matched.</summary>
        bool? Found = null
    );

    public enum AdvisoryStatus
    {
        Affected,
        NotAffected,
        /// <summary>None of the rule's checks found the software on this PC.</summary>
        NotInstalled,
        Disabled,
        /// <summary>The rule is broken (bad JSON, bad version range, unknown check type) or a check threw.</summary>
        Error
    }

    public sealed record AdvisoryEvaluationResult(
        string RuleId,
        string Name,
        string Vendor,
        AlertSeverity Severity,
        bool Enabled,
        bool IsAffected,
        string? DetectedVersion,
        string? AffectedVersionSpec,
        string? InstallLocation,
        string Description,
        string? ReferenceUrl,
        IReadOnlyList<string> ProcessNames,
        IReadOnlyList<string> CheckDetails,
        IReadOnlyList<string> FixPreviewSteps,
        string SourceLabel,
        AdvisoryStatus Status = AdvisoryStatus.NotAffected,
        /// <summary>Short description of which check produced DetectedVersion / AffectedVersionSpec.</summary>
        string? EvidenceSource = null
    );

    public sealed record FixStepResult(
        bool Success,
        string Output
    );

    public sealed record FixExecutionResult(
        bool Success,
        string Summary,
        IReadOnlyList<string> Logs
    );

    public interface ISoftwareCheck
    {
        string CheckType { get; }
        Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default);
    }

    public interface ISoftwareFixAction
    {
        string ActionType { get; }
        string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context);
        Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default);
    }

    public interface ISoftwareAdvisoryModule
    {
        string ModuleId { get; }
        string SourceLabel { get; }
        Task<AdvisoryEvaluationResult> EvaluateAsync(CancellationToken cancellationToken = default);
        Task<FixExecutionResult> ApplyFixAsync(
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default);
    }
}
