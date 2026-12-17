using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

namespace UpdraftInstaller
{
    internal static class Program
    {
        private const string PayloadResourceName = "UpdraftPayload.zip";

        [STAThread]
        private static int Main(string[] args)
        {
            bool selfTest = false;
            bool silent = false;
            bool noLaunch = false;
            string targetDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Updraft");

            if (args != null)
            {
                for (int i = 0; i < args.Length; i++)
                {
                    string a = (args[i] ?? "").Trim();
                    if (string.Equals(a, "--self-test", StringComparison.OrdinalIgnoreCase)) selfTest = true;
                    else if (string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase)) silent = true;
                    else if (string.Equals(a, "--no-launch", StringComparison.OrdinalIgnoreCase)) noLaunch = true;
                    else if (string.Equals(a, "--dir", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        targetDir = args[++i];
                    }
                }
            }

            if (selfTest)
            {
                return RunSelfTest();
            }

            if (silent)
            {
                try
                {
                    ExtractEmbeddedPayload(targetDir, null);
                    int rc = RunSetupScript(targetDir, createShortcuts: false, launch: !noLaunch, onLog: null);
                    return rc;
                }
                catch
                {
                    return 2;
                }
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            using (var form = new InstallerForm(targetDir))
            {
                Application.Run(form);
            }
            return 0;
        }

        private static int RunSelfTest()
        {
            try
            {
                Assembly asm = Assembly.GetExecutingAssembly();
                using (Stream s = asm.GetManifestResourceStream(PayloadResourceName))
                {
                    if (s == null || s.Length < 100000) return 11;
                    using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                    {
                        bool hasExe = false;
                        bool hasSetup = false;
                        for (int i = 0; i < zip.Entries.Count; i++)
                        {
                            string name = (zip.Entries[i].FullName ?? "").Replace('\\', '/');
                            if (name.EndsWith("windows-app/FreefallWindows.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
                            if (name.EndsWith("windows-app/setup.ps1", StringComparison.OrdinalIgnoreCase)) hasSetup = true;
                        }
                        if (!hasExe || !hasSetup) return 12;
                    }
                }
                return 0;
            }
            catch
            {
                return 13;
            }
        }

        internal static void StopRunningUpdraft()
        {
            try
            {
                var procs = Process.GetProcessesByName("FreefallWindows");
                for (int i = 0; i < procs.Length; i++)
                {
                    try { procs[i].Kill(); } catch { }
                    try { procs[i].WaitForExit(2000); } catch { }
                }
            }
            catch { }
        }

        internal static void ExtractEmbeddedPayload(string installDir, Action<int, string> onProgress)
        {
            StopRunningUpdraft();
            Directory.CreateDirectory(installDir);
            string fullRoot = Path.GetFullPath(installDir);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
            {
                fullRoot += Path.DirectorySeparatorChar;
            }

            Assembly asm = Assembly.GetExecutingAssembly();
            using (Stream s = asm.GetManifestResourceStream(PayloadResourceName))
            {
                if (s == null)
                {
                    throw new InvalidOperationException("Embedded Updraft payload missing from installer.");
                }
                using (var zip = new ZipArchive(s, ZipArchiveMode.Read))
                {
                    int total = Math.Max(1, zip.Entries.Count);
                    for (int i = 0; i < zip.Entries.Count; i++)
                    {
                        ZipArchiveEntry entry = zip.Entries[i];
                        string rel = (entry.FullName ?? "").Replace('/', Path.DirectorySeparatorChar);
                        if (string.IsNullOrEmpty(rel)) continue;
                        string dest = Path.GetFullPath(Path.Combine(installDir, rel));
                        if (!dest.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidOperationException("Blocked unsafe path in installer archive.");
                        }
                        if (rel.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal))
                        {
                            Directory.CreateDirectory(dest);
                            continue;
                        }
                        string parent = Path.GetDirectoryName(dest);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        entry.ExtractToFile(dest, true);
                        if (onProgress != null && (i % 10 == 0 || i == zip.Entries.Count - 1))
                        {
                            int pct = (int)((i + 1) * 45.0 / total);
                            onProgress(pct, "Extracting " + entry.Name + "...");
                        }
                    }
                }
            }
        }

        internal static int RunSetupScript(string installDir, bool createShortcuts, bool launch, Action<string> onLog)
        {
            string setupPs1 = Path.Combine(installDir, "windows-app", "setup.ps1");
            if (!File.Exists(setupPs1))
            {
                throw new FileNotFoundException("setup.ps1 not found after extraction.", setupPs1);
            }
            string args = "-NoProfile -ExecutionPolicy Bypass -File \"" + setupPs1 + "\" -NoLaunch";
            if (!createShortcuts)
            {
                args += " -SkipShortcuts";
            }

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = args,
                WorkingDirectory = installDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using (var proc = new Process { StartInfo = psi })
            {
                proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data) && onLog != null) onLog(e.Data);
                };
                proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (!string.IsNullOrEmpty(e.Data) && onLog != null) onLog(e.Data);
                };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                proc.WaitForExit();
                int rc = proc.ExitCode;
                if (rc == 0 && launch)
                {
                    string exe = Path.Combine(installDir, "windows-app", "FreefallWindows.exe");
                    if (File.Exists(exe))
                    {
                        Process.Start(new ProcessStartInfo(exe)
                        {
                            WorkingDirectory = installDir,
                            UseShellExecute = true
                        });
                    }
                }
                return rc;
            }
        }

        internal static void SetStartWithWindows(string installDir, bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (enabled)
                    {
                        string exe = Path.Combine(installDir, "windows-app", "FreefallWindows.exe");
                        key.SetValue("Updraft", "\"" + exe + "\"");
                    }
                    else
                    {
                        key.DeleteValue("Updraft", false);
                    }
                }
            }
            catch { }
        }
    }

    internal sealed class InstallerForm : Form
    {
        private readonly TextBox _dirBox;
        private readonly CheckBox _shortcutChk;
        private readonly CheckBox _startupChk;
        private readonly CheckBox _launchChk;
        private readonly ProgressBar _progress;
        private readonly Label _statusLbl;
        private readonly TextBox _logBox;
        private readonly Button _installBtn;
        private readonly Button _browseBtn;
        private bool _installing;

        public InstallerForm(string defaultDir)
        {
            Text = "Updraft for Windows \u2014 Setup";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Size = new Size(540, 415);
            BackColor = Color.FromArgb(16, 20, 28);
            ForeColor = Color.FromArgb(234, 240, 248);
            Font = new Font("Segoe UI", 9.5f);

            var title = new Label
            {
                Text = "Install Updraft for Windows",
                Font = new Font("Segoe UI Semibold", 15f),
                ForeColor = Color.FromArgb(94, 212, 255),
                Bounds = new Rectangle(22, 18, 480, 30)
            };
            var sub = new Label
            {
                Text = "Extracts Updraft, installs Python & local voice dependencies automatically, and sets up shortcuts.",
                Font = new Font("Segoe UI", 9f),
                ForeColor = Color.FromArgb(165, 178, 196),
                Bounds = new Rectangle(22, 50, 480, 34)
            };
            var dirLbl = new Label
            {
                Text = "Install folder:",
                ForeColor = Color.FromArgb(206, 216, 230),
                Bounds = new Rectangle(22, 92, 120, 20)
            };
            _dirBox = new TextBox
            {
                Text = defaultDir,
                BackColor = Color.FromArgb(24, 30, 42),
                ForeColor = Color.White,
                BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle(22, 114, 396, 24)
            };
            _browseBtn = new Button
            {
                Text = "Browse...",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(36, 44, 58),
                ForeColor = Color.White,
                Bounds = new Rectangle(424, 113, 82, 26),
                Cursor = Cursors.Hand
            };
            _browseBtn.FlatAppearance.BorderColor = Color.FromArgb(72, 84, 102);
            _browseBtn.Click += delegate
            {
                using (var fbd = new FolderBrowserDialog { SelectedPath = _dirBox.Text })
                {
                    if (fbd.ShowDialog(this) == DialogResult.OK && !string.IsNullOrWhiteSpace(fbd.SelectedPath))
                    {
                        _dirBox.Text = fbd.SelectedPath;
                    }
                }
            };

            _shortcutChk = new CheckBox
            {
                Text = "Create Desktop && Start Menu shortcuts",
                Checked = true,
                ForeColor = Color.FromArgb(220, 228, 240),
                Bounds = new Rectangle(24, 148, 260, 22)
            };
            _startupChk = new CheckBox
            {
                Text = "Start with Windows",
                Checked = false,
                ForeColor = Color.FromArgb(220, 228, 240),
                Bounds = new Rectangle(300, 148, 190, 22)
            };
            _launchChk = new CheckBox
            {
                Text = "Launch Updraft after setup finishes",
                Checked = true,
                ForeColor = Color.FromArgb(220, 228, 240),
                Bounds = new Rectangle(24, 174, 280, 22)
            };

            _statusLbl = new Label
            {
                Text = "Ready to install.",
                ForeColor = Color.FromArgb(165, 178, 196),
                Bounds = new Rectangle(22, 206, 484, 20)
            };
            _progress = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Bounds = new Rectangle(22, 228, 484, 16)
            };
            _logBox = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Vertical,
                BackColor = Color.FromArgb(11, 14, 20),
                ForeColor = Color.FromArgb(182, 196, 214),
                Font = new Font("Consolas", 8.2f),
                BorderStyle = BorderStyle.FixedSingle,
                Bounds = new Rectangle(22, 252, 484, 72)
            };

            _installBtn = new Button
            {
                Text = "Install Updraft",
                FlatStyle = FlatStyle.Flat,
                BackColor = Color.FromArgb(30, 136, 229),
                ForeColor = Color.White,
                Font = new Font("Segoe UI Semibold", 9.8f),
                Bounds = new Rectangle(368, 334, 138, 34),
                Cursor = Cursors.Hand
            };
            _installBtn.FlatAppearance.BorderColor = Color.FromArgb(72, 170, 255);
            _installBtn.Click += async delegate { await BeginInstallAsync(); };

            Controls.Add(title);
            Controls.Add(sub);
            Controls.Add(dirLbl);
            Controls.Add(_dirBox);
            Controls.Add(_browseBtn);
            Controls.Add(_shortcutChk);
            Controls.Add(_startupChk);
            Controls.Add(_launchChk);
            Controls.Add(_statusLbl);
            Controls.Add(_progress);
            Controls.Add(_logBox);
            Controls.Add(_installBtn);
            AcceptButton = _installBtn;
        }

        private void Ui(Action a)
        {
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(a); } catch { }
            }
            else
            {
                a();
            }
        }

        private async Task BeginInstallAsync()
        {
            if (_installing) return;
            string dir = (_dirBox.Text ?? "").Trim();
            if (string.IsNullOrEmpty(dir))
            {
                MessageBox.Show(this, "Please choose an install folder.", "Updraft Setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _installing = true;
            _installBtn.Enabled = false;
            _browseBtn.Enabled = false;
            _dirBox.Enabled = false;
            bool shortcuts = _shortcutChk.Checked;
            bool startup = _startupChk.Checked;
            bool launch = _launchChk.Checked;

            try
            {
                int rc = await Task.Run(() =>
                {
                    Program.ExtractEmbeddedPayload(dir, (pct, msg) =>
                    {
                        Ui(() =>
                        {
                            _progress.Value = Math.Max(0, Math.Min(100, pct));
                            _statusLbl.Text = msg;
                        });
                    });
                    Ui(() =>
                    {
                        _progress.Value = 50;
                        _statusLbl.Text = "Setting up Python & local voice runtime (1\u20132 min on first run)...";
                    });
                    int setupRc = Program.RunSetupScript(dir, shortcuts, launch: false, onLog: line =>
                    {
                        Ui(() =>
                        {
                            if (_logBox.TextLength > 16000) _logBox.Clear();
                            _logBox.AppendText(line + Environment.NewLine);
                            if (_progress.Value < 92) _progress.Value += 1;
                        });
                    });
                    if (setupRc == 0)
                    {
                        Program.SetStartWithWindows(dir, startup);
                    }
                    return setupRc;
                });

                if (rc == 0)
                {
                    _progress.Value = 100;
                    _statusLbl.Text = "Updraft installed successfully!";
                    if (launch)
                    {
                        string exe = Path.Combine(dir, "windows-app", "FreefallWindows.exe");
                        if (File.Exists(exe))
                        {
                            Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = dir, UseShellExecute = true });
                        }
                    }
                    Close();
                }
                else
                {
                    _statusLbl.Text = "Setup finished with exit code " + rc + ". Check log above.";
                    _installBtn.Enabled = true;
                    _browseBtn.Enabled = true;
                    _dirBox.Enabled = true;
                    _installing = false;
                }
            }
            catch (Exception ex)
            {
                _statusLbl.Text = "Install error: " + ex.Message;
                _logBox.AppendText(ex.ToString() + Environment.NewLine);
                _installBtn.Enabled = true;
                _browseBtn.Enabled = true;
                _dirBox.Enabled = true;
                _installing = false;
            }
        }
    }
}
