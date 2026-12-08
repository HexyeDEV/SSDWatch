using System.Text.Json;
using System.Text.Json.Serialization;

namespace SSDWatch.Advisories
{
    public sealed class JsonAdvisoryModule : ISoftwareAdvisoryModule
    {
        private readonly AdvisoryRuleDefinition _rule;
        private readonly IReadOnlyDictionary<string, ISoftwareCheck> _checks;
        private readonly IReadOnlyDictionary<string, ISoftwareFixAction> _fixActions;

        public JsonAdvisoryModule(
            AdvisoryRuleDefinition rule,
            string sourceLabel,
            IReadOnlyDictionary<string, ISoftwareCheck> checks,
            IReadOnlyDictionary<string, ISoftwareFixAction> fixActions)
        {
            _rule = rule;
            SourceLabel = sourceLabel;
            _checks = checks;
            _fixActions = fixActions;
        }

        public string ModuleId => _rule.Id;
        public string SourceLabel { get; }

        private sealed record CheckOutcome(AdvisoryCheckDefinition Definition, CheckEvaluationResult? Result, string? Error)
        {
            public bool Matched => Result?.Matched == true;
            public bool Found => Result != null && (Result.Found ?? (Result.DetectedVersion != null || Result.Matched));
        }

        /// <summary>
        /// Checks that reference tokens such as {InstallLocation} must run after the checks that define them,
        /// whatever order the rule file lists them in. OrderBy is stable, so the rest keeps its order.
        /// </summary>
        private IEnumerable<AdvisoryCheckDefinition> OrderedChecks() =>
            _rule.Checks.OrderBy(c => (c.Target ?? string.Empty).Contains('{') ? 1 : 0);

        private string? ValidateCheck(AdvisoryCheckDefinition check)
        {
            if (!_checks.ContainsKey(check.Type))
                return $"Unknown check type '{check.Type}'. Available: {string.Join(", ", _checks.Keys.OrderBy(k => k))}.";
            if (!VersionFormats.TryGet(check.VersionFormat, out _))
                return $"Unknown VersionFormat '{check.VersionFormat}'. Available: {string.Join(", ", VersionFormats.Names)}.";
            if (!string.IsNullOrWhiteSpace(check.VersionRange) &&
                !VersionRange.TryParse(check.VersionRange, out _, out string rangeError))
                return rangeError;
            return null;
        }

        private async Task<List<CheckOutcome>> RunChecksAsync(AdvisoryContext context, CancellationToken cancellationToken)
        {
            var outcomes = new List<CheckOutcome>();
            foreach (var checkDef in OrderedChecks())
            {
                string? problem = ValidateCheck(checkDef);
                if (problem != null)
                {
                    outcomes.Add(new CheckOutcome(checkDef, null, problem));
                    continue;
                }

                try
                {
                    var res = await _checks[checkDef.Type].EvaluateAsync(context, checkDef, cancellationToken);
                    outcomes.Add(new CheckOutcome(checkDef, res, null));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    outcomes.Add(new CheckOutcome(checkDef, null, $"{checkDef.Type} check failed: {ex.Message}"));
                }
            }
            return outcomes;
        }

