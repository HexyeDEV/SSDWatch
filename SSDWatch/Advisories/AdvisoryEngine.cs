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

        public async Task<AdvisoryEvaluationResult> EvaluateAsync(CancellationToken cancellationToken = default)
        {
            var context = new AdvisoryContext();
            var checkDetails = new List<string>();
            string? detectedVersion = null;
            string? installLocation = null;

            bool matchAny = string.Equals(_rule.MatchMode, "Any", StringComparison.OrdinalIgnoreCase);
            bool overallMatch = _rule.Enabled && _rule.Checks.Count > 0 && !matchAny;

            if (_rule.Enabled)
            {
                foreach (var checkDef in _rule.Checks)
                {
                    if (!_checks.TryGetValue(checkDef.Type, out var impl))
                    {
                        checkDetails.Add($"Unknown check type '{checkDef.Type}'.");
                        if (!matchAny) overallMatch = false;
                        continue;
                    }

                    var res = await impl.EvaluateAsync(context, checkDef, cancellationToken);
                    checkDetails.Add(res.Details);

                    detectedVersion ??= res.DetectedVersion;
                    installLocation ??= res.InstallLocation;

                    if (matchAny && res.Matched)
                        overallMatch = true;
                    else if (!matchAny && !res.Matched)
                        overallMatch = false;
                }
            }
            else
            {
                checkDetails.Add("Rule is disabled (enabled: false).");
            }

            var fixPreview = _rule.Fixes
                .Select(f => _fixActions.TryGetValue(f.Type, out var impl)
                    ? impl.Describe(f, context)
                    : $"{f.Type}: {f.Title}")
                .ToList();

            string? versionSpec = _rule.Checks
                .Select(c => c.VersionRange)
                .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

            return new AdvisoryEvaluationResult(
                _rule.Id,
                _rule.Name,
                _rule.Vendor,
                _rule.Severity,
                _rule.Enabled,
                overallMatch,
                detectedVersion,
                versionSpec,
                installLocation,
                _rule.Description,
                _rule.ReferenceUrl,
                _rule.ProcessNames,
                checkDetails,
                fixPreview,
                SourceLabel);
        }

        public async Task<FixExecutionResult> ApplyFixAsync(
            IProgress<string>? progress = null,
            CancellationToken cancellationToken = default)
        {
            var context = new AdvisoryContext();
            var logs = new List<string>();

            // Re-run checks first to populate context variables like {InstallLocation}
            foreach (var checkDef in _rule.Checks)
            {
                if (_checks.TryGetValue(checkDef.Type, out var checkImpl))
                {
                    await checkImpl.EvaluateAsync(context, checkDef, cancellationToken);
                }
            }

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

        public IReadOnlyList<ISoftwareAdvisoryModule> LoadAllModules()
        {
            var modules = new List<ISoftwareAdvisoryModule>(_codeModules);
            var seenIds = new HashSet<string>(modules.Select(m => m.ModuleId), StringComparer.OrdinalIgnoreCase);

            // User rules override built-in rules if same Id
            LoadJsonModulesFromDirectory(UserRulesDirectory, "User Rule", modules, seenIds);
            LoadJsonModulesFromDirectory(BuiltInRulesDirectory, "Built-in Rule", modules, seenIds);

            return modules;
        }

        public async Task<IReadOnlyList<AdvisoryEvaluationResult>> EvaluateAllAsync(CancellationToken cancellationToken = default)
        {
            var modules = LoadAllModules();
            var results = new List<AdvisoryEvaluationResult>(modules.Count);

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
                        module.SourceLabel));
                }
            }

            return results
                .OrderByDescending(r => r.IsAffected)
                .ThenByDescending(r => r.Enabled)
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
                    VersionRange = ">= 1.0.0 && < 1.4.2"
                },
                new()
                {
                    Type = "FileVersion",
                    Target = @"{InstallLocation}\ExampleApp.exe",
                    VersionRange = "< 1.4.2"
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
            HashSet<string> seenIds)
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
                        continue;

                    if (!seenIds.Add(rule.Id))
                        continue;

                    modules.Add(new JsonAdvisoryModule(rule, $"{sourceLabel} ({Path.GetFileName(file)})", _checks, _fixActions));
                }
                catch
                {
                    // Skip malformed JSON files gracefully
                }
            }
        }
    }
}
