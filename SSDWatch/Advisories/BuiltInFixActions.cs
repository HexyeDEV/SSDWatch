using Microsoft.Win32;
using System.Diagnostics;
using System.Security.Cryptography;

namespace SSDWatch.Advisories
{
    public sealed class RunCommandFixAction : ISoftwareFixAction
    {
        public string ActionType => "RunCommand";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string cmd = context.ResolveTokens(step.Command);
            string args = context.ResolveTokens(step.Arguments);
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Run command" : step.Title;
            return $"{title}: {cmd} {args}".Trim();
        }

        public async Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            string cmd = context.ResolveTokens(step.Command);
            string args = context.ResolveTokens(step.Arguments);
            string workDir = context.ResolveTokens(step.WorkingDirectory);

            if (string.IsNullOrWhiteSpace(cmd))
                return new FixStepResult(false, "Command is empty.");

            progress?.Report($"> {cmd} {args}");

            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = args,
                WorkingDirectory = string.IsNullOrWhiteSpace(workDir) ? Environment.CurrentDirectory : workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return new FixStepResult(false, $"Failed to start '{cmd}'.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(5, step.TimeoutSeconds)));

            string stdout = await proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            string stderr = await proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await proc.WaitForExitAsync(timeoutCts.Token);

            if (!string.IsNullOrWhiteSpace(stdout))
                progress?.Report(stdout.Trim());
            if (!string.IsNullOrWhiteSpace(stderr))
                progress?.Report(stderr.Trim());

            bool ok = proc.ExitCode == 0;
            return new FixStepResult(ok, $"Exit code {proc.ExitCode}");
        }
    }

    public sealed class DownloadAndRunFixAction : ISoftwareFixAction
    {
        private static readonly HttpClient SharedHttp = new();

        public string ActionType => "DownloadAndRun";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Download & run fix" : step.Title;
            return $"{title}: {step.Url} {context.ResolveTokens(step.Arguments)}".Trim();
        }

        public async Task<FixStepResult> ExecuteAsync(
    AdvisoryFixStepDefinition step,
    AdvisoryContext context,
    IProgress<string>? progress,
    CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(step.Url) || !Uri.TryCreate(step.Url, UriKind.Absolute, out var uri) ||
                uri.Scheme != Uri.UriSchemeHttps)
            {
                return new FixStepResult(false, "DownloadAndRun requires a valid HTTPS URL.");
            }

            string fileName = string.IsNullOrWhiteSpace(step.InstallerFileName)
                ? $"ssdwatch_fix_{Guid.NewGuid():N}.exe"
                : Path.GetFileName(step.InstallerFileName);

            // Isolate each download in a unique temp directory so locked files from prior runs never collide
            string workDir = Path.Combine(Path.GetTempPath(), $"SSDWatch_{Guid.NewGuid():N}");
            Directory.CreateDirectory(workDir);
            string destPath = Path.Combine(workDir, fileName);

            progress?.Report($"Downloading {uri} ...");
            using (var response = await SharedHttp.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                await response.Content.CopyToAsync(fs, cancellationToken);
                await fs.FlushAsync(cancellationToken);
            }

            if (!string.IsNullOrWhiteSpace(step.Sha256))
            {
                string hex;
                await using (var fs = new FileStream(destPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    byte[] hash = await SHA256.HashDataAsync(fs, cancellationToken);
                    hex = Convert.ToHexString(hash);
                }

                if (!hex.Equals(step.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectory(workDir);
                    return new FixStepResult(false, $"SHA-256 mismatch: expected {step.Sha256}, got {hex}.");
                }
                progress?.Report("SHA-256 verified.");
            }

            string args = context.ResolveTokens(step.Arguments);
            progress?.Report($"Executing {destPath} {args} ...");

            var psi = new ProcessStartInfo
            {
                FileName = destPath,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return new FixStepResult(false, "Failed to launch downloaded installer.");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(15, step.TimeoutSeconds)));

            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { /* ignore if already exited */ }
                throw;
            }

            int exitCode = proc.ExitCode;
            TryDeleteDirectory(workDir);

            return new FixStepResult(exitCode == 0, $"Installer exited with code {exitCode}.");
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup; Windows/AV may still hold a handle briefly
            }
        }
    }

    public sealed class SetRegistryValueFixAction : ISoftwareFixAction
    {
        public string ActionType => "SetRegistryValue";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string path = context.ResolveTokens(step.RegistryPath);
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Set registry value" : step.Title;
            return $"{title}: {path}\\{step.ValueName} = {step.ValueData} ({step.ValueKind})";
        }

        public Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            string regPath = context.ResolveTokens(step.RegistryPath);
            if (!RegistryValueCheck.TryOpenRegistryKey(regPath, writable: true, out var key) || key == null)
                return Task.FromResult(new FixStepResult(false, $"Cannot open/create registry key: {regPath}"));

            using (key)
            {
                string valName = step.ValueName ?? string.Empty;
                string rawData = context.ResolveTokens(step.ValueData);

                switch ((step.ValueKind ?? "DWord").ToUpperInvariant())
                {
                    case "DWORD":
                        key.SetValue(valName, int.Parse(rawData), RegistryValueKind.DWord);
                        break;
                    case "QWORD":
                        key.SetValue(valName, long.Parse(rawData), RegistryValueKind.QWord);
                        break;
                    default:
                        key.SetValue(valName, rawData, RegistryValueKind.String);
                        break;
                }

                progress?.Report($"Registry updated: {regPath}\\{valName} = {rawData}");
                return Task.FromResult(new FixStepResult(true, "Registry value updated."));
            }
        }
    }

    public sealed class ReplaceInFileFixAction : ISoftwareFixAction
    {
        public string ActionType => "ReplaceInFile";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string path = context.ResolveTokens(step.FilePath);
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Patch config file" : step.Title;
            return $"{title}: {path}";
        }

        public async Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            string path = context.ResolveTokens(step.FilePath);
            if (!File.Exists(path))
                return new FixStepResult(false, $"File not found: {path}");

            string original = await File.ReadAllTextAsync(path, cancellationToken);
            string find = step.FindText ?? string.Empty;
            string replace = step.ReplaceText ?? string.Empty;

            if (string.IsNullOrEmpty(find) || !original.Contains(find, StringComparison.Ordinal))
                return new FixStepResult(false, $"Pattern not found in {path}.");

            File.Copy(path, path + ".ssdwatch.bak", overwrite: true);
            string updated = original.Replace(find, replace, StringComparison.Ordinal);
            await File.WriteAllTextAsync(path, updated, cancellationToken);
            progress?.Report($"Patched {path} (backup saved as .ssdwatch.bak).");
            return new FixStepResult(true, "File patched.");
        }
    }

    public sealed class WriteFileFixAction : ISoftwareFixAction
    {
        public string ActionType => "WriteFile";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string path = context.ResolveTokens(step.FilePath);
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Write config file" : step.Title;
            return $"{title}: {path}";
        }

        public async Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            string path = context.ResolveTokens(step.FilePath);
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            if (File.Exists(path))
                File.Copy(path, path + ".ssdwatch.bak", overwrite: true);

            string content = context.ResolveTokens(step.FileContent);
            await File.WriteAllTextAsync(path, content, cancellationToken);
            progress?.Report($"Wrote {path}.");
            return new FixStepResult(true, "File written.");
        }
    }

    public sealed class KillProcessFixAction : ISoftwareFixAction
    {
        public string ActionType => "KillProcess";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Stop running process" : step.Title;
            return $"{title}: {step.ProcessName}";
        }

        public Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            string procName = (step.ProcessName ?? string.Empty).Trim();
            if (procName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                procName = procName[..^4];

            if (string.IsNullOrWhiteSpace(procName))
                return Task.FromResult(new FixStepResult(false, "ProcessName is empty."));

            var procs = Process.GetProcessesByName(procName);
            foreach (var p in procs)
            {
                using (p)
                {
                    try
                    {
                        p.Kill(entireProcessTree: true);
                        p.WaitForExit(5000);
                        progress?.Report($"Stopped {procName} (PID {p.Id}).");
                    }
                    catch (Exception ex)
                    {
                        progress?.Report($"Could not stop PID {p.Id}: {ex.Message}");
                    }
                }
            }

            return Task.FromResult(new FixStepResult(true, $"Stopped {procs.Length} instance(s) of {procName}."));
        }
    }

    public sealed class OpenUrlFixAction : ISoftwareFixAction
    {
        public string ActionType => "OpenUrl";

        public string Describe(AdvisoryFixStepDefinition step, AdvisoryContext context)
        {
            string title = string.IsNullOrWhiteSpace(step.Title) ? "Open vendor download page" : step.Title;
            return $"{title}: {step.Url}";
        }

        public Task<FixStepResult> ExecuteAsync(
            AdvisoryFixStepDefinition step,
            AdvisoryContext context,
            IProgress<string>? progress,
            CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(step.Url) || !Uri.TryCreate(step.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                return Task.FromResult(new FixStepResult(false, "Invalid URL."));
            }

            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            progress?.Report($"Opened {uri} in default browser.");
            return Task.FromResult(new FixStepResult(true, "Opened URL."));
        }
    }
}