        public async Task<AdvisoryEvaluationResult> EvaluateAsync(CancellationToken cancellationToken = default)
        {
            var context = new AdvisoryContext();
            var details = new List<string>();
            bool matchAny = string.Equals(_rule.MatchMode, "Any", StringComparison.OrdinalIgnoreCase);

            var fixPreview = _rule.Fixes
                .Select(f => _fixActions.TryGetValue(f.Type, out var impl)
                    ? impl.Describe(f, context)
                    : $"{f.Type}: {f.Title}")
                .ToList();

            foreach (var f in _rule.Fixes.Where(f => !_fixActions.ContainsKey(f.Type)))
                details.Add($"Warning: fix step '{f.Title}' uses unknown action type '{f.Type}'.");

            if (!_rule.Enabled)
            {
                details.Add("Rule is disabled (\"Enabled\": false).");
                return Build(AdvisoryStatus.Disabled, details, null, fixPreview);
            }

            if (_rule.Checks.Count == 0)
            {
                details.Add("Rule has no checks, so it can never match.");
                return Build(AdvisoryStatus.Error, details, null, fixPreview);
            }

            var outcomes = await RunChecksAsync(context, cancellationToken);

            foreach (var o in outcomes)
            {
                string label = string.IsNullOrWhiteSpace(o.Definition.Target) ? o.Definition.Type : $"{o.Definition.Type} {o.Definition.Target}";
                details.Add(o.Error != null ? $"ERROR [{label}] {o.Error}" : $"[{o.Definition.Type}] {o.Result!.Details}");
            }

            bool overall = matchAny ? outcomes.Any(o => o.Matched) : outcomes.All(o => o.Matched);
            bool anyError = outcomes.Any(o => o.Error != null);

            AdvisoryStatus status =
                overall ? AdvisoryStatus.Affected :
                anyError ? AdvisoryStatus.Error :
                outcomes.All(o => !o.Found) ? AdvisoryStatus.NotInstalled :
                AdvisoryStatus.NotAffected;

            // The installed version and the range it was compared with MUST come from the same check, or the
            // two columns end up in different notations. Prefer the check that matched, then any that found a
            // version - independent of the order the checks are written in.
            var withVersion = outcomes.Where(o => o.Result?.DetectedVersion != null).ToList();
            var evidence = withVersion.FirstOrDefault(o => o.Matched) ?? withVersion.FirstOrDefault();

            return Build(status, details, evidence, fixPreview, overall);
        }

        private AdvisoryEvaluationResult Build(
            AdvisoryStatus status,
            List<string> details,
            CheckOutcome? evidence,
            List<string> fixPreview,
            bool affected = false)
        {
            string? spec = evidence?.Definition.VersionRange;
            if (string.IsNullOrWhiteSpace(spec))
            {
                spec = evidence != null
                    ? null
                    : _rule.Checks.Select(c => c.VersionRange).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            }

            string? evidenceLabel = evidence == null
                ? null
                : string.IsNullOrWhiteSpace(evidence.Definition.Target)
                    ? evidence.Definition.Type
                    : $"{evidence.Definition.Type}: {evidence.Definition.Target}";

            return new AdvisoryEvaluationResult(
                _rule.Id,
                _rule.Name,
                _rule.Vendor,
                _rule.Severity,
                _rule.Enabled,
                affected,
                evidence?.Result?.DetectedVersion,
                spec,
                evidence?.Result?.InstallLocation,
                _rule.Description,
                _rule.ReferenceUrl,
                _rule.ProcessNames,
                details,
                fixPreview,
                SourceLabel,
                status,
                evidenceLabel);
        }

        public async Task<FixExecutionResult> ApplyFixAsync(
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var context = new AdvisoryContext();
            var logs = new List<string>();

            // Re-run checks first to populate context variables like {InstallLocation}
            await RunChecksAsync(context, cancellationToken);

            if (_rule.Fixes.Count == 0)
            {
                return new FixExecutionResult(false, "No fix actions defined for this rule.", logs);
            }

            foreach (var step in _rule.Fixes)
            {
                if (!_fixActions.TryGetValue(step.Type, out var actionImpl))
                {
                    string err = $"Unknown fix action type '{step.Type}'.";
                    logs.Add(err);
                    progress?.Report(err);
                    return new FixExecutionResult(false, err, logs);
                }

                string desc = actionImpl.Describe(step, context);
                logs.Add($"[Step] {desc}");
                progress?.Report($"[Step] {desc}");

                var stepProgress = new Progress<string>(msg =>
                {
                    logs.Add(msg);
                    progress?.Report(msg);
                });

                var res = await actionImpl.ExecuteAsync(step, context, stepProgress, cancellationToken);
                logs.Add($"[Result] {res.Output}");
                progress?.Report($"[Result] {res.Output}");

                if (!res.Success)
                {
                    return new FixExecutionResult(false, $"Step failed: {res.Output}", logs);
                }
            }

            return new FixExecutionResult(true, $"Applied {_rule.Fixes.Count} fix step(s) successfully.", logs);
        }
    }

