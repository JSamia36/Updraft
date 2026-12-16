using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class CliStatusInfo
    {
        public bool CodexSignedIn;
        public bool ClaudeInstalled;
        public bool OllamaInstalled;
    }

    public sealed class PingResult
    {
        public bool Ok;
        public string Summary;
        public int ElapsedMs;
    }

    public sealed class SttTestResult
    {
        public bool Ok;
        public string Text;
        public int ElapsedMs;
        public string Model;
        public string Error;
    }

    public sealed class KokoroStatusResult
    {
        public bool Ok;
        public bool Installed;
        public bool PackageInstalled;
        public bool ModelsPresent;
        public string ModelDir = "";
        public string ModelFile = "";
        public string Error = "";
    }

    public sealed class KokoroInstallResult
    {
        public bool Ok;
        public bool Installed;
        public string ModelDir = "";
        public string ModelFile = "";
        public string Summary = "";
        public string Error = "";
    }

    /// <summary>
    /// Starts and manages the local Freefall Python brain (`freefall serve`), or targets an
    /// external brain URL when AutoStartBrain is false / a remote BrainUrl is configured.
    /// Keeps stdin/parent tracking with FREEFALL_EXIT_WITH_APP=1 so the brain always exits
    /// when the Windows app closes or crashes. Passes DPAPI-decrypted API keys exclusively
    /// via the child process environment and scrubs secrets from all emitted log lines.
    /// </summary>
    public sealed class BrainHost : IDisposable
    {
        private static readonly Regex BearerBasicRegex = new Regex(@"\b(Bearer|Basic)\s+[A-Za-z0-9._~+/=\-]{6,}", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex OpenAiKeyRegex = new Regex(@"\bsk-[A-Za-z0-9_\-]{8,}", RegexOptions.Compiled);
        private static readonly Regex ElevenLabsKeyRegex = new Regex(@"\bsk_[A-Za-z0-9]{16,}", RegexOptions.Compiled);
        private static readonly Regex GoogleKeyRegex = new Regex(@"\bAIza[0-9A-Za-z_\-]{30,}", RegexOptions.Compiled);
        private static readonly Regex QuerySecretRegex = new Regex(@"([?&](?:key|api[_-]?key|access[_-]?token|token)=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private Process _proc;
        private readonly object _lock = new object();
        private string _activeWsUrl;
        private List<string> _knownSecrets = new List<string>();

        public int Port { get; private set; }
        public bool UsingExternalBrain { get; private set; }

        public string WsUrl
        {
            get
            {
                if (!string.IsNullOrEmpty(_activeWsUrl)) return _activeWsUrl;
                return "ws://127.0.0.1:" + (Port > 0 ? Port : 8765) + "/v1/session";
            }
        }

        public bool IsRunning
        {
            get
            {
                lock (_lock)
                {
                    if (UsingExternalBrain) return !string.IsNullOrEmpty(_activeWsUrl);
                    return _proc != null && !_proc.HasExited;
                }
            }
        }

        public event Action<string> LogLine;

        public static string RedactSecrets(string text, IEnumerable<string> extraSecrets = null)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            string t = text;
            if (extraSecrets != null)
            {
                foreach (string s in extraSecrets)
                {
                    if (!string.IsNullOrEmpty(s) && s.Length >= 8)
                    {
                        t = t.Replace(s, "[redacted]");
                    }
                }
            }
            t = BearerBasicRegex.Replace(t, "$1 [redacted]");
            t = OpenAiKeyRegex.Replace(t, "[redacted]");
            t = ElevenLabsKeyRegex.Replace(t, "[redacted]");
            t = GoogleKeyRegex.Replace(t, "[redacted]");
            t = QuerySecretRegex.Replace(t, "$1[redacted]");
            return t;
        }

        public static bool IsValidWsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            Uri uri;
            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out uri)) return false;
            string scheme = (uri.Scheme ?? "").ToLowerInvariant();
            if (scheme != "ws" && scheme != "wss") return false;
            if (string.IsNullOrWhiteSpace(uri.Host)) return false;
            if (!string.IsNullOrEmpty(uri.Fragment)) return false;
            return uri.Port >= 1 && uri.Port <= 65535;
        }

        public static bool IsLocalWsUrl(string url, out string host, out int port)
        {
            host = "127.0.0.1";
            port = 8765;
            if (!IsValidWsUrl(url)) return false;
            Uri uri = new Uri(url.Trim());
            string h = (uri.Host ?? "").Trim('[', ']').ToLowerInvariant();
            if (h != "127.0.0.1" && h != "localhost" && h != "::1") return false;
            host = h == "localhost" ? "127.0.0.1" : h;
            port = uri.IsDefaultPort ? 8765 : uri.Port;
            return true;
        }

        public static string FindRepoRoot()
        {
            string dir = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(dir); i++)
            {
                if (File.Exists(Path.Combine(dir, "pyproject.toml")) && Directory.Exists(Path.Combine(dir, "src", "freefall")))
                {
                    return dir;
                }
                dir = Directory.GetParent(dir) != null ? Directory.GetParent(dir).FullName : null;
            }
            return Environment.CurrentDirectory;
        }

        public static string FindPythonExe(string repoRoot)
        {
            string[] candidates = new[]
            {
                Path.Combine(repoRoot, ".venv", "Scripts", "python.exe"),
                Path.Combine(repoRoot, "python", "python.exe"),
                Path.Combine(repoRoot, ".scratch", "upstream-brain", "venv", "Scripts", "python.exe"),
                "python.exe"
            };
            foreach (string c in candidates)
            {
                if (c == "python.exe" || File.Exists(c)) return c;
            }
            return "python.exe";
        }

        public static CliStatusInfo DetectCliStatuses()
        {
            var info = new CliStatusInfo();
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);

                if (!string.IsNullOrEmpty(home))
                {
                    info.CodexSignedIn =
                        File.Exists(Path.Combine(home, ".codex", "auth.json")) ||
                        File.Exists(Path.Combine(home, ".codex", ".credentials.json"));
                }

                bool claudeFound = false;
                if (!string.IsNullOrEmpty(home))
                {
                    claudeFound =
                        File.Exists(Path.Combine(home, ".local", "bin", "claude.exe")) ||
                        File.Exists(Path.Combine(home, ".claude", "local", "claude.exe"));
                }
                if (!claudeFound && !string.IsNullOrEmpty(localApp))
                {
                    claudeFound = File.Exists(Path.Combine(localApp, "Programs", "claude", "claude.exe"));
                }
                if (!claudeFound && !string.IsNullOrEmpty(appData))
                {
                    claudeFound =
                        File.Exists(Path.Combine(appData, "npm", "claude.cmd")) ||
                        File.Exists(Path.Combine(appData, "npm", "claude.exe"));
                }
                if (!claudeFound)
                {
                    claudeFound = FindExeOnPath("claude.exe", "claude.cmd");
                }
                info.ClaudeInstalled = claudeFound;

                bool ollamaFound = false;
                if (!string.IsNullOrEmpty(localApp))
                {
                    ollamaFound = File.Exists(Path.Combine(localApp, "Programs", "Ollama", "ollama.exe"));
                }
                if (!ollamaFound && !string.IsNullOrEmpty(progFiles))
                {
                    ollamaFound = File.Exists(Path.Combine(progFiles, "Ollama", "ollama.exe"));
                }
                if (!ollamaFound)
                {
                    ollamaFound = FindExeOnPath("ollama.exe");
                }
                info.OllamaInstalled = ollamaFound;
            }
            catch { }
            return info;
        }

        private static bool FindExeOnPath(params string[] exeNames)
        {
            if (exeNames == null || exeNames.Length == 0) return false;
            string pathEnv = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrWhiteSpace(pathEnv)) return false;
            string[] dirs = pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < dirs.Length; i++)
            {
                string dir = dirs[i].Trim().Trim('"');
                if (string.IsNullOrEmpty(dir)) continue;
                for (int j = 0; j < exeNames.Length; j++)
                {
                    try
                    {
                        if (File.Exists(Path.Combine(dir, exeNames[j]))) return true;
                    }
                    catch { }
                }
            }
            return false;
        }

        public static int PickFreePort(int preferred)
        {
            if (IsPortFree(preferred)) return preferred;
            for (int p = 8767; p < 8820; p++)
            {
                if (IsPortFree(p)) return p;
            }
            var listener = new TcpListener(IPAddress.Loopback, 0);
            try
            {
                listener.Start();
                return ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        private static bool IsPortFree(int port)
        {
            if (port < 1024 || port > 65535) return false;
            try
            {
                using (var client = new TcpClient())
                {
                    var ar = client.BeginConnect(IPAddress.Loopback, port, null, null);
                    bool connected = ar.AsyncWaitHandle.WaitOne(120);
                    if (connected && client.Connected)
                    {
                        try { client.EndConnect(ar); } catch { }
                        return false;
                    }
                }
            }
            catch { }
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (listener != null) { try { listener.Stop(); } catch { } }
            }
        }

        public async Task<bool> StartAsync(AppSettings settings, Dictionary<string, string> keys)
        {
            Stop();

            lock (_lock)
            {
                _knownSecrets = new List<string>();
                if (keys != null)
                {
                    foreach (var kv in keys)
                    {
                        if (!string.IsNullOrWhiteSpace(kv.Value)) _knownSecrets.Add(kv.Value.Trim());
                    }
                }
            }

            string customUrl = settings != null ? (settings.BrainUrl ?? "").Trim() : "";
            bool autoStart = settings == null || settings.AutoStartBrain;
            int prefPort = (settings != null && settings.PreferredPort > 0) ? settings.PreferredPort : 8765;

            if (!autoStart)
            {
                string targetUrl = string.IsNullOrEmpty(customUrl)
                    ? ("ws://127.0.0.1:" + prefPort + "/v1/session")
                    : customUrl;
                if (!IsValidWsUrl(targetUrl))
                {
                    EmitLog("Invalid Brain URL: " + targetUrl + " (expected ws:// or wss://)");
                    return false;
                }
                // Guardrail: if AutoStartBrain was accidentally toggled off with no custom
                // external BrainUrl and nothing is listening on localhost, start the local
                // brain automatically instead of trapping the user permanently Offline.
                if (string.IsNullOrEmpty(customUrl) && IsPortFree(prefPort))
                {
                    EmitLog("AutoStartBrain=false with no custom BrainUrl and nothing listening on :" + prefPort + " — starting local brain automatically.");
                }
                else
                {
                    Uri u = new Uri(targetUrl);
                    Port = u.IsDefaultPort ? prefPort : u.Port;
                    _activeWsUrl = targetUrl;
                    UsingExternalBrain = true;
                    EmitLog("Using external brain at " + targetUrl + " (AutoStartBrain=false)");
                    return true;
                }
            }

            string localHost = "127.0.0.1";
            int requestedPort = prefPort;
            if (!string.IsNullOrEmpty(customUrl))
            {
                if (!IsValidWsUrl(customUrl))
                {
                    EmitLog("Invalid Brain URL: " + customUrl + " (expected ws:// or wss://)");
                    return false;
                }
                int urlPort;
                if (!IsLocalWsUrl(customUrl, out localHost, out urlPort))
                {
                    // Remote brain URL (e.g. wss://...): connect without spawning a local process.
                    Uri u = new Uri(customUrl);
                    Port = u.Port;
                    _activeWsUrl = customUrl;
                    UsingExternalBrain = true;
                    EmitLog("Using remote brain at " + customUrl);
                    return true;
                }
                requestedPort = urlPort;
                // If an external brain is already listening on the explicitly configured local URL, reuse it.
                if (!IsPortFree(requestedPort))
                {
                    Port = requestedPort;
                    _activeWsUrl = customUrl;
                    UsingExternalBrain = true;
                    EmitLog("Using brain already running at " + customUrl);
                    return true;
                }
            }

            UsingExternalBrain = false;
            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            if (string.Equals(python, "python.exe", StringComparison.OrdinalIgnoreCase))
            {
                EmitLog("Python runtime (.venv\\Scripts\\python.exe or python\\python.exe) was not found. Close Updraft and double-click Setup Updraft.cmd to install dependencies.");
            }
            Port = !string.IsNullOrEmpty(customUrl) ? requestedPort : PickFreePort(requestedPort);
            _activeWsUrl = !string.IsNullOrEmpty(customUrl) ? customUrl : ("ws://127.0.0.1:" + Port + "/v1/session");

            string provider = (settings == null || string.IsNullOrWhiteSpace(settings.Provider)) ? "fake:demo" : settings.Provider.Trim();
            string stt = (settings == null || string.IsNullOrWhiteSpace(settings.BrainSttSpec)) ? "whisper:base.en" : settings.BrainSttSpec.Trim();
            string pointerLane = (settings != null && !string.IsNullOrWhiteSpace(settings.PointerLane)) ? settings.PointerLane.Trim() : "";

            string serveArgs = string.Format(
                "-m freefall.cli serve --host {0} --port {1} --provider \"{2}\" --stt \"{3}\"",
                localHost, Port, provider.Replace("\"", ""), stt.Replace("\"", "")
            );
            if (!string.IsNullOrEmpty(pointerLane) &&
                !string.Equals(pointerLane, "off", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(pointerLane, "none", StringComparison.OrdinalIgnoreCase))
            {
                serveArgs += " --pointer \"" + pointerLane.Replace("\"", "") + "\"";
            }

            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = serveArgs,
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            psi.EnvironmentVariables["FREEFALL_EXIT_WITH_APP"] = "1";
            psi.EnvironmentVariables["FREEFALL_PARENT_PID"] = Process.GetCurrentProcess().Id.ToString();
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

            // Pass decrypted keys ONLY to this child process's environment.
            var supplied = new List<string>();
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value;
                        supplied.Add(kv.Key);
                    }
                }
            }
            if (supplied.Count > 0)
            {
                psi.EnvironmentVariables["FREEFALL_APP_KEYS"] = string.Join(",", supplied);
            }

            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) EmitLog("[brain] " + e.Data); };
            proc.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) EmitLog("[brain err] " + e.Data); };

            try
            {
                lock (_lock)
                {
                    _proc = proc;
                    _proc.Start();
                    _proc.BeginOutputReadLine();
                    _proc.BeginErrorReadLine();
                }
            }
            catch (Exception ex)
            {
                lock (_lock)
                {
                    if (_proc == proc) _proc = null;
                }
                try { proc.Dispose(); } catch { }
                EmitLog("Failed to launch Python brain (" + python + "): " + ex.Message + ". Close Updraft and double-click Setup Updraft.cmd to install or repair .venv.");
                return false;
            }

            EmitLog("Starting Updraft brain on port " + Port + " (" + provider + ")...");
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 12.0)
            {
                if (proc.HasExited)
                {
                    EmitLog("Brain exited early with code " + proc.ExitCode + ". If Python dependencies are missing or broken, close Updraft and run Setup Updraft.cmd.");
                    return false;
                }
                if (!IsPortFree(Port))
                {
                    await Task.Delay(180);
                    return true;
                }
                await Task.Delay(120);
            }
            EmitLog("Timed out waiting for brain on port " + Port);
            return false;
        }

        public Task<PingResult> PingProviderAsync(string providerSpec, Dictionary<string, string> keys)
        {
            return Task.Run(() => RunPingProvider(providerSpec, keys));
        }

        public Task<SttTestResult> RunSttTestAsync(string wavPath, string sttSpec, Dictionary<string, string> keys)
        {
            return Task.Run(() => RunSttTest(wavPath, sttSpec, keys));
        }

        public async Task<string> RunDoctorJsonAsync(AppSettings settings, Dictionary<string, string> keys)
        {
            return await Task.Run(() => RunDoctorJson(settings, keys));
        }

        public async Task<KokoroStatusResult> CheckKokoroStatusAsync()
        {
            return await Task.Run(() => RunCheckKokoroStatus());
        }

        public async Task<KokoroInstallResult> InstallKokoroAsync(Action<string> onProgress)
        {
            return await InstallKokoroAsync(onProgress, CancellationToken.None);
        }

        public async Task<KokoroInstallResult> InstallKokoroAsync(Action<string> onProgress, CancellationToken ct)
        {
            return await Task.Run(() => RunInstallKokoro(onProgress, ct));
        }

        private KokoroStatusResult RunCheckKokoroStatus()
        {
            List<string> secrets;
            lock (_lock)
            {
                secrets = _knownSecrets != null ? new List<string>(_knownSecrets) : new List<string>();
            }

            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = "-m freefall.cli tts-install-kokoro --check",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

            Process p = null;
            try
            {
                p = new Process { StartInfo = psi };
                p.Start();
                Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                Task<string> errTask = p.StandardError.ReadToEndAsync();

                if (!p.WaitForExit(15000))
                {
                    KillProcessTree(p);
                    return new KokoroStatusResult
                    {
                        Ok = false,
                        Error = "Timed out checking Kokoro offline voice status"
                    };
                }

                string stdout = "";
                string stderr = "";
                try { if (outTask.Wait(1500)) stdout = outTask.Result ?? ""; } catch { }
                try { if (errTask.Wait(1500)) stderr = errTask.Result ?? ""; } catch { }

                string safeOut = RedactSecrets(stdout, secrets);
                string safeErr = RedactSecrets(stderr, secrets);
                return ParseKokoroStatusOutput(p.ExitCode, safeOut, safeErr);
            }
            catch (Exception ex)
            {
                return new KokoroStatusResult
                {
                    Ok = false,
                    Error = RedactSecrets(ex.Message, secrets)
                };
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        public static KokoroStatusResult ParseKokoroStatusOutput(int exitCode, string safeOut, string safeErr)
        {
            string jsonCandidate = ExtractLastJsonLineOrObject(safeOut);
            if (!string.IsNullOrEmpty(jsonCandidate))
            {
                try
                {
                    var js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                    var dict = js.Deserialize<Dictionary<string, object>>(jsonCandidate);
                    if (dict != null)
                    {
                        bool installed = ReadJsonBool(dict, "installed", false);
                        bool pkgInstalled = ReadJsonBool(dict, "package_installed", installed);
                        bool modelsPresent = ReadJsonBool(dict, "models_present", installed);
                        bool ok = ReadJsonBool(dict, "ok", exitCode == 0);
                        string err = ReadJsonString(dict, "error") ?? "";
                        return new KokoroStatusResult
                        {
                            Ok = ok,
                            Installed = installed,
                            PackageInstalled = pkgInstalled,
                            ModelsPresent = modelsPresent,
                            ModelDir = ReadJsonString(dict, "model_dir") ?? "",
                            ModelFile = ReadJsonString(dict, "model_file") ?? "",
                            Error = err
                        };
                    }
                }
                catch { }
            }

            string errMsg = LastNonEmptyLine(safeErr);
            if (string.IsNullOrEmpty(errMsg)) errMsg = LastNonEmptyLine(safeOut);
            if (string.IsNullOrEmpty(errMsg))
            {
                errMsg = exitCode == 0 ? "No status JSON returned by tts-install-kokoro --check" : ("Kokoro check failed (exit " + exitCode + ")");
            }
            return new KokoroStatusResult
            {
                Ok = false,
                Installed = false,
                Error = errMsg
            };
        }

        private KokoroInstallResult RunInstallKokoro(Action<string> onProgress, CancellationToken ct)
        {
            List<string> secrets;
            lock (_lock)
            {
                secrets = _knownSecrets != null ? new List<string>(_knownSecrets) : new List<string>();
            }

            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = "-m freefall.cli tts-install-kokoro --json",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";

            var outLines = new List<string>();
            var errLines = new List<string>();
            object lineLock = new object();

            Action<string> reportProgress = delegate(string msg)
            {
                if (string.IsNullOrWhiteSpace(msg)) return;
                string safe = RedactSecrets(msg, secrets).Trim();
                if (string.IsNullOrEmpty(safe)) return;
                EmitLog("[kokoro] " + safe);
                if (onProgress != null)
                {
                    try { onProgress(safe); } catch { }
                }
            };

            Process p = null;
            try
            {
                reportProgress("Starting offline Kokoro neural voice installer...");
                p = new Process { StartInfo = psi };
                p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    string safe = RedactSecrets(e.Data, secrets);
                    lock (lineLock) { outLines.Add(safe); }
                    if (!safe.TrimStart().StartsWith("{"))
                    {
                        reportProgress(safe);
                    }
                };
                p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (string.IsNullOrEmpty(e.Data)) return;
                    string safe = RedactSecrets(e.Data, secrets);
                    lock (lineLock) { errLines.Add(safe); }
                    reportProgress(safe);
                };

                p.Start();
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();

                var sw = Stopwatch.StartNew();
                while (!p.WaitForExit(250))
                {
                    if (ct.IsCancellationRequested)
                    {
                        KillProcessTree(p);
                        return new KokoroInstallResult
                        {
                            Ok = false,
                            Installed = false,
                            Error = "Installation cancelled"
                        };
                    }
                    if (sw.Elapsed.TotalSeconds >= 300.0)
                    {
                        KillProcessTree(p);
                        return new KokoroInstallResult
                        {
                            Ok = false,
                            Installed = false,
                            Error = "Timed out after 5 minutes installing Kokoro offline voice"
                        };
                    }
                }
                // Flush async stdout/stderr callbacks.
                p.WaitForExit();

                string combinedOut;
                string combinedErr;
                lock (lineLock)
                {
                    combinedOut = string.Join("\n", outLines.ToArray());
                    combinedErr = string.Join("\n", errLines.ToArray());
                }

                return ParseKokoroInstallOutput(p.ExitCode, combinedOut, combinedErr);
            }
            catch (Exception ex)
            {
                string err = RedactSecrets(ex.Message, secrets);
                EmitLog("[kokoro] Install exception: " + err);
                return new KokoroInstallResult
                {
                    Ok = false,
                    Installed = false,
                    Error = err
                };
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        public static KokoroInstallResult ParseKokoroInstallOutput(int exitCode, string safeOut, string safeErr)
        {
            string jsonCandidate = ExtractLastJsonLineOrObject(safeOut);
            if (!string.IsNullOrEmpty(jsonCandidate))
            {
                try
                {
                    var js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                    var dict = js.Deserialize<Dictionary<string, object>>(jsonCandidate);
                    if (dict != null)
                    {
                        bool installed = ReadJsonBool(dict, "installed", exitCode == 0);
                        bool ok = ReadJsonBool(dict, "ok", exitCode == 0 && installed);
                        string modelDir = ReadJsonString(dict, "model_dir") ?? "";
                        string modelFile = ReadJsonString(dict, "model_file") ?? "";
                        string summary = ReadJsonString(dict, "summary") ?? ReadJsonString(dict, "message") ?? "";
                        string err = ReadJsonString(dict, "error") ?? "";
                        if (string.IsNullOrWhiteSpace(summary) && ok)
                        {
                            summary = "Offline Kokoro neural voice installed and ready";
                        }
                        if (!ok && string.IsNullOrWhiteSpace(err))
                        {
                            err = LastNonEmptyLine(safeErr);
                            if (string.IsNullOrWhiteSpace(err)) err = "Kokoro install failed (exit " + exitCode + ")";
                        }
                        return new KokoroInstallResult
                        {
                            Ok = ok,
                            Installed = installed,
                            ModelDir = modelDir,
                            ModelFile = modelFile,
                            Summary = summary,
                            Error = ok ? "" : err
                        };
                    }
                }
                catch { }
            }

            if (exitCode == 0)
            {
                string sum = LastNonEmptyLine(safeOut);
                if (string.IsNullOrWhiteSpace(sum)) sum = "Offline Kokoro neural voice installed and ready";
                return new KokoroInstallResult
                {
                    Ok = true,
                    Installed = true,
                    Summary = sum,
                    Error = ""
                };
            }

            string errSummary = LastNonEmptyLine(safeErr);
            if (string.IsNullOrWhiteSpace(errSummary)) errSummary = LastNonEmptyLine(safeOut);
            if (string.IsNullOrWhiteSpace(errSummary)) errSummary = "Kokoro install failed (exit " + exitCode + ")";
            return new KokoroInstallResult
            {
                Ok = false,
                Installed = false,
                Summary = "",
                Error = errSummary
            };
        }

        private static string ExtractLastJsonLineOrObject(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                string cand = lines[i].Trim();
                if (cand.StartsWith("{") && cand.EndsWith("}"))
                {
                    return cand;
                }
            }
            return ExtractJsonObjectString(text);
        }

        private static bool ReadJsonBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                if (v is bool) return (bool)v;
                bool parsed;
                if (bool.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out parsed))
                {
                    return parsed;
                }
            }
            return fallback;
        }

        private string RunDoctorJson(AppSettings settings, Dictionary<string, string> keys)
        {
            var secrets = new List<string>();
            lock (_lock)
            {
                if (_knownSecrets != null) secrets.AddRange(_knownSecrets);
            }
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value)) secrets.Add(kv.Value.Trim());
                }
            }

            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = "-m freefall.cli doctor --json",
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            if (settings != null)
            {
                if (!string.IsNullOrWhiteSpace(settings.Provider))
                {
                    psi.EnvironmentVariables["FREEFALL_PROVIDER"] = settings.Provider.Trim();
                }
                if (!string.IsNullOrWhiteSpace(settings.BrainSttSpec))
                {
                    psi.EnvironmentVariables["FREEFALL_STT"] = settings.BrainSttSpec.Trim();
                }
            }

            var supplied = new List<string>();
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value;
                        supplied.Add(kv.Key);
                    }
                }
            }
            if (supplied.Count > 0)
            {
                psi.EnvironmentVariables["FREEFALL_APP_KEYS"] = string.Join(",", supplied);
            }

            Process p = null;
            try
            {
                p = new Process { StartInfo = psi };
                p.Start();
                Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                Task<string> errTask = p.StandardError.ReadToEndAsync();

                if (!p.WaitForExit(10000))
                {
                    KillProcessTree(p);
                    EmitLog("[doctor] Timed out after 10s");
                    return "{}";
                }

                string stdout = "";
                try { if (outTask.Wait(1500)) stdout = outTask.Result ?? ""; } catch { }
                try { errTask.Wait(500); } catch { }

                string safeOut = RedactSecrets(stdout, secrets).Trim();
                if (string.IsNullOrEmpty(safeOut))
                {
                    return "{}";
                }

                string jsonCandidate = ExtractJsonObjectString(safeOut);
                if (string.IsNullOrEmpty(jsonCandidate))
                {
                    return "{}";
                }
                return jsonCandidate;
            }
            catch (Exception ex)
            {
                EmitLog("[doctor] Failed: " + RedactSecrets(ex.Message, secrets));
                return "{}";
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        private static string ExtractJsonObjectString(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            string trimmed = text.Trim();
            int start = trimmed.IndexOf('{');
            int end = trimmed.LastIndexOf('}');
            if (start < 0 || end <= start) return null;

            string candidate = trimmed.Substring(start, end - start + 1);
            try
            {
                var js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                var parsed = js.Deserialize<Dictionary<string, object>>(candidate);
                if (parsed != null)
                {
                    return candidate;
                }
            }
            catch { }
            return null;
        }

        private SttTestResult RunSttTest(string wavPath, string sttSpec, Dictionary<string, string> keys)
        {
            string cleanWav = (wavPath ?? "").Trim().Trim('"');
            string cleanSpec = string.IsNullOrWhiteSpace(sttSpec) ? "whisper:base.en" : sttSpec.Trim().Replace("\"", "");
            if (string.IsNullOrEmpty(cleanWav) || !File.Exists(cleanWav))
            {
                return new SttTestResult
                {
                    Ok = false,
                    Text = "",
                    ElapsedMs = 0,
                    Model = cleanSpec,
                    Error = "Audio file not found"
                };
            }

            var secrets = new List<string>();
            lock (_lock)
            {
                if (_knownSecrets != null) secrets.AddRange(_knownSecrets);
            }
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value)) secrets.Add(kv.Value.Trim());
                }
            }

            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            string safeWavArg = cleanWav.Replace("\"", "");
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = string.Format("-m freefall.cli stt-test --wav \"{0}\" --stt \"{1}\"", safeWavArg, cleanSpec),
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            var supplied = new List<string>();
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value;
                        supplied.Add(kv.Key);
                    }
                }
            }
            if (supplied.Count > 0)
            {
                psi.EnvironmentVariables["FREEFALL_APP_KEYS"] = string.Join(",", supplied);
            }

            var sw = Stopwatch.StartNew();
            Process p = null;
            try
            {
                EmitLog("[stt-test] Running STT check (" + cleanSpec + ")...");
                p = new Process { StartInfo = psi };
                p.Start();
                Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                Task<string> errTask = p.StandardError.ReadToEndAsync();

                if (!p.WaitForExit(15000))
                {
                    KillProcessTree(p);
                    sw.Stop();
                    EmitLog("[stt-test] Timed out after 15s (" + cleanSpec + ")");
                    return new SttTestResult
                    {
                        Ok = false,
                        Text = "",
                        ElapsedMs = (int)sw.ElapsedMilliseconds,
                        Model = cleanSpec,
                        Error = "Timed out after 15s"
                    };
                }

                sw.Stop();
                string stdout = "";
                string stderr = "";
                try { if (outTask.Wait(1500)) stdout = outTask.Result ?? ""; } catch { }
                try { if (errTask.Wait(1500)) stderr = errTask.Result ?? ""; } catch { }

                string safeOut = RedactSecrets(stdout, secrets);
                string safeErr = RedactSecrets(stderr, secrets);
                int exitCode = p.ExitCode;
                SttTestResult res = ParseSttTestOutput(cleanSpec, exitCode, safeOut, safeErr, (int)sw.ElapsedMilliseconds);
                if (res.Ok)
                {
                    EmitLog("[stt-test] OK (" + (res.Model ?? cleanSpec) + ", " + res.ElapsedMs + " ms)");
                }
                else
                {
                    EmitLog("[stt-test] Failed (" + (res.Model ?? cleanSpec) + "): " + (res.Error ?? "unknown error"));
                }
                return res;
            }
            catch (Exception ex)
            {
                sw.Stop();
                string errMsg = RedactSecrets(ex.Message, secrets);
                EmitLog("[stt-test] Exception: " + errMsg);
                return new SttTestResult
                {
                    Ok = false,
                    Text = "",
                    ElapsedMs = (int)sw.ElapsedMilliseconds,
                    Model = cleanSpec,
                    Error = errMsg
                };
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        public static SttTestResult ParseSttTestOutput(string sttSpec, int exitCode, string safeOut, string safeErr, int elapsedMs)
        {
            string fallbackModel = string.IsNullOrWhiteSpace(sttSpec) ? "whisper:base.en" : sttSpec.Trim();
            string trimmedOut = (safeOut ?? "").Trim();
            string jsonLine = null;
            if (!string.IsNullOrEmpty(trimmedOut))
            {
                string[] lines = trimmedOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = lines.Length - 1; i >= 0; i--)
                {
                    string candidate = lines[i].Trim();
                    if (candidate.StartsWith("{") && candidate.EndsWith("}"))
                    {
                        jsonLine = candidate;
                        break;
                    }
                }
                if (jsonLine == null && trimmedOut.StartsWith("{") && trimmedOut.EndsWith("}"))
                {
                    jsonLine = trimmedOut;
                }
            }

            if (!string.IsNullOrEmpty(jsonLine))
            {
                try
                {
                    var js = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
                    var dict = js.Deserialize<Dictionary<string, object>>(jsonLine);
                    if (dict != null)
                    {
                        bool ok = false;
                        object okObj;
                        if (dict.TryGetValue("ok", out okObj) && okObj is bool)
                        {
                            ok = (bool)okObj;
                        }
                        string text = ReadJsonString(dict, "text") ?? "";
                        string model = ReadJsonString(dict, "model");
                        if (string.IsNullOrWhiteSpace(model)) model = fallbackModel;
                        string error = ReadJsonString(dict, "error") ?? "";
                        int ms = ReadJsonInt(dict, "ms", elapsedMs);
                        if (ms <= 0 && elapsedMs > 0) ms = elapsedMs;

                        if (!ok && string.IsNullOrWhiteSpace(error))
                        {
                            error = LastNonEmptyLine(safeErr);
                            if (string.IsNullOrWhiteSpace(error))
                            {
                                error = exitCode == 0 ? "STT test returned ok=false" : ("STT test failed (exit " + exitCode + ")");
                            }
                        }
                        return new SttTestResult
                        {
                            Ok = ok,
                            Text = text,
                            ElapsedMs = ms,
                            Model = model,
                            Error = ok ? "" : error
                        };
                    }
                }
                catch { }
            }

            string errSummary = LastNonEmptyLine(safeErr);
            if (string.IsNullOrWhiteSpace(errSummary))
            {
                errSummary = LastNonEmptyLine(safeOut);
            }
            if (string.IsNullOrWhiteSpace(errSummary))
            {
                errSummary = exitCode == 0 ? "No JSON response from stt-test" : ("STT test failed (exit " + exitCode + ")");
            }
            return new SttTestResult
            {
                Ok = false,
                Text = "",
                ElapsedMs = elapsedMs,
                Model = fallbackModel,
                Error = errSummary
            };
        }

        private static string ReadJsonString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                return Convert.ToString(v, CultureInfo.InvariantCulture);
            }
            return null;
        }

        private static int ReadJsonInt(Dictionary<string, object> d, string key, int fallback)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(Math.Round(Convert.ToDouble(v, CultureInfo.InvariantCulture))); } catch { }
            }
            return fallback;
        }

        private static string LastNonEmptyLine(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string[] lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            return lines.Length > 0 ? lines[lines.Length - 1].Trim() : "";
        }

        private PingResult RunPingProvider(string providerSpec, Dictionary<string, string> keys)
        {
            string spec = (providerSpec ?? "").Trim();
            if (string.IsNullOrEmpty(spec))
            {
                return new PingResult { Ok = false, Summary = "No provider specified", ElapsedMs = 0 };
            }

            var secrets = new List<string>();
            lock (_lock)
            {
                if (_knownSecrets != null) secrets.AddRange(_knownSecrets);
            }
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value)) secrets.Add(kv.Value.Trim());
                }
            }

            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            string cleanSpec = spec.Replace("\"", "");
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = string.Format("-m freefall.cli doctor --ping --ping-spec \"{0}\"", cleanSpec),
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            psi.EnvironmentVariables["PYTHONUTF8"] = "1";
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            var supplied = new List<string>();
            if (keys != null)
            {
                foreach (var kv in keys)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Value))
                    {
                        psi.EnvironmentVariables[kv.Key] = kv.Value;
                        supplied.Add(kv.Key);
                    }
                }
            }
            if (supplied.Count > 0)
            {
                psi.EnvironmentVariables["FREEFALL_APP_KEYS"] = string.Join(",", supplied);
            }

            var sw = Stopwatch.StartNew();
            Process p = null;
            try
            {
                p = new Process { StartInfo = psi };
                p.Start();
                Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                Task<string> errTask = p.StandardError.ReadToEndAsync();

                if (!p.WaitForExit(15000))
                {
                    KillProcessTree(p);
                    sw.Stop();
                    return new PingResult
                    {
                        Ok = false,
                        Summary = "Timed out after 15s",
                        ElapsedMs = (int)sw.ElapsedMilliseconds
                    };
                }

                sw.Stop();
                string stdout = "";
                string stderr = "";
                try { if (outTask.Wait(1500)) stdout = outTask.Result ?? ""; } catch { }
                try { if (errTask.Wait(1500)) stderr = errTask.Result ?? ""; } catch { }

                string safeOut = RedactSecrets(stdout, secrets);
                string safeErr = RedactSecrets(stderr, secrets);
                int exitCode = p.ExitCode;
                return ParsePingOutput(cleanSpec, exitCode, safeOut, safeErr, (int)sw.ElapsedMilliseconds);
            }
            catch (Exception ex)
            {
                sw.Stop();
                return new PingResult
                {
                    Ok = false,
                    Summary = RedactSecrets(ex.Message, secrets),
                    ElapsedMs = (int)sw.ElapsedMilliseconds
                };
            }
            finally
            {
                if (p != null) { try { p.Dispose(); } catch { } }
            }
        }

        private static PingResult ParsePingOutput(string spec, int exitCode, string safeOut, string safeErr, int elapsedMs)
        {
            string[] lines = (safeOut ?? "").Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            string matchedStatus = null;
            bool inPingSection = false;

            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.StartsWith("Ping", StringComparison.OrdinalIgnoreCase) && trimmed.EndsWith(":"))
                {
                    inPingSection = true;
                    continue;
                }

                int idx = trimmed.IndexOf(spec, StringComparison.OrdinalIgnoreCase);
                if (idx >= 0)
                {
                    string tail = trimmed.Substring(idx + spec.Length).Trim();
                    if (tail.StartsWith(":")) tail = tail.Substring(1).Trim();
                    if (!string.IsNullOrEmpty(tail) &&
                        (tail.StartsWith("ok", StringComparison.OrdinalIgnoreCase) ||
                         tail.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase) ||
                         tail.StartsWith("error", StringComparison.OrdinalIgnoreCase)))
                    {
                        matchedStatus = tail;
                        break;
                    }
                }
                else if (inPingSection &&
                         (trimmed.StartsWith("ok", StringComparison.OrdinalIgnoreCase) ||
                          trimmed.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase)))
                {
                    matchedStatus = trimmed;
                    break;
                }
            }

            if (matchedStatus == null)
            {
                for (int i = 0; i < lines.Length; i++)
                {
                    string trimmed = lines[i].Trim();
                    if (trimmed.StartsWith("ok ", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("ok(", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(trimmed, "ok", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("FAIL", StringComparison.OrdinalIgnoreCase) ||
                        trimmed.StartsWith("error:", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedStatus = trimmed;
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(matchedStatus))
            {
                bool isOk = matchedStatus.StartsWith("ok", StringComparison.OrdinalIgnoreCase) &&
                            (matchedStatus.Length == 2 || !char.IsLetterOrDigit(matchedStatus[2]));
                return new PingResult
                {
                    Ok = isOk && exitCode == 0,
                    Summary = matchedStatus,
                    ElapsedMs = elapsedMs
                };
            }

            string errTrim = (safeErr ?? "").Trim();
            if (!string.IsNullOrEmpty(errTrim))
            {
                string[] errLines = errTrim.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                return new PingResult
                {
                    Ok = false,
                    Summary = errLines[errLines.Length - 1].Trim(),
                    ElapsedMs = elapsedMs
                };
            }

            return new PingResult
            {
                Ok = false,
                Summary = exitCode == 0 ? "No ping response received" : ("Doctor failed (exit " + exitCode + ")"),
                ElapsedMs = elapsedMs
            };
        }

        private static void KillProcessTree(Process p)
        {
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    try
                    {
                        var tk = Process.Start(new ProcessStartInfo
                        {
                            FileName = "taskkill.exe",
                            Arguments = "/PID " + p.Id + " /T /F",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (tk != null)
                        {
                            tk.WaitForExit(2000);
                            tk.Dispose();
                        }
                    }
                    catch { }
                    if (!p.HasExited)
                    {
                        try { p.Kill(); } catch { }
                    }
                    p.WaitForExit(1500);
                }
            }
            catch { }
        }

        public string RunLinkCommand(string args)
        {
            string repoRoot = FindRepoRoot();
            string python = FindPythonExe(repoRoot);
            var psi = new ProcessStartInfo
            {
                FileName = python,
                Arguments = "-m freefall.cli link " + args,
                WorkingDirectory = repoRoot,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    string stdout = p.StandardOutput.ReadToEnd();
                    string stderr = p.StandardError.ReadToEnd();
                    p.WaitForExit(15000);
                    return RedactSecrets((stdout + "\n" + stderr).Trim(), _knownSecrets);
                }
            }
            catch (Exception ex)
            {
                return RedactSecrets("Failed to run Python (" + python + "): " + ex.Message + ". Run Setup Updraft.cmd to install or repair .venv.", _knownSecrets);
            }
        }

        public void Stop()
        {
            Process p;
            lock (_lock)
            {
                p = _proc;
                _proc = null;
                UsingExternalBrain = false;
            }
            if (p == null) return;
            try
            {
                if (!p.HasExited)
                {
                    // .venv\Scripts\python.exe is a launcher wrapper that spawns the real python.exe
                    // (which may spawn codex.exe). Kill the entire tree so no orphan holds the port.
                    try
                    {
                        var tk = Process.Start(new ProcessStartInfo
                        {
                            FileName = "taskkill.exe",
                            Arguments = "/PID " + p.Id + " /T /F",
                            UseShellExecute = false,
                            CreateNoWindow = true
                        });
                        if (tk != null)
                        {
                            tk.WaitForExit(2000);
                            tk.Dispose();
                        }
                    }
                    catch { }
                    if (!p.HasExited)
                    {
                        try { p.Kill(); } catch { }
                    }
                    p.WaitForExit(1500);
                }
            }
            catch { }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }

        private void EmitLog(string line)
        {
            List<string> secrets;
            lock (_lock) { secrets = _knownSecrets; }
            string safe = RedactSecrets(line, secrets);
            var ev = LogLine;
            if (ev != null) ev(safe);
        }

        public void Dispose()
        {
            Stop();
        }
    }
}
