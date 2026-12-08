using Microsoft.Win32;
using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SSDWatch.Advisories
{
    /// <summary>
    /// Shared version handling for every check so that the version shown to the user and the
    /// range it is compared against are always in the same notation.
    /// </summary>
    internal static class VersionProbe
    {
        public sealed record Result(bool HasVersion, string? Display, bool InRange, string? Error);

        /// <summary>
        /// Tries each raw candidate (e.g. ProductVersion, then FileVersion) until one can be converted with the
        /// check's <c>VersionFormat</c>, then tests it against <c>VersionRange</c>.
        /// </summary>
        public static Result Evaluate(AdvisoryCheckDefinition check, params string?[] rawCandidates)
        {
            if (!VersionFormats.TryGet(check.VersionFormat, out var format))
                return new Result(false, null, false, $"Unknown VersionFormat '{check.VersionFormat}'. Available: {string.Join(", ", VersionFormats.Names)}.");

            VersionRange? range = null;
            if (!string.IsNullOrWhiteSpace(check.VersionRange) &&
                !VersionRange.TryParse(check.VersionRange, out range, out string rangeError))
            {
                return new Result(false, null, false, rangeError);
            }

            foreach (string? raw in rawCandidates)
            {
                if (string.IsNullOrWhiteSpace(raw) || !format.TryNormalize(raw, out var version))
                    continue;

                return new Result(true, version.ToString(), range?.Matches(version) ?? true, null);
            }

            return new Result(false, null, false, null);
        }
    }

    public sealed class RegistryUninstallCheck : ISoftwareCheck
    {
        public string CheckType => "RegistryUninstall";

        private sealed record Entry(string Name, string? Version, string? Location, VersionProbe.Result Probe);

        public Task<CheckEvaluationResult> EvaluateAsync(
            AdvisoryContext context,
            AdvisoryCheckDefinition check,
            CancellationToken cancellationToken = default)
        {
            var roots = new[]
            {
                (RegistryHive.LocalMachine, RegistryView.Registry64),
                (RegistryHive.LocalMachine, RegistryView.Registry32),
                (RegistryHive.CurrentUser, RegistryView.Registry64)
            };
            const string subPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

            string targetPattern = check.Target ?? string.Empty;
            var matcher = BuildNameMatcher(targetPattern);
            var entries = new List<Entry>();

            foreach (var (hive, view) in roots)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(subPath);
                    if (uninstall == null)
                        continue;

                    foreach (string subName in uninstall.GetSubKeyNames())
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        using var appKey = uninstall.OpenSubKey(subName);
                        string? displayName = appKey?.GetValue("DisplayName")?.ToString();
                        if (string.IsNullOrWhiteSpace(displayName) || !matcher(displayName))
                            continue;

                        string? version = appKey!.GetValue("DisplayVersion")?.ToString();
                        string? location = appKey.GetValue("InstallLocation")?.ToString();
                        var probe = VersionProbe.Evaluate(check, version);

                        // The same product is commonly listed in several hives/views.
                        if (entries.Any(e => e.Name == displayName && e.Version == version))
                            continue;

                        entries.Add(new Entry(displayName, version, location, probe));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch
                {
                    // Unreadable hive: continue with the others.
                }
            }

            if (entries.Count == 0)
            {
                return Task.FromResult(new CheckEvaluationResult(
                    check.Negate, null, null,
                    $"'{targetPattern}' is not installed (not in the Uninstall registry).",
                    Found: false));
            }

            // A configuration error (bad range / format) is the same for every entry: report it once.
            string? error = entries.Select(e => e.Probe.Error).FirstOrDefault(e => e != null);
            if (error != null)
                throw new InvalidOperationException(error);

            // Evidence entry: one that is in range if any is, otherwise the newest installed.
            var best = entries.FirstOrDefault(e => e.Probe.InRange)
                ?? entries.OrderByDescending(e => e.Probe.Display is null ? null : ParseOrNull(e.Probe.Display), VersionComparer.Instance).First();

            if (!string.IsNullOrWhiteSpace(best.Location))
                context.Variables.TryAdd("InstallLocation", best.Location.TrimEnd('\\'));
            if (best.Probe.Display != null)
                context.Variables.TryAdd("DetectedVersion", best.Probe.Display);

            bool inRange = entries.Any(e => e.Probe.InRange);
            bool matched = check.Negate ? !inRange : inRange;

            string list = string.Join("; ", entries.Select(e => $"'{e.Name}' {e.Probe.Display ?? e.Version ?? "(no version)"}"));
            return Task.FromResult(new CheckEvaluationResult(
                matched,
                best.Probe.Display,
                best.Location,
                $"Installed: {list} -> {(inRange ? "in" : "outside")} affected range (match={matched})",
                Found: true));
        }

        private static SoftwareVersion? ParseOrNull(string text) =>
            SoftwareVersion.TryParse(text, out var v) ? v : null;

        private sealed class VersionComparer : IComparer<SoftwareVersion?>
        {
            public static readonly VersionComparer Instance = new();
            public int Compare(SoftwareVersion? x, SoftwareVersion? y) =>
                x is null ? (y is null ? 0 : -1) : x.CompareTo(y);
        }

        /// <summary>
        /// Name patterns: plain text = case-insensitive "contains"; "exact:Name"; "regex:Pattern".
        /// </summary>
        private static Func<string, bool> BuildNameMatcher(string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return _ => false;

            if (pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
            {
                var regex = new Regex(pattern[6..], RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
                return name => regex.IsMatch(name);
            }

            if (pattern.StartsWith("exact:", StringComparison.OrdinalIgnoreCase))
            {
                string exact = pattern[6..].Trim();
                return name => string.Equals(name, exact, StringComparison.OrdinalIgnoreCase);
            }

            return name => name.Contains(pattern, StringComparison.OrdinalIgnoreCase);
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
                    $"File not found: {resolvedPath}",
                    Found: false));
            }

            var fvi = FileVersionInfo.GetVersionInfo(resolvedPath);
            string numeric = $"{fvi.FileMajorPart}.{fvi.FileMinorPart}.{fvi.FileBuildPart}.{fvi.FilePrivatePart}";
            var probe = VersionProbe.Evaluate(check, fvi.ProductVersion, fvi.FileVersion, numeric);
            if (probe.Error != null)
                throw new InvalidOperationException(probe.Error);

            string? dir = Path.GetDirectoryName(resolvedPath);
            if (!string.IsNullOrWhiteSpace(dir))
                context.Variables.TryAdd("InstallLocation", dir);
            if (probe.Display != null)
                context.Variables.TryAdd("DetectedVersion", probe.Display);

            bool matched = check.Negate ? !probe.InRange : probe.InRange;
            return Task.FromResult(new CheckEvaluationResult(
                matched,
                probe.Display,
                dir,
                $"File '{Path.GetFileName(resolvedPath)}' version {probe.Display ?? "unknown"} -> {(probe.InRange ? "in" : "outside")} affected range (match={matched})",
                Found: true));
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
                    $"Registry key not found: {resolvedPath}",
                    Found: false));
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
                        $"Registry value '{check.ValueName}' missing at '{resolvedPath}'.",
                    Found: false));
                }

                string valStr = rawVal.ToString() ?? string.Empty;
                bool matches = true;
                string? display = null;

                if (!string.IsNullOrWhiteSpace(check.VersionRange))
                {
                    var probe = VersionProbe.Evaluate(check, valStr);
                    if (probe.Error != null)
                        throw new InvalidOperationException(probe.Error);
                    matches = probe.InRange;
                    display = probe.Display;
                }
                else if (check.ExpectedValue != null)
                {
                    matches = string.Equals(valStr, check.ExpectedValue, StringComparison.OrdinalIgnoreCase);
                }

                if (display != null)
                    context.Variables.TryAdd("DetectedVersion", display);

                bool finalMatch = check.Negate ? !matches : matches;
                return Task.FromResult(new CheckEvaluationResult(
                    finalMatch,
                    display,
                    null,
                    $"Registry '{check.ValueName}' = '{valStr}' (match={finalMatch})",
                    Found: true));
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
                $"Path '{resolvedPath}' exists={exists} (match={matched})",
                Found: exists));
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
                    $"File not found: {resolvedPath}",
                    Found: false);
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
                $"File '{Path.GetFileName(resolvedPath)}' contains '{needle}'={contains} (match={matched})",
                Found: true);
        }
    }
}