    public sealed class AdvisoryEngine
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private readonly Dictionary<string, ISoftwareCheck> _checks = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ISoftwareFixAction> _fixActions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ISoftwareAdvisoryModule> _codeModules = new();

        public string UserRulesDirectory { get; }
        public string BuiltInRulesDirectory { get; }

        public AdvisoryEngine(string? customUserRulesDir = null, string? customBuiltInDir = null)
        {
            UserRulesDirectory = customUserRulesDir ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SSDWatch",
                "advisories");

            BuiltInRulesDirectory = customBuiltInDir ?? Path.Combine(
                AppContext.BaseDirectory,
                "BuiltInAdvisories");

            RegisterBuiltIns();
        }

        private void RegisterBuiltIns()
        {
            RegisterCheck(new RegistryUninstallCheck());
            RegisterCheck(new FileVersionCheck());
            RegisterCheck(new RegistryValueCheck());
            RegisterCheck(new FileExistsCheck());
            RegisterCheck(new FileContainsCheck());

            RegisterFixAction(new RunCommandFixAction());
            RegisterFixAction(new DownloadAndRunFixAction());
            RegisterFixAction(new SetRegistryValueFixAction());
            RegisterFixAction(new ReplaceInFileFixAction());
            RegisterFixAction(new WriteFileFixAction());
            RegisterFixAction(new KillProcessFixAction());
            RegisterFixAction(new OpenUrlFixAction());
        }

        public void RegisterCheck(ISoftwareCheck check) => _checks[check.CheckType] = check;
        public void RegisterFixAction(ISoftwareFixAction action) => _fixActions[action.ActionType] = action;
        public void RegisterModule(ISoftwareAdvisoryModule module) => _codeModules.Add(module);

        /// <summary>Rule files that could not be loaded during the last <see cref="LoadAllModules"/> call.</summary>
        public IReadOnlyList<(string File, string Problem)> LastLoadIssues { get; private set; } = Array.Empty<(string, string)>();

        public IReadOnlyList<ISoftwareAdvisoryModule> LoadAllModules()
        {
            var modules = new List<ISoftwareAdvisoryModule>(_codeModules);
            var seenIds = new HashSet<string>(modules.Select(m => m.ModuleId), StringComparer.OrdinalIgnoreCase);
            var issues = new List<(string, string)>();

            // User rules override built-in rules if same Id
            LoadJsonModulesFromDirectory(UserRulesDirectory, "User Rule", modules, seenIds, issues);
            LoadJsonModulesFromDirectory(BuiltInRulesDirectory, "Built-in Rule", modules, seenIds, issues);

            LastLoadIssues = issues;
            return modules;
        }

        public async Task<IReadOnlyList<AdvisoryEvaluationResult>> EvaluateAllAsync(CancellationToken cancellationToken = default)
        {
            var modules = LoadAllModules();
            var results = new List<AdvisoryEvaluationResult>(modules.Count);

            // Broken rule files are shown as errors instead of silently disappearing.
            foreach (var (file, problem) in LastLoadIssues)
            {
                results.Add(new AdvisoryEvaluationResult(
                    "load-error:" + file, Path.GetFileName(file), "Unknown", Models.AlertSeverity.Info,
                    true, false, null, null, null,
                    $"This rule file could not be loaded: {problem}", null,
                    Array.Empty<string>(), new[] { $"{file}", problem }, Array.Empty<string>(),
                    "Rule file", AdvisoryStatus.Error));
            }

            foreach (var module in modules)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    results.Add(await module.EvaluateAsync(cancellationToken));
                }
                catch (Exception ex)
                {
                    results.Add(new AdvisoryEvaluationResult(
                        module.ModuleId,
                        module.ModuleId,
                        "Unknown",
                        Models.AlertSeverity.Info,
                        false,
                        false,
                        null,
                        null,
                        null,
                        $"Error evaluating rule: {ex.Message}",
                        null,
                        Array.Empty<string>(),
                        new[] { ex.Message },
                        Array.Empty<string>(),
                        module.SourceLabel,
                        AdvisoryStatus.Error));
                }
            }

            return results
                .OrderBy(r => r.Status switch
                {
                    AdvisoryStatus.Affected => 0,
                    AdvisoryStatus.Error => 1,
                    AdvisoryStatus.NotAffected => 2,
                    AdvisoryStatus.NotInstalled => 3,
                    _ => 4
                })
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public async Task<FixExecutionResult> ApplyFixAsync(
            string ruleId,
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var module = LoadAllModules().FirstOrDefault(m =>
                m.ModuleId.Equals(ruleId, StringComparison.OrdinalIgnoreCase));

            if (module == null)
                return new FixExecutionResult(false, $"Rule '{ruleId}' not found.", Array.Empty<string>());

            return await module.ApplyFixAsync(progress, cancellationToken);
        }

        public string EnsureUserSampleTemplate()
        {
            Directory.CreateDirectory(UserRulesDirectory);
            string samplePath = Path.Combine(UserRulesDirectory, "example-ssd-rule.template.json");
            if (!File.Exists(samplePath))
            {
                var sample = CreateSampleRule();
                File.WriteAllText(samplePath, JsonSerializer.Serialize(sample, JsonOptions));
            }
            return samplePath;
        }

        public static AdvisoryRuleDefinition CreateSampleRule() => new()
        {
            Id = "example-app-excessive-logging",
            Name = "Example App (Excessive Logging Bug)",
            Vendor = "ExampleVendor",
            Severity = Models.AlertSeverity.Warning,
            Enabled = false, // Set to true once customized for a real program!
            Description = "Versions 1.0.0 to 1.4.1 write verbose debug logs continuously to SSD. Updating to 1.4.2+ or disabling verbose logging resolves the issue.",
            ReferenceUrl = "https://example.com/release-notes",
            MatchMode = "All",
            ProcessNames = new List<string> { "exampleapp" },
            Checks = new List<AdvisoryCheckDefinition>
            {
                new()
                {
                    Type = "RegistryUninstall",
                    Target = "Example App",
                    VersionRange = ">=1.0.0 && <1.4.2"
                },
                new()
                {
                    Type = "FileVersion",
                    Target = @"{InstallLocation}\ExampleApp.exe",
                    VersionRange = "<1.4.2"
                }
            },
            Fixes = new List<AdvisoryFixStepDefinition>
            {
                new()
                {
                    Type = "KillProcess",
                    Title = "Stop Example App before updating",
                    ProcessName = "exampleapp"
                },
                new()
                {
                    Type = "RunCommand",
                    Title = "Upgrade via winget (or run silent installer)",
                    Command = "winget",
                    Arguments = "upgrade --id ExampleVendor.ExampleApp --silent --accept-package-agreements"
                }
            }
        };

        private void LoadJsonModulesFromDirectory(
            string dir,
            string sourceLabel,
            List<ISoftwareAdvisoryModule> modules,
            HashSet<string> seenIds,
            List<(string File, string Problem)> issues)
        {
            if (!Directory.Exists(dir))
                return;

            foreach (string file in Directory.GetFiles(dir, "*.json", SearchOption.AllDirectories))
            {
                try
                {
                    string json = File.ReadAllText(file);
                    var rule = JsonSerializer.Deserialize<AdvisoryRuleDefinition>(json, JsonOptions);
                    if (rule == null || string.IsNullOrWhiteSpace(rule.Id))
                    {
                        issues.Add((file, "Missing required \"Id\"."));
                        continue;
                    }

                    // Same Id already loaded from a higher-priority location => deliberately overridden.
                    if (!seenIds.Add(rule.Id))
                        continue;

                    modules.Add(new JsonAdvisoryModule(rule, $"{sourceLabel} ({Path.GetFileName(file)})", _checks, _fixActions));
                }
                catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
                {
                    issues.Add((file, ex is JsonException je
                        ? $"Invalid JSON: {je.Message}"
                        : ex.Message));
                }
            }
        }
    }
}
