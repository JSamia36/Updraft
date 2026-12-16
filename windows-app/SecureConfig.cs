using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace FreefallWindows
{
    public sealed class AppSettings
    {
        public string Provider = "";
        public string Mode = "auto";
        public string SttMode = "brain"; // "brain" (fast local Whisper base.en / cloud STT) | "local" (Windows SAPI fallback)
        public string BrainSttSpec = "whisper:base.en";
        public string MicDevice = "";
        public bool TtsEnabled = true;
        public bool SoundCuesEnabled = true;
        public bool ShowBuddy = true;
        public bool ShareUserInk = true;
        public bool DriveConsent = false;
        public bool Confirmations = true;
        public int PreferredPort = 8765;
        public int CaptureDisplayId = 0; // -1 = all monitors, 0 = auto (smart), 1..N = specific monitor
        public bool AskMonitorBeforeCapture = false;

        // Upstream parity settings
        public string CaptureMode = "screen"; // "screen" | "app"
        public string PrivateApp = "";
        public string LiveProvider = "";
        public List<string> DisclosureRecipients = new List<string>();
        public bool DisclosureAccepted = false;
        public bool LetModelSeeFreefall = true;
        public bool FollowCursor = true;
        public string Speed = "normal"; // "careful" | "normal" | "fast"
        public int CountdownSec = 5;
        public string PointerTolerance = "standard"; // "sensitive" | "standard" | "assistive"
        public string VoiceEngine = "neural"; // "neural" | "windows" | "openai" | "elevenlabs"
        public string VoiceName = "";
        public int VoiceRate = 1; // -10..10
        public string NeuralVoiceId = NeuralTts.DefaultVoiceId;
        public double BoardDrawSpeed = 1.0; // 0.7 (Slow) | 1.0 (Normal) | 1.45 (Fast)
        public string ElevenLabsVoiceId = "21m00Tcm4TlvDq8ikWAM";
        public string ElevenLabsVoiceName = "Rachel";
        public string ElevenLabsModelId = "eleven_flash_v2_5";
        public string ElevenLabsApiKeyEnc = "";
        [ScriptIgnore]
        public string ElevenLabsApiKey = "";
        [ScriptIgnore]
        public string TtsProvider
        {
            get { return VoiceEngine; }
            set { VoiceEngine = value ?? "neural"; }
        }
        public string BrainUrl = "";
        public bool AutoStartBrain = true;
        public bool Onboarded = false;
        public int? PopoverX;
        public int? PopoverY;
        public string ThemeMode = "dark"; // "dark" | "light" | "system"
        public bool AcrylicBackdrop = true;
        public string PointerLane = ""; // "" | "dexter"
        public bool HandsFreeEnabled = false;
        public int VadSensitivity = 5; // 1..10
        public bool WakeWordOnly = false;
        public string WakeWord = "updraft";
        public bool ShowMiniHud = false;
        public int FollowUpListenSec = 0; // 0 = off, 4 = stay listening 4s after Freefall answers
        public bool AutoCheckUpdates = true;
        public string PttHotkey = "Ctrl+Space"; // "Ctrl+Space" | "Alt+Space" | "Ctrl+Shift+Space" | "Ctrl+Alt+Space" | "F9" | "F10"
    }

    public static class SecureConfig
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };

        public static readonly string[] KnownKeyVars = new[]
        {
            "ANTHROPIC_API_KEY",
            "OPENAI_API_KEY",
            "GEMINI_API_KEY",
            "OPENROUTER_API_KEY"
        };

        public static readonly string[] SupportedPttHotkeys = new[]
        {
            "Ctrl+Space",
            "Alt+Space",
            "Ctrl+Shift+Space",
            "Ctrl+Alt+Space",
            "F9",
            "F10"
        };

        public static string DataDir
        {
            get
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freefall");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static string SettingsPath { get { return Path.Combine(DataDir, "windows-app.json"); } }
        private static string KeysPath { get { return Path.Combine(DataDir, "keys.dpapi"); } }

        public static AppSettings LoadSettings()
        {
            var s = new AppSettings();
            try
            {
                if (File.Exists(SettingsPath))
                {
                    var raw = Json.Deserialize<Dictionary<string, object>>(File.ReadAllText(SettingsPath, Encoding.UTF8));
                    if (raw != null)
                    {
                        s.Provider = ReadString(raw, "Provider", s.Provider);
                        s.Mode = NormalizeMode(ReadString(raw, "Mode", s.Mode));
                        s.SttMode = ReadString(raw, "SttMode", s.SttMode);
                        s.BrainSttSpec = ReadString(raw, "BrainSttSpec", s.BrainSttSpec);
                        s.MicDevice = ReadString(raw, "MicDevice", s.MicDevice);
                        s.TtsEnabled = ReadBool(raw, "TtsEnabled", s.TtsEnabled);
                        s.SoundCuesEnabled = ReadBool(raw, "SoundCuesEnabled", s.SoundCuesEnabled);
                        s.ShowBuddy = ReadBool(raw, "ShowBuddy", s.ShowBuddy);
                        s.ShareUserInk = ReadBool(raw, "ShareUserInk", s.ShareUserInk);
                        s.DriveConsent = ReadBool(raw, "DriveConsent", s.DriveConsent);

                        // Auto-upgrade legacy windows:sapi default to whisper:base.en while keeping explicit saved specs intact.
                        bool upgraded = false;
                        if (string.Equals(s.BrainSttSpec, "windows:sapi", StringComparison.OrdinalIgnoreCase))
                        {
                            if (string.Equals(s.SttMode, "local", StringComparison.OrdinalIgnoreCase))
                            {
                                s.SttMode = "brain";
                            }
                            s.BrainSttSpec = "whisper:base.en";
                            upgraded = true;
                        }
                        else if (string.Equals(s.SttMode, "local", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(s.BrainSttSpec))
                        {
                            s.SttMode = "brain";
                            s.BrainSttSpec = "whisper:base.en";
                            upgraded = true;
                        }

                        s.Confirmations = ReadBool(raw, "Confirmations", s.Confirmations);
                        s.PreferredPort = ReadInt(raw, "PreferredPort", s.PreferredPort);
                        int rawDisplayId = ReadInt(raw, "CaptureDisplayId", s.CaptureDisplayId);
                        s.CaptureDisplayId = rawDisplayId < -1 ? 0 : rawDisplayId;
                        s.AskMonitorBeforeCapture = ReadBool(raw, "AskMonitorBeforeCapture", s.AskMonitorBeforeCapture);

                        s.CaptureMode = ReadString(raw, "CaptureMode", s.CaptureMode);
                        if (s.CaptureMode != "app") s.CaptureMode = "screen";
                        s.PrivateApp = ReadString(raw, "PrivateApp", s.PrivateApp);
                        s.LiveProvider = ReadString(raw, "LiveProvider", s.LiveProvider);
                        s.DisclosureRecipients = ReadStringList(raw, "DisclosureRecipients");
                        s.DisclosureAccepted = ReadBool(raw, "DisclosureAccepted", s.DisclosureRecipients.Count > 0);
                        s.LetModelSeeFreefall = ReadBool(raw, "LetModelSeeFreefall", s.LetModelSeeFreefall);
                        s.FollowCursor = ReadBool(raw, "FollowCursor", s.FollowCursor);
                        s.Speed = ReadString(raw, "Speed", s.Speed);
                        if (s.Speed != "careful" && s.Speed != "fast") s.Speed = "normal";
                        s.CountdownSec = Math.Max(1, Math.Min(10, ReadInt(raw, "CountdownSec", s.CountdownSec)));
                        s.PointerTolerance = ReadString(raw, "PointerTolerance", s.PointerTolerance);
                        if (s.PointerTolerance != "sensitive" && s.PointerTolerance != "assistive") s.PointerTolerance = "standard";
                        string rawVoiceEngine = ReadString(raw, "VoiceEngine", null);
                        if (string.IsNullOrWhiteSpace(rawVoiceEngine))
                        {
                            rawVoiceEngine = ReadString(raw, "TtsProvider", s.VoiceEngine);
                        }
                        s.VoiceEngine = NormalizeVoiceEngine(rawVoiceEngine);
                        s.VoiceName = ReadString(raw, "VoiceName", s.VoiceName);
                        s.VoiceRate = Math.Max(-10, Math.Min(10, ReadInt(raw, "VoiceRate", s.VoiceRate)));
                        s.NeuralVoiceId = NeuralTts.NormalizeVoiceId(ReadString(raw, "NeuralVoiceId", s.NeuralVoiceId));
                        s.BoardDrawSpeed = NormalizeBoardDrawSpeed(ReadDouble(raw, "BoardDrawSpeed", s.BoardDrawSpeed));
                        string elVoiceId = ReadString(raw, "ElevenLabsVoiceId", s.ElevenLabsVoiceId);
                        s.ElevenLabsVoiceId = string.IsNullOrWhiteSpace(elVoiceId) ? "21m00Tcm4TlvDq8ikWAM" : elVoiceId.Trim();
                        string elVoiceName = ReadString(raw, "ElevenLabsVoiceName", s.ElevenLabsVoiceName);
                        s.ElevenLabsVoiceName = string.IsNullOrWhiteSpace(elVoiceName) ? "Rachel" : elVoiceName.Trim();
                        string elModelId = ReadString(raw, "ElevenLabsModelId", s.ElevenLabsModelId);
                        s.ElevenLabsModelId = string.IsNullOrWhiteSpace(elModelId) ? "eleven_flash_v2_5" : elModelId.Trim();
                        s.ElevenLabsApiKeyEnc = ReadString(raw, "ElevenLabsApiKeyEnc", "");
                        s.ElevenLabsApiKey = UnprotectSecret(s.ElevenLabsApiKeyEnc);
                        s.BrainUrl = ReadString(raw, "BrainUrl", s.BrainUrl);
                        s.AutoStartBrain = ReadBool(raw, "AutoStartBrain", s.AutoStartBrain);
                        s.Onboarded = ReadBool(raw, "Onboarded", s.Onboarded);
                        s.PopoverX = ReadNullableInt(raw, "PopoverX");
                        s.PopoverY = ReadNullableInt(raw, "PopoverY");
                        string rawTheme = (ReadString(raw, "ThemeMode", s.ThemeMode) ?? "").Trim().ToLowerInvariant();
                        s.ThemeMode = (rawTheme == "light" || rawTheme == "system") ? rawTheme : "dark";
                        s.AcrylicBackdrop = ReadBool(raw, "AcrylicBackdrop", s.AcrylicBackdrop);
                        string rawPointer = (ReadString(raw, "PointerLane", s.PointerLane) ?? "").Trim();
                        if (string.Equals(rawPointer, "off", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(rawPointer, "none", StringComparison.OrdinalIgnoreCase))
                        {
                            rawPointer = "";
                        }
                        s.PointerLane = rawPointer;
                        s.HandsFreeEnabled = ReadBool(raw, "HandsFreeEnabled", s.HandsFreeEnabled);
                        s.VadSensitivity = Math.Max(1, Math.Min(10, ReadInt(raw, "VadSensitivity", s.VadSensitivity)));
                        s.WakeWordOnly = ReadBool(raw, "WakeWordOnly", s.WakeWordOnly);
                        s.WakeWord = NormalizeWakeWord(ReadString(raw, "WakeWord", s.WakeWord));
                        s.ShowMiniHud = ReadBool(raw, "ShowMiniHud", s.ShowMiniHud);
                        s.FollowUpListenSec = Math.Max(0, Math.Min(30, ReadInt(raw, "FollowUpListenSec", s.FollowUpListenSec)));
                        s.AutoCheckUpdates = ReadBool(raw, "AutoCheckUpdates", s.AutoCheckUpdates);
                        s.PttHotkey = NormalizePttHotkey(ReadString(raw, "PttHotkey", s.PttHotkey));

                        if (upgraded)
                        {
                            try { SaveSettings(s); } catch { }
                        }
                    }
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(s.Provider))
            {
                s.Provider = DetectBestDefaultProvider();
            }
            return s;
        }

        public static void SaveSettings(AppSettings s)
        {
            if (s == null) return;
            var dict = new Dictionary<string, object>
            {
                { "Provider", s.Provider ?? "" },
                { "Mode", NormalizeMode(s.Mode) },
                { "SttMode", s.SttMode ?? "brain" },
                { "BrainSttSpec", string.IsNullOrWhiteSpace(s.BrainSttSpec) ? "whisper:base.en" : s.BrainSttSpec },
                { "MicDevice", s.MicDevice ?? "" },
                { "TtsEnabled", s.TtsEnabled },
                { "SoundCuesEnabled", s.SoundCuesEnabled },
                { "ShowBuddy", s.ShowBuddy },
                { "ShareUserInk", s.ShareUserInk },
                { "DriveConsent", s.DriveConsent },
                { "Confirmations", s.Confirmations },
                { "PreferredPort", s.PreferredPort },
                { "CaptureDisplayId", s.CaptureDisplayId < -1 ? 0 : s.CaptureDisplayId },
                { "AskMonitorBeforeCapture", s.AskMonitorBeforeCapture },
                { "CaptureMode", s.CaptureMode == "app" ? "app" : "screen" },
                { "PrivateApp", s.PrivateApp ?? "" },
                { "LiveProvider", s.LiveProvider ?? "" },
                { "DisclosureRecipients", s.DisclosureRecipients ?? new List<string>() },
                { "DisclosureAccepted", s.DisclosureAccepted },
                { "LetModelSeeFreefall", s.LetModelSeeFreefall },
                { "FollowCursor", s.FollowCursor },
                { "Speed", s.Speed ?? "normal" },
                { "CountdownSec", Math.Max(1, Math.Min(10, s.CountdownSec)) },
                { "PointerTolerance", s.PointerTolerance ?? "standard" },
                { "VoiceEngine", NormalizeVoiceEngine(s.VoiceEngine) },
                { "TtsProvider", NormalizeVoiceEngine(s.VoiceEngine) },
                { "VoiceName", s.VoiceName ?? "" },
                { "VoiceRate", Math.Max(-10, Math.Min(10, s.VoiceRate)) },
                { "NeuralVoiceId", NeuralTts.NormalizeVoiceId(s.NeuralVoiceId) },
                { "BoardDrawSpeed", NormalizeBoardDrawSpeed(s.BoardDrawSpeed) },
                { "ElevenLabsVoiceId", string.IsNullOrWhiteSpace(s.ElevenLabsVoiceId) ? "21m00Tcm4TlvDq8ikWAM" : s.ElevenLabsVoiceId.Trim() },
                { "ElevenLabsVoiceName", string.IsNullOrWhiteSpace(s.ElevenLabsVoiceName) ? "Rachel" : s.ElevenLabsVoiceName.Trim() },
                { "ElevenLabsModelId", string.IsNullOrWhiteSpace(s.ElevenLabsModelId) ? "eleven_flash_v2_5" : s.ElevenLabsModelId.Trim() },
                { "ElevenLabsApiKeyEnc", !string.IsNullOrWhiteSpace(s.ElevenLabsApiKey) ? ProtectSecret(s.ElevenLabsApiKey) : (s.ElevenLabsApiKeyEnc ?? "") },
                { "BrainUrl", s.BrainUrl ?? "" },
                { "AutoStartBrain", s.AutoStartBrain },
                { "Onboarded", s.Onboarded },
                { "PopoverX", s.PopoverX },
                { "PopoverY", s.PopoverY },
                { "ThemeMode", NormalizeThemeMode(s.ThemeMode) },
                { "AcrylicBackdrop", s.AcrylicBackdrop },
                { "PointerLane", NormalizePointerLane(s.PointerLane) },
                { "HandsFreeEnabled", s.HandsFreeEnabled },
                { "VadSensitivity", Math.Max(1, Math.Min(10, s.VadSensitivity)) },
                { "WakeWordOnly", s.WakeWordOnly },
                { "WakeWord", NormalizeWakeWord(s.WakeWord) },
                { "ShowMiniHud", s.ShowMiniHud },
                { "FollowUpListenSec", Math.Max(0, Math.Min(30, s.FollowUpListenSec)) },
                { "AutoCheckUpdates", s.AutoCheckUpdates },
                { "PttHotkey", NormalizePttHotkey(s.PttHotkey) }
            };
            File.WriteAllText(SettingsPath, Json.Serialize(dict), Encoding.UTF8);
        }

        private static string NormalizeMode(string mode)
        {
            string m = (mode ?? "").Trim().ToLowerInvariant();
            if (m == "auto" || m == "guide" || m == "dry-run" || m == "background" || m == "drive")
            {
                return m;
            }
            return "auto";
        }

        private static string NormalizeThemeMode(string themeMode)
        {
            string t = (themeMode ?? "").Trim().ToLowerInvariant();
            if (t == "light" || t == "system") return t;
            return "dark";
        }

        private static string NormalizePointerLane(string pointerLane)
        {
            string p = (pointerLane ?? "").Trim();
            if (string.Equals(p, "off", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p, "none", StringComparison.OrdinalIgnoreCase))
            {
                return "";
            }
            return p;
        }

        private static string NormalizeVoiceEngine(string engine)
        {
            string e = (engine ?? "").Trim().ToLowerInvariant();
            if (e == "neural" || e == "windows" || e == "openai" || e == "elevenlabs") return e;
            return "neural";
        }

        public static double NormalizeBoardDrawSpeed(double speed)
        {
            if (double.IsNaN(speed) || double.IsInfinity(speed) || speed <= 0.0) return 1.0;
            if (speed <= 0.85) return 0.7;
            if (speed >= 1.25) return 1.45;
            return 1.0;
        }

        private static double ReadDouble(Dictionary<string, object> d, string key, double fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
            }
            return fallback;
        }

        private static string NormalizeWakeWord(string wakeWord)
        {
            string w = (wakeWord ?? "").Trim();
            return string.IsNullOrEmpty(w) ? "updraft" : w;
        }

        public static string NormalizePttHotkey(string preset)
        {
            if (string.IsNullOrWhiteSpace(preset)) return "Ctrl+Space";
            string compact = preset.Trim().Replace(" ", "");
            for (int i = 0; i < SupportedPttHotkeys.Length; i++)
            {
                if (string.Equals(compact, SupportedPttHotkeys[i], StringComparison.OrdinalIgnoreCase))
                {
                    return SupportedPttHotkeys[i];
                }
            }
            return "Ctrl+Space";
        }

        private static string ReadString(Dictionary<string, object> d, string key, string fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v is string) return (string)v;
            return fallback;
        }

        private static bool ReadBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v is bool) return (bool)v;
            return fallback;
        }

        private static int ReadInt(Dictionary<string, object> d, string key, int fallback)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { }
            }
            return fallback;
        }

        private static int? ReadNullableInt(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { }
            }
            return null;
        }

        private static List<string> ReadStringList(Dictionary<string, object> d, string key)
        {
            var outList = new List<string>();
            object v;
            if (!d.TryGetValue(key, out v) || v == null) return outList;
            var arr = v as IEnumerable;
            if (arr != null && !(v is string))
            {
                foreach (object item in arr)
                {
                    string s = item as string;
                    if (!string.IsNullOrWhiteSpace(s) && !outList.Contains(s)) outList.Add(s);
                }
            }
            return outList;
        }

        public static Dictionary<string, string> LoadKeys()
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(KeysPath)) return result;
                byte[] encrypted = File.ReadAllBytes(KeysPath);
                byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                string text = Encoding.UTF8.GetString(plain);
                var raw = Json.Deserialize<Dictionary<string, object>>(text);
                if (raw != null)
                {
                    foreach (var kv in raw)
                    {
                        var val = kv.Value as string;
                        if (!string.IsNullOrWhiteSpace(val)) result[kv.Key] = val.Trim();
                    }
                }
            }
            catch { }
            return result;
        }

        public static void SaveKeys(Dictionary<string, string> keys)
        {
            var clean = new Dictionary<string, string>();
            foreach (var kv in keys)
            {
                if (!string.IsNullOrWhiteSpace(kv.Value))
                {
                    clean[kv.Key] = kv.Value.Trim();
                }
            }
            byte[] plain = Encoding.UTF8.GetBytes(Json.Serialize(clean));
            byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(KeysPath, encrypted);
        }

        public static string ProtectSecret(string plainText)
        {
            if (string.IsNullOrWhiteSpace(plainText)) return "";
            try
            {
                byte[] plain = Encoding.UTF8.GetBytes(plainText.Trim());
                byte[] enc = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                return Convert.ToBase64String(enc);
            }
            catch
            {
                return "";
            }
        }

        public static string UnprotectSecret(string base64Cipher)
        {
            if (string.IsNullOrWhiteSpace(base64Cipher)) return "";
            try
            {
                byte[] enc = Convert.FromBase64String(base64Cipher.Trim());
                byte[] plain = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(plain).Trim();
            }
            catch
            {
                return "";
            }
        }

        public static string ResolveElevenLabsApiKey(Dictionary<string, string> keys, AppSettings settings, out bool fromEnv)
        {
            fromEnv = false;
            string val;
            if (keys != null && keys.TryGetValue("ELEVENLABS_API_KEY", out val) && !string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
            if (settings != null)
            {
                if (!string.IsNullOrWhiteSpace(settings.ElevenLabsApiKey))
                {
                    return settings.ElevenLabsApiKey.Trim();
                }
                if (!string.IsNullOrWhiteSpace(settings.ElevenLabsApiKeyEnc))
                {
                    string dec = UnprotectSecret(settings.ElevenLabsApiKeyEnc);
                    if (!string.IsNullOrWhiteSpace(dec)) return dec;
                }
            }
            string envKey = Environment.GetEnvironmentVariable("ELEVENLABS_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                fromEnv = true;
                return envKey.Trim();
            }
            return "";
        }

        public static bool SelfTestDpapi()
        {
            byte[] sample = Encoding.UTF8.GetBytes("freefall-dpapi-roundtrip-check");
            byte[] enc = ProtectedData.Protect(sample, null, DataProtectionScope.CurrentUser);
            byte[] dec = ProtectedData.Unprotect(enc, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(dec) == "freefall-dpapi-roundtrip-check";
        }

        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string AutoStartValueName = "FreefallWindows";

        public static bool IsAutoStartEnabled()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false))
                {
                    if (key == null) return false;
                    string val = key.GetValue(AutoStartValueName) as string;
                    return !string.IsNullOrWhiteSpace(val);
                }
            }
            catch { return false; }
        }

        public static bool SetAutoStart(bool enabled, string exePath)
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true))
                {
                    if (key == null) return false;
                    if (enabled)
                    {
                        string path = (exePath ?? "").Trim().Trim('"');
                        if (string.IsNullOrEmpty(path)) return false;
                        key.SetValue(AutoStartValueName, "\"" + path + "\"", RegistryValueKind.String);
                    }
                    else
                    {
                        if (key.GetValue(AutoStartValueName) != null)
                        {
                            key.DeleteValue(AutoStartValueName, false);
                        }
                    }
                    return true;
                }
            }
            catch { return false; }
        }

        public static bool CreateDesktopShortcut(string exePath, string iconPath = null)
        {
            string target = (exePath ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(target)) return false;
            object shell = null;
            object shortcut = null;
            try
            {
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                if (shellType == null) return false;
                shell = Activator.CreateInstance(shellType);
                if (shell == null) return false;

                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                if (string.IsNullOrEmpty(desktop) || !Directory.Exists(desktop)) return false;
                string lnkPath = Path.Combine(desktop, "Updraft.lnk");

                shortcut = shellType.InvokeMember(
                    "CreateShortcut",
                    BindingFlags.InvokeMethod,
                    null,
                    shell,
                    new object[] { lnkPath }
                );
                if (shortcut == null) return false;

                Type scType = shortcut.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, shortcut, new object[] { target });
                string workDir = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(workDir))
                {
                    scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, shortcut, new object[] { workDir });
                }
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, shortcut, new object[] { "Updraft for Windows - Talk, it clicks or explains on screen" });
                string icon = (iconPath ?? "").Trim().Trim('"');
                if (!string.IsNullOrEmpty(icon) && File.Exists(icon))
                {
                    string iconLoc = icon.IndexOf(',') >= 0 ? icon : (icon + ",0");
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { iconLoc });
                }
                else
                {
                    scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, shortcut, new object[] { target + ",0" });
                }
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, shortcut, null);
                return File.Exists(lnkPath);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (shortcut != null) { try { Marshal.FinalReleaseComObject(shortcut); } catch { } }
                if (shell != null) { try { Marshal.FinalReleaseComObject(shell); } catch { } }
            }
        }

        public static string DetectBestDefaultProvider()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            // Prefer Codex Desktop App (ChatGPT plan, zero API key) when signed in
            if (File.Exists(Path.Combine(home, ".codex", "auth.json")) || File.Exists(Path.Combine(home, ".codex", ".credentials.json")))
            {
                return "chatgpt:";
            }
            string claudeLocal = Path.Combine(home, ".local", "bin", "claude.exe");
            if (File.Exists(claudeLocal)) return "claude-cli:haiku";

            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (File.Exists(Path.Combine(localApp, "Programs", "Ollama", "ollama.exe")))
            {
                return "ollama:gemma4:e4b";
            }
            return "fake:demo";
        }
    }

    /// <summary>
    /// Port of upstream Disclosure.swift: exact recipient resolution (including routed models
    /// like OpenRouter), idle/active/Private/local wording, and per-recipient consent tracking.
    /// </summary>
    public static class DisclosureHelper
    {
        public const string DefaultLiveProvider = "gemini-live:gemini-4-live";
        public const string PrivateModeHint = "Private mode sends only the windows of one app you pick.";

        public static string CompanyForVendor(string vendor)
        {
            if (string.IsNullOrWhiteSpace(vendor)) return null;
            switch (vendor.Trim().ToLowerInvariant())
            {
                case "openrouter": return "OpenRouter";
                case "openai":
                case "openai-realtime":
                case "realtime":
                case "chatgpt":
                case "codex":
                    return "OpenAI";
                case "anthropic":
                case "claude-cli":
                    return "Anthropic";
                case "gemini":
                case "gemini-live":
                case "gemini-computer-use":
                    return "Google";
                case "dashscope":
                case "qwen":
                case "qwen-omni":
                    return "Alibaba Cloud";
                default:
                    return null;
            }
        }

        public static string ModelCompany(string model)
        {
            if (string.IsNullOrWhiteSpace(model)) return null;
            int slash = model.IndexOf('/');
            if (slash <= 0) return null;
            string prefix = model.Substring(0, slash).Trim().ToLowerInvariant();
            switch (prefix)
            {
                case "google": return "Google";
                case "openai": return "OpenAI";
                case "anthropic": return "Anthropic";
                case "meta-llama":
                case "meta": return "Meta";
                case "mistralai":
                case "mistral": return "Mistral";
                case "qwen": return "Alibaba Cloud";
                case "x-ai":
                case "xai": return "xAI";
                case "deepseek": return "DeepSeek";
                case "moonshotai": return "Moonshot AI";
                case "z-ai": return "Zhipu AI";
                case "amazon": return "Amazon";
                case "microsoft": return "Microsoft";
                case "cohere": return "Cohere";
                default: return null;
            }
        }

        public static void SplitProviderSpec(string providerSpec, out string vendor, out string model)
        {
            string s = (providerSpec ?? "").Trim();
            int colon = s.IndexOf(':');
            if (colon < 0)
            {
                vendor = s.ToLowerInvariant();
                model = "";
            }
            else
            {
                vendor = s.Substring(0, colon).Trim().ToLowerInvariant();
                model = s.Substring(colon + 1).Trim();
            }
        }

        public static string PlannerName(string providerSpec)
        {
            string vendor, model;
            SplitProviderSpec(providerSpec, out vendor, out model);
            return PlannerName(vendor, model);
        }

        public static string PlannerName(string vendor, string model)
        {
            string company = CompanyForVendor(vendor);
            if (string.IsNullOrEmpty(company)) return null;
            string routed = ModelCompany(model);
            if (!string.IsNullOrEmpty(routed) && !string.Equals(routed, company, StringComparison.OrdinalIgnoreCase))
            {
                return company + " (" + routed + " model)";
            }
            return company;
        }

        public static bool IsLoopback(string host)
        {
            if (string.IsNullOrWhiteSpace(host)) return false;
            string h = host.Trim().Trim('[', ']').ToLowerInvariant();
            if (h == "localhost" || h == "::1" || h == "0:0:0:0:0:0:0:1") return true;
            string[] parts = h.Split('.');
            if (parts.Length == 4 && parts[0] == "127")
            {
                byte b;
                for (int i = 0; i < 4; i++)
                {
                    if (!byte.TryParse(parts[i], out b)) return false;
                }
                return true;
            }
            return false;
        }

        public static string LocalServer(string baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) return null;
            string raw = baseUrl.Trim();
            Uri uri;
            if (!Uri.TryCreate(raw, UriKind.Absolute, out uri) || string.IsNullOrEmpty(uri.Host))
            {
                return "the Ollama server at " + raw;
            }
            return IsLoopback(uri.Host) ? null : ("the Ollama server at " + uri.Host);
        }

        public static string ResolveOllamaBaseUrl()
        {
            string envUrl = Environment.GetEnvironmentVariable("FREEFALL_OLLAMA_BASE_URL");
            if (!string.IsNullOrWhiteSpace(envUrl)) return envUrl.Trim();
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string cfg = Path.Combine(home, ".config", "freefall", "config.toml");
                if (!File.Exists(cfg)) return null;
                string section = "";
                foreach (string rawLine in File.ReadAllLines(cfg, Encoding.UTF8))
                {
                    int hash = rawLine.IndexOf('#');
                    string line = (hash >= 0 ? rawLine.Substring(0, hash) : rawLine).Trim();
                    if (line.StartsWith("["))
                    {
                        section = line.Trim('[', ']', ' ');
                        continue;
                    }
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().Replace("\"", "");
                    string val = line.Substring(eq + 1).Trim().Trim('"', '\'');
                    if ((section == "base_urls" && key == "ollama") || (string.IsNullOrEmpty(section) && key == "base_urls.ollama"))
                    {
                        return val;
                    }
                }
            }
            catch { }
            return null;
        }

        public static List<string> ResolveRecipients(string providerSpec, string liveProvider, bool liveOn, bool openAiKeySaved, string localBaseUrl = null)
        {
            var outList = new List<string>();
            Action<string> add = delegate(string name)
            {
                if (!string.IsNullOrEmpty(name) && !outList.Contains(name)) outList.Add(name);
            };

            string vendor, model;
            SplitProviderSpec(providerSpec, out vendor, out model);
            add(PlannerName(vendor, model));

            if (vendor == "ollama")
            {
                add(LocalServer(localBaseUrl ?? ResolveOllamaBaseUrl()));
            }

            if (liveOn)
            {
                string lp = string.IsNullOrWhiteSpace(liveProvider) ? DefaultLiveProvider : liveProvider.Trim();
                string lv, lm;
                SplitProviderSpec(lp, out lv, out lm);
                add(CompanyForVendor(lv));
            }

            if (openAiKeySaved)
            {
                add("OpenAI");
            }
            return outList;
        }

        public static List<string> ResolveRecipients(AppSettings settings, Dictionary<string, string> keys, bool includeLive)
        {
            bool hasOpenAi = keys != null && keys.ContainsKey("OPENAI_API_KEY") && !string.IsNullOrWhiteSpace(keys["OPENAI_API_KEY"]);
            string prov = settings != null ? settings.Provider : "";
            string liveProv = settings != null ? settings.LiveProvider : "";
            return ResolveRecipients(prov, liveProv, includeLive, hasOpenAi);
        }

        public static string FormatList(IList<string> names)
        {
            if (names == null || names.Count == 0) return "";
            if (names.Count == 1) return names[0];
            var head = new string[names.Count - 1];
            for (int i = 0; i < names.Count - 1; i++) head[i] = names[i];
            return string.Join(", ", head) + " and " + names[names.Count - 1];
        }

        public static string FirstRunText(IList<string> recipients)
        {
            if (recipients == null || recipients.Count == 0)
            {
                return "Updraft shares screenshots, your voice, and the text of the app you are using on this PC only, while it is running.";
            }
            return "Updraft shares screenshots, your voice, and the text of the app you are using with " + FormatList(recipients) + ", while it is running.";
        }

        public static string NewRecipientsLine(IList<string> newRecipients)
        {
            if (newRecipients == null || newRecipients.Count == 0) return null;
            return "New since you last agreed: " + FormatList(newRecipients) + ".";
        }

        public static string MenuBarTitle(string captureMode, string targetApp, IList<string> recipients, bool active)
        {
            bool isApp = string.Equals(captureMode, "app", StringComparison.OrdinalIgnoreCase);
            string app = string.IsNullOrWhiteSpace(targetApp) ? null : targetApp.Trim();
            if (isApp && app == null) return "Private: no app picked";
            if (recipients == null || recipients.Count == 0) return "Stays on this PC";
            if (!active) return "Shared with " + FormatList(recipients) + " when you ask";
            return (isApp ? app : "Screen") + " \u2192 " + string.Join(", ", recipients);
        }

        public static string IndicatorText(string captureMode, string targetApp, IList<string> recipients, bool active)
        {
            bool isApp = string.Equals(captureMode, "app", StringComparison.OrdinalIgnoreCase);
            bool isLocal = recipients == null || recipients.Count == 0;
            if (!isApp)
            {
                if (isLocal) return "Your screen, voice and app text stay on this PC";
                return active
                    ? "Sending your screen, voice and app text to " + FormatList(recipients)
                    : "Shared with " + FormatList(recipients) + " when you ask: your screen, voice and app text";
            }
            if (string.IsNullOrWhiteSpace(targetApp))
            {
                return "Private mode: pick an app to share in Settings";
            }
            string app = targetApp.Trim();
            if (isLocal) return "Private: only " + app + ", and it stays on this PC";
            return active
                ? "Private: sending only " + app + " to " + FormatList(recipients)
                : "Private: " + app + " only, shared with " + FormatList(recipients) + " when you ask";
        }

        public static List<string> UnacceptedRecipients(AppSettings settings, IList<string> recipients)
        {
            var missing = new List<string>();
            if (recipients == null) return missing;
            var accepted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (settings != null && settings.DisclosureRecipients != null)
            {
                for (int i = 0; i < settings.DisclosureRecipients.Count; i++)
                {
                    accepted.Add(settings.DisclosureRecipients[i]);
                }
            }
            for (int i = 0; i < recipients.Count; i++)
            {
                if (!accepted.Contains(recipients[i]) && !missing.Contains(recipients[i]))
                {
                    missing.Add(recipients[i]);
                }
            }
            return missing;
        }

        public static bool NeedsConsent(AppSettings settings, IList<string> recipients)
        {
            if (settings == null) return true;
            if (!settings.DisclosureAccepted) return true;
            return UnacceptedRecipients(settings, recipients).Count > 0;
        }

        public static void RecordConsent(AppSettings settings, IList<string> recipients)
        {
            if (settings == null) return;
            if (settings.DisclosureRecipients == null) settings.DisclosureRecipients = new List<string>();
            var set = new HashSet<string>(settings.DisclosureRecipients, StringComparer.OrdinalIgnoreCase);
            if (recipients != null)
            {
                for (int i = 0; i < recipients.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(recipients[i])) set.Add(recipients[i]);
                }
            }
            var sorted = new List<string>(set);
            sorted.Sort(StringComparer.OrdinalIgnoreCase);
            settings.DisclosureRecipients = sorted;
            settings.DisclosureAccepted = true;
            try { SecureConfig.SaveSettings(settings); } catch { }
        }
    }

    public sealed class StepClockEntry
    {
        public string CmdId = "";
        public string Line = "";
        public string Text = "";
        public string Status = "done"; // "done" | "active" | "waiting" | "todo" | "failed"
        public bool Ok = true;
        public string Via = "";
        public double? SeeMs;
        public double? SendMs;
        public double? ThinkMs;
        public double? ActMs;
        public double? AppMs;
        public double? CheckMs;
        public double? WaitedMs;

        public double TotalMs
        {
            get
            {
                return (SeeMs ?? 0.0) + (SendMs ?? 0.0) + (ThinkMs ?? 0.0) +
                       (ActMs ?? 0.0) + (AppMs ?? 0.0) + (CheckMs ?? 0.0);
            }
        }

        public static string DescribeLine(string line)
        {
            string s = (line ?? "").Trim();
            if (string.IsNullOrEmpty(s)) return "";
            int sp = s.IndexOf(' ');
            string verb = (sp < 0 ? s : s.Substring(0, sp)).ToLowerInvariant();
            string rest = sp < 0 ? "" : s.Substring(sp + 1).Trim();
            if (verb == "ink")
            {
                int sp2 = rest.IndexOf(' ');
                verb = (sp2 < 0 ? rest : rest.Substring(0, sp2)).ToLowerInvariant();
                rest = sp2 < 0 ? "" : rest.Substring(sp2 + 1).Trim();
            }
            switch (verb)
            {
                case "type":
                    if (rest.StartsWith("#"))
                    {
                        int q = rest.IndexOf('"');
                        string quoted = q >= 0 ? UnquoteSimple(rest.Substring(q)) : rest;
                        return "Typed \"" + quoted + "\"";
                    }
                    return "Typed \"" + UnquoteSimple(rest) + "\"";
                case "click": return "Clicked";
                case "double": return "Double-clicked";
                case "press": return rest.StartsWith("#") ? "Pressed" : ("Pressed " + rest);
                case "focus": return "Focused";
                case "scroll": return "Scrolled";
                case "drag": return "Dragged";
                case "move": return "Moved";
                case "wait": return "Waited " + rest + " ms";
                case "say": return "Said \"" + UnquoteSimple(rest) + "\"";
                case "done":
                    string d = UnquoteSimple(rest);
                    return string.IsNullOrEmpty(d) ? "Done" : d;
                case "inspect": return "Looked closer";
                case "open": return "Opened " + UnquoteSimple(rest);
                case "point":
                    int pq = rest.IndexOf('"');
                    string lbl = pq >= 0 ? UnquoteSimple(rest.Substring(pq)) : "";
                    return string.IsNullOrEmpty(lbl) ? "Pointed" : ("Pointed at \"" + lbl + "\"");
                case "circle": return "Circled";
                case "arrow": return "Drew an arrow";
                case "highlight": return "Highlighted";
                case "clear": return "Cleared the drawings";
                default: return s;
            }
        }

        private static string UnquoteSimple(string s)
        {
            s = (s ?? "").Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
            {
                return s.Substring(1, s.Length - 2);
            }
            return s;
        }
    }

    public sealed class HistoryEntry
    {
        public string Id = "";
        public string RunKey = "";
        public string TaskId = "";
        public string Title = "";
        public string State = "active"; // "active" | "queued" | "done" | "stopped"
        public string Mode = "guide";
        public DateTime StartedUtc = DateTime.UtcNow;
        public DateTime? EndedUtc;
        public List<string> Notes = new List<string>();
        public List<StepClockEntry> Steps = new List<StepClockEntry>();

        public double DurationSec
        {
            get
            {
                DateTime end = EndedUtc ?? DateTime.UtcNow;
                return Math.Max(0.0, (end - StartedUtc).TotalSeconds);
            }
        }

        public bool Landed { get { return State == "done"; } }
    }

    public static class HistoryStore
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private static readonly object FileLock = new object();

        public static string HistoryPath { get { return Path.Combine(SecureConfig.DataDir, "history.json"); } }

        public static string MakeRunKey(string sessionId, string taskId)
        {
            return (sessionId ?? "") + "/" + (taskId ?? "");
        }

        public static List<HistoryEntry> Load()
        {
            var result = new List<HistoryEntry>();
            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(HistoryPath)) return result;
                    string text = File.ReadAllText(HistoryPath, Encoding.UTF8);
                    var arr = Json.DeserializeObject(text) as object[];
                    if (arr == null) return result;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var dict = arr[i] as Dictionary<string, object>;
                        if (dict == null) continue;
                        result.Add(DeserializeEntry(dict));
                    }
                }
                catch { }
            }
            return result;
        }

        public static void Save(IList<HistoryEntry> entries)
        {
            if (entries == null) return;
            lock (FileLock)
            {
                try
                {
                    int limit = Math.Min(200, entries.Count);
                    var list = new List<Dictionary<string, object>>(limit);
                    for (int i = 0; i < limit; i++)
                    {
                        if (entries[i] != null) list.Add(SerializeEntry(entries[i]));
                    }
                    string json = Json.Serialize(list);
                    string tmp = HistoryPath + ".tmp";
                    File.WriteAllText(tmp, json, Encoding.UTF8);
                    if (File.Exists(HistoryPath)) File.Delete(HistoryPath);
                    File.Move(tmp, HistoryPath);
                }
                catch { }
            }
        }

        public static HistoryEntry UpsertTask(List<HistoryEntry> entries, string sessionId, string taskId, string title, string state, string mode, List<string> notes)
        {
            if (entries == null) return null;
            string runKey = MakeRunKey(sessionId, taskId);
            DateTime now = DateTime.UtcNow;
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].RunKey == runKey)
                {
                    var e = entries[i];
                    e.State = state ?? e.State;
                    if (!string.IsNullOrEmpty(title)) e.Title = title;
                    if (notes != null && (notes.Count > 0 || e.Notes == null || e.Notes.Count == 0))
                    {
                        e.Notes = new List<string>(notes);
                    }
                    if ((e.State == "done" || e.State == "stopped") && !e.EndedUtc.HasValue)
                    {
                        e.EndedUtc = now;
                    }
                    return e;
                }
            }
            var created = new HistoryEntry
            {
                Id = Guid.NewGuid().ToString("D"),
                RunKey = runKey,
                TaskId = taskId ?? "",
                Title = title ?? "",
                State = state ?? "active",
                Mode = mode ?? "guide",
                StartedUtc = now,
                EndedUtc = (state == "done" || state == "stopped") ? (DateTime?)now : null,
                Notes = notes != null ? new List<string>(notes) : new List<string>()
            };
            entries.Insert(0, created);
            if (entries.Count > 200) entries.RemoveRange(200, entries.Count - 200);
            return created;
        }

        public static HistoryEntry FindActiveTask(List<HistoryEntry> entries, string sessionId)
        {
            if (entries == null) return null;
            string prefix = MakeRunKey(sessionId, "");
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.State == "active" && e.RunKey != null && e.RunKey.StartsWith(prefix, StringComparison.Ordinal))
                {
                    return e;
                }
            }
            return null;
        }

        public static void RecordStep(List<HistoryEntry> entries, string sessionId, StepClockEntry step)
        {
            if (entries == null || step == null) return;
            var active = FindActiveTask(entries, sessionId);
            if (active == null) return;
            for (int i = 0; i < active.Steps.Count; i++)
            {
                if (active.Steps[i].CmdId == step.CmdId)
                {
                    active.Steps[i] = step;
                    return;
                }
            }
            active.Steps.Add(step);
        }

        public static bool ApplyClock(List<HistoryEntry> entries, string sessionId, string cmdId,
            double? obs, double? net, double? inf, double? disp, double? app, double? fb)
        {
            if (entries == null || string.IsNullOrEmpty(cmdId)) return false;
            string prefix = MakeRunKey(sessionId, "");
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (e.RunKey == null || !e.RunKey.StartsWith(prefix, StringComparison.Ordinal)) continue;
                for (int j = 0; j < e.Steps.Count; j++)
                {
                    if (e.Steps[j].CmdId == cmdId)
                    {
                        var st = e.Steps[j];
                        st.SeeMs = obs;
                        st.SendMs = net;
                        st.ThinkMs = inf;
                        st.ActMs = disp;
                        st.AppMs = app;
                        st.CheckMs = fb;
                        return true;
                    }
                }
            }
            return false;
        }

        private static Dictionary<string, object> SerializeEntry(HistoryEntry e)
        {
            var steps = new List<Dictionary<string, object>>();
            if (e.Steps != null)
            {
                for (int i = 0; i < e.Steps.Count; i++)
                {
                    var s = e.Steps[i];
                    var sd = new Dictionary<string, object>
                    {
                        { "id", s.CmdId ?? "" },
                        { "line", s.Line ?? "" },
                        { "text", s.Text ?? "" },
                        { "status", s.Status ?? "done" },
                        { "ok", s.Ok },
                        { "via", s.Via ?? "" }
                    };
                    if (s.SeeMs.HasValue) sd["see"] = s.SeeMs.Value;
                    if (s.SendMs.HasValue) sd["send"] = s.SendMs.Value;
                    if (s.ThinkMs.HasValue) sd["think"] = s.ThinkMs.Value;
                    if (s.ActMs.HasValue) sd["act"] = s.ActMs.Value;
                    if (s.AppMs.HasValue) sd["app"] = s.AppMs.Value;
                    if (s.CheckMs.HasValue) sd["check"] = s.CheckMs.Value;
                    if (s.WaitedMs.HasValue) sd["waitedMs"] = s.WaitedMs.Value;
                    steps.Add(sd);
                }
            }
            var d = new Dictionary<string, object>
            {
                { "id", e.Id ?? "" },
                { "run", e.RunKey ?? "" },
                { "task_id", e.TaskId ?? "" },
                { "title", e.Title ?? "" },
                { "state", e.State ?? "done" },
                { "mode", e.Mode ?? "guide" },
                { "started", e.StartedUtc.ToString("o", CultureInfo.InvariantCulture) },
                { "notes", e.Notes ?? new List<string>() },
                { "steps", steps }
            };
            if (e.EndedUtc.HasValue) d["ended"] = e.EndedUtc.Value.ToString("o", CultureInfo.InvariantCulture);
            return d;
        }

        private static HistoryEntry DeserializeEntry(Dictionary<string, object> d)
        {
            var e = new HistoryEntry
            {
                Id = GetStr(d, "id"),
                RunKey = GetStr(d, "run"),
                TaskId = GetStr(d, "task_id"),
                Title = GetStr(d, "title"),
                State = GetStr(d, "state", "done"),
                Mode = GetStr(d, "mode", "guide")
            };
            DateTime dt;
            if (DateTime.TryParse(GetStr(d, "started"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
            {
                e.StartedUtc = dt.ToUniversalTime();
            }
            if (DateTime.TryParse(GetStr(d, "ended"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt))
            {
                e.EndedUtc = dt.ToUniversalTime();
            }
            object notesObj;
            if (d.TryGetValue("notes", out notesObj) && notesObj is IEnumerable && !(notesObj is string))
            {
                foreach (object n in (IEnumerable)notesObj)
                {
                    if (n is string) e.Notes.Add((string)n);
                }
            }
            object stepsObj;
            if (d.TryGetValue("steps", out stepsObj) && stepsObj is IEnumerable && !(stepsObj is string))
            {
                foreach (object so in (IEnumerable)stepsObj)
                {
                    var sd = so as Dictionary<string, object>;
                    if (sd == null) continue;
                    e.Steps.Add(new StepClockEntry
                    {
                        CmdId = GetStr(sd, "id"),
                        Line = GetStr(sd, "line"),
                        Text = GetStr(sd, "text"),
                        Status = GetStr(sd, "status", "done"),
                        Ok = GetBool(sd, "ok", true),
                        Via = GetStr(sd, "via"),
                        SeeMs = GetNullableDouble(sd, "see"),
                        SendMs = GetNullableDouble(sd, "send"),
                        ThinkMs = GetNullableDouble(sd, "think"),
                        ActMs = GetNullableDouble(sd, "act"),
                        AppMs = GetNullableDouble(sd, "app"),
                        CheckMs = GetNullableDouble(sd, "check"),
                        WaitedMs = GetNullableDouble(sd, "waitedMs")
                    });
                }
            }
            return e;
        }

        private static string GetStr(Dictionary<string, object> d, string key, string fallback = "")
        {
            object v;
            return (d.TryGetValue(key, out v) && v is string) ? (string)v : fallback;
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool fallback)
        {
            object v;
            return (d.TryGetValue(key, out v) && v is bool) ? (bool)v : fallback;
        }

        private static double? GetNullableDouble(Dictionary<string, object> d, string key)
        {
            object v;
            if (d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToDouble(v, CultureInfo.InvariantCulture); } catch { }
            }
            return null;
        }
    }

    public sealed class VoiceMacro
    {
        public string Trigger = "";
        public string Prompt = "";
        public string Mode = "";
        public string AppFilter = "";
    }

    public static class MacroStore
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
        private static readonly object FileLock = new object();

        public static string MacrosPath { get { return Path.Combine(SecureConfig.DataDir, "macros.json"); } }

        public static List<VoiceMacro> DefaultMacros()
        {
            return new List<VoiceMacro>
            {
                new VoiceMacro
                {
                    Trigger = "clean up timeline",
                    AppFilter = "resolve",
                    Mode = "drive",
                    Prompt = "Look at the DaVinci Resolve timeline, ripple delete any highlighted gap or selected clip, and zoom to fit the timeline"
                },
                new VoiceMacro
                {
                    Trigger = "auto color grade",
                    AppFilter = "resolve",
                    Mode = "drive",
                    Prompt = "Switch to the Color page in DaVinci Resolve, add a clean serial node, and give the image balanced contrast and natural warmth"
                },
                new VoiceMacro
                {
                    Trigger = "explain and find bugs",
                    AppFilter = "",
                    Mode = "guide",
                    Prompt = "Explain what this code does step by step and highlight any bugs or edge cases you spot"
                }
            };
        }

        public static List<VoiceMacro> Load()
        {
            lock (FileLock)
            {
                try
                {
                    if (!File.Exists(MacrosPath))
                    {
                        var defaults = DefaultMacros();
                        SaveInternal(defaults);
                        return defaults;
                    }
                    string text = File.ReadAllText(MacrosPath, Encoding.UTF8);
                    var arr = Json.DeserializeObject(text) as object[];
                    var result = new List<VoiceMacro>();
                    if (arr == null) return result;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        var d = arr[i] as Dictionary<string, object>;
                        if (d == null) continue;
                        string trigger = ReadField(d, "trigger", "Trigger").Trim();
                        string prompt = ReadField(d, "prompt", "Prompt").Trim();
                        string mode = ReadField(d, "mode", "Mode").Trim().ToLowerInvariant();
                        string appFilter = ReadField(d, "app_filter", "AppFilter").Trim();
                        if (string.IsNullOrEmpty(trigger) && string.IsNullOrEmpty(prompt)) continue;
                        result.Add(new VoiceMacro
                        {
                            Trigger = trigger,
                            Prompt = prompt,
                            Mode = mode,
                            AppFilter = appFilter
                        });
                    }
                    return result;
                }
                catch
                {
                    return DefaultMacros();
                }
            }
        }

        public static void Save(IList<VoiceMacro> macros)
        {
            if (macros == null) return;
            lock (FileLock)
            {
                SaveInternal(macros);
            }
        }

        private static void SaveInternal(IList<VoiceMacro> macros)
        {
            try
            {
                var list = new List<Dictionary<string, object>>(macros.Count);
                for (int i = 0; i < macros.Count; i++)
                {
                    var m = macros[i];
                    if (m == null) continue;
                    string trigger = (m.Trigger ?? "").Trim();
                    string prompt = (m.Prompt ?? "").Trim();
                    if (string.IsNullOrEmpty(trigger) && string.IsNullOrEmpty(prompt)) continue;
                    list.Add(new Dictionary<string, object>
                    {
                        { "trigger", trigger },
                        { "prompt", prompt },
                        { "mode", (m.Mode ?? "").Trim().ToLowerInvariant() },
                        { "app_filter", (m.AppFilter ?? "").Trim() }
                    });
                }
                string json = Json.Serialize(list);
                string tmp = MacrosPath + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                if (File.Exists(MacrosPath)) File.Delete(MacrosPath);
                File.Move(tmp, MacrosPath);
            }
            catch { }
        }

        public static VoiceMacro Match(IList<VoiceMacro> macros, string spokenText, string frontmostApp)
        {
            if (macros == null || macros.Count == 0) return null;
            string normSpoken = NormalizePhrase(spokenText);
            if (string.IsNullOrEmpty(normSpoken)) return null;

            VoiceMacro best = null;
            bool bestExact = false;
            bool bestScoped = false;
            int bestLen = -1;

            for (int i = 0; i < macros.Count; i++)
            {
                var m = macros[i];
                if (m == null) continue;
                string normTrigger = NormalizePhrase(m.Trigger);
                if (string.IsNullOrEmpty(normTrigger)) continue;

                bool scoped = !string.IsNullOrWhiteSpace(m.AppFilter);
                if (scoped && !AppFilterMatches(m.AppFilter, frontmostApp))
                {
                    continue;
                }

                bool isExact = string.Equals(normSpoken, normTrigger, StringComparison.Ordinal);
                bool isPrefix = !isExact && normSpoken.StartsWith(normTrigger + " ", StringComparison.Ordinal);
                if (!isExact && !isPrefix) continue;

                bool better = false;
                if (best == null)
                {
                    better = true;
                }
                else if (isExact != bestExact)
                {
                    better = isExact;
                }
                else if (scoped != bestScoped)
                {
                    better = scoped;
                }
                else if (normTrigger.Length > bestLen)
                {
                    better = true;
                }

                if (better)
                {
                    best = m;
                    bestExact = isExact;
                    bestScoped = scoped;
                    bestLen = normTrigger.Length;
                }
            }
            return best;
        }

        private static bool AppFilterMatches(string appFilter, string frontmostApp)
        {
            string app = (frontmostApp ?? "").Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(app)) return false;

            string[] tokens = appFilter.Split(new[] { ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                string tok = tokens[i].Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(tok)) continue;
                if (app.IndexOf(tok, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (app.Length >= 3 && tok.IndexOf(app, StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if ((tok == "davinci" || tok == "davinci resolve") && app.IndexOf("resolve", StringComparison.OrdinalIgnoreCase) >= 0) return true;
                if (tok == "resolve" && app.IndexOf("davinci", StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        private static string NormalizePhrase(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            var sb = new StringBuilder(text.Length);
            bool lastSpace = true;
            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToLowerInvariant(ch));
                    lastSpace = false;
                }
                else if (!lastSpace)
                {
                    sb.Append(' ');
                    lastSpace = true;
                }
            }
            return sb.ToString().Trim();
        }

        private static string ReadField(Dictionary<string, object> d, string key1, string key2)
        {
            object v;
            if (d.TryGetValue(key1, out v) && v is string) return (string)v;
            if (d.TryGetValue(key2, out v) && v is string) return (string)v;
            return "";
        }
    }
}
