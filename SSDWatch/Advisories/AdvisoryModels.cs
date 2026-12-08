using SSDWatch.Models;

namespace SSDWatch.Advisories
{
    public sealed class AdvisoryRuleDefinition
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Vendor { get; set; } = string.Empty;
        public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
        public bool Enabled { get; set; } = true;
        public string Description { get; set; } = string.Empty;
        public string? ReferenceUrl { get; set; }
        public string MatchMode { get; set; } = "All"; // "All" or "Any"
        public List<string> ProcessNames { get; set; } = new();
        public List<AdvisoryCheckDefinition> Checks { get; set; } = new();
        public List<AdvisoryFixStepDefinition> Fixes { get; set; } = new();
    }

    public sealed class AdvisoryCheckDefinition
    {
        /// <summary>
        /// Built-in types: RegistryUninstall, FileVersion, RegistryValue, FileExists, FileContains
        /// (or any custom ISoftwareCheck.CheckType).
        /// </summary>
        public string Type { get; set; } = string.Empty;
        public string Target { get; set; } = string.Empty;
        public string? ValueName { get; set; }
        public string? VersionRange { get; set; }
        public string? ExpectedValue { get; set; }
        public bool Negate { get; set; }
    }

    public sealed class AdvisoryFixStepDefinition
    {
        /// <summary>
        /// Built-in types: RunCommand, DownloadAndRun, SetRegistryValue, ReplaceInFile, WriteFile, KillProcess, OpenUrl
        /// (or any custom ISoftwareFixAction.ActionType).
        /// </summary>
        public string Type { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string? Command { get; set; }
        public string? Arguments { get; set; }
        public string? WorkingDirectory { get; set; }
        public string? Url { get; set; }
        public string? Sha256 { get; set; }
        public string? InstallerFileName { get; set; }
        public string? RegistryPath { get; set; }
        public string? ValueName { get; set; }
        public string? ValueKind { get; set; } = "DWord";
        public string? ValueData { get; set; }
        public string? FilePath { get; set; }
        public string? FindText { get; set; }
        public string? ReplaceText { get; set; }
        public string? FileContent { get; set; }
        public string? ProcessName { get; set; }
        public int TimeoutSeconds { get; set; } = 120;
    }
}
