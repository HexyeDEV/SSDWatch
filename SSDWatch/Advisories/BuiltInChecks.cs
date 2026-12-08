using Microsoft.Win32;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SSDWatch.Advisories
{
    public sealed class RegistryUninstallCheck : ISoftwareCheck
    {
        public string CheckType => "RegistryUninstall";

        public Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            var roots = new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                (RegistryHive.LocalMachine, RegistryView.Registry32, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"),
                (RegistryHive.CurrentUser, RegistryView.Registry64, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall")
            };

            string targetPattern = check.Target ?? string.Empty;

            foreach (var (hive, view, subPath) in roots)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(subPath);
                    if (uninstall == null)
                        continue;

                    foreach (string subName in uninstall.GetSubKeyNames())
                    {
                        using var appKey = uninstall.OpenSubKey(subName);
                        if (appKey == null)
                            continue;

                        string? displayName = appKey.GetValue("DisplayName")?.ToString();
                        if (string.IsNullOrWhiteSpace(displayName))
                            continue;

                        if (!MatchesName(displayName, targetPattern))
                            continue;

                        string? version = appKey.GetValue("DisplayVersion")?.ToString();
                        string? installLoc = appKey.GetValue("InstallLocation")?.ToString();

                        if (!string.IsNullOrWhiteSpace(installLoc))
                            context.Variables["InstallLocation"] = installLoc.TrimEnd('\\');
                        if (!string.IsNullOrWhiteSpace(version))
                            context.Variables["DetectedVersion"] = version;

                        bool versionMatches = string.IsNullOrWhiteSpace(check.VersionRange) ||
                            SoftwareVersion.MatchesExpression(version, check.VersionRange);

                        bool matched = check.Negate ? !versionMatches : versionMatches;
                        return Task.FromResult(new CheckEvaluationResult(
                            matched,
                            version,
                            installLoc,
                            $"Found '{displayName}' v{version ?? "?"} (match={matched})"));
                    }
                }
                catch
                {
                    // Continue across registry hives
                }
            }

            bool notFoundResult = check.Negate;
            return Task.FromResult(new CheckEvaluationResult(
                notFoundResult,
                null,
                null,
                $"Program '{targetPattern}' not found in Uninstall registry."));
        }

        private static bool MatchesName(string displayName, string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return false;

            if (pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                return Regex.IsMatch(displayName, pattern[6..], RegexOptions.IgnoreCase);
            }

            return displayName.Contains(pattern, StringComparison.OrdinalIgnoreCase);
        }
    }

    public sealed class FileVersionCheck : ISoftwareCheck
    {
        public string CheckType => "FileVersion";

        public Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            string resolvedPath = context.ResolveTokens(check.Target);
            if (!File.Exists(resolvedPath))
            {
                return Task.FromResult(new CheckEvaluationResult(
                    check.Negate,
                    null,
                    null,
                    $"File not found: {resolvedPath}"));
            }

            var fvi = FileVersionInfo.GetVersionInfo(resolvedPath);
            string? version = !string.IsNullOrWhiteSpace(fvi.ProductVersion)
                ? fvi.ProductVersion
                : fvi.FileVersion;

            string? dir = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrWhiteSpace(dir))
                context.Variables.TryAdd("InstallLocation", dir);
            if (!string.IsNullOrWhiteSpace(version))
                context.Variables["DetectedVersion"] = version;

            bool versionMatch = string.IsNullOrWhiteSpace(check.VersionRange) ||
                SoftwareVersion.MatchesExpression(version, check.VersionRange);

            bool matched = check.Negate ? !versionMatch : versionMatch;
            return Task.FromResult(new CheckEvaluationResult(
                matched,
                version,
                dir,
                $"File '{Path.GetFileName(resolvedPath)}' version '{version ?? "?"}' (match={matched})"));
        }
    }

    public sealed class RegistryValueCheck : ISoftwareCheck
    {
        public string CheckType => "RegistryValue";

        public Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            string resolvedPath = context.ResolveTokens(check.Target);
            if (!TryOpenRegistryKey(resolvedPath, writable: false, out var key))
            {
                return Task.FromResult(new CheckEvaluationResult(
                    check.Negate,
                    null,
                    null,
                    $"Registry key not found: {resolvedPath}"));
            }

            using (key)
            {
                object? rawVal = key!.GetValue(check.ValueName ?? string.Empty);
                if (rawVal == null)
                {
                    return Task.FromResult(new CheckEvaluationResult(
                        check.Negate,
                        null,
                        null,
                        $"Registry value '{check.ValueName}' missing at '{resolvedPath}'."));
                }

                string valStr = rawVal.ToString() ?? string.Empty;
                bool matches = true;

                if (!string.IsNullOrWhiteSpace(check.VersionRange))
                    matches = SoftwareVersion.MatchesExpression(valStr, check.VersionRange);
                else if (check.ExpectedValue != null)
                    matches = string.Equals(valStr, check.ExpectedValue, StringComparison.OrdinalIgnoreCase);

                bool finalMatch = check.Negate ? !matches : matches;
                return Task.FromResult(new CheckEvaluationResult(
                    finalMatch,
                    !string.IsNullOrWhiteSpace(check.VersionRange) ? valStr : null,
                    null,
                    $"Registry '{check.ValueName}' = '{valStr}' (match={finalMatch})"));
            }
        }

        internal static bool TryOpenRegistryKey(string fullPath, bool writable, out RegistryKey? key)
        {
            key = null;
            int slash = fullPath.IndexOf('\\');
            if (slash <= 0)
                return false;

            string rootName = fullPath[..slash].ToUpperInvariant();
            string subPath = fullPath[(slash + 1)..];

            RegistryHive hive;
            switch (rootName)
            {
                case "HKLM":
                case "HKEY_LOCAL_MACHINE":
                    hive = RegistryHive.LocalMachine;
                    break;
                case "HKCU":
                case "HKEY_CURRENT_USER":
                    hive = RegistryHive.CurrentUser;
                    break;
                case "HKCR":
                case "HKEY_CLASSES_ROOT":
                    hive = RegistryHive.ClassesRoot;
                    break;
                default:
                    return false;
            }

            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                key = writable
                    ? baseKey.CreateSubKey(subPath, writable: true)
                    : baseKey.OpenSubKey(subPath, writable: false);
                return key != null;
            }
            catch
            {
                return false;
            }
        }
    }

    public sealed class FileExistsCheck : ISoftwareCheck
    {
        public string CheckType => "FileExists";

        public Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            string resolvedPath = context.ResolveTokens(check.Target);
            bool exists = File.Exists(resolvedPath) || Directory.Exists(resolvedPath);
            bool matched = check.Negate ? !exists : exists;
            return Task.FromResult(new CheckEvaluationResult(
                matched,
                null,
                Path.GetDirectoryName(resolvedPath),
                $"Path '{resolvedPath}' exists={exists} (match={matched})"));
        }
    }

    public sealed class FileContainsCheck : ISoftwareCheck
    {
        public string CheckType => "FileContains";

        public async Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            string resolvedPath = context.ResolveTokens(check.Target);
            if (!File.Exists(resolvedPath))
            {
                return new CheckEvaluationResult(
                    check.Negate,
                    null,
                    null,
                    $"File not found: {resolvedPath}");
            }

            string text = await File.ReadAllTextAsync(resolvedPath, cancellationToken);
            string needle = check.ValueName ?? check.ExpectedValue ?? string.Empty;
            bool contains = !string.IsNullOrEmpty(needle) &&
                text.Contains(needle, StringComparison.OrdinalIgnoreCase);

            bool matched = check.Negate ? !contains : contains;
            return new CheckEvaluationResult(
                matched,
                null,
                Path.GetDirectoryName(resolvedPath),
                $"File '{Path.GetFileName(resolvedPath)}' contains '{needle}'={contains} (match={matched})");
        }
    }
}
