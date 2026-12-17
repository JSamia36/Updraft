using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace FreefallWindows
{
    public sealed class UpdateCheckResult
    {
        public bool Ok;
        public bool UpdateAvailable;
        public string CurrentVersion;
        public string LatestVersion;
        public string ReleaseTitle;
        public string ReleaseNotes;
        public string ReleaseUrl;
        public string DownloadUrl;
        public string AssetName;
        public long AssetSizeBytes;
        public string Error;
    }

    /// <summary>
    /// Zero-dependency GitHub Releases auto-updater for Updraft for Windows (JSamia36/Updraft).
    /// Strictly validates HTTPS GitHub download URLs and hands off installation to a staged copy
    /// of windows-app\update.ps1 so the running binary can exit cleanly before replacement.
    /// </summary>
    public static class AppUpdater
    {
        public const string CurrentVersion = "0.6.1";
        public const string GitHubRepo = "JSamia36/Updraft";
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/JSamia36/Updraft/releases/latest";
        public const string ReleasesPageUrl = "https://github.com/JSamia36/Updraft/releases";

        private const string PreferredAssetName = "Updraft-Windows-Setup.zip";
        private const string TrustedGitHubPathPrefix = "/JSamia36/Updraft/";

        private static readonly HashSet<string> TrustedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "github.com",
            "objects.githubusercontent.com",
            "release-assets.githubusercontent.com"
        };

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };

        public static string NormalizeVersion(string version)
        {
            string s = (version ?? "").Trim();
            if (s.Length > 0 && (s[0] == 'v' || s[0] == 'V'))
            {
                s = s.Substring(1).Trim();
            }
            return s;
        }

        /// <summary>
        /// SemVer comparison stripping leading v/V and handling major.minor.patch + optional prerelease suffixes
        /// (e.g. 1.0.0 &gt; 1.0.0-beta &gt; 0.9.9).
        /// </summary>
        public static int CompareSemVer(string a, string b)
        {
            int[] coreA;
            string preA;
            ParseSemVerParts(a, out coreA, out preA);

            int[] coreB;
            string preB;
            ParseSemVerParts(b, out coreB, out preB);

            for (int i = 0; i < 3; i++)
            {
                if (coreA[i] != coreB[i])
                {
                    return coreA[i] < coreB[i] ? -1 : 1;
                }
            }

            bool hasPreA = !string.IsNullOrEmpty(preA);
            bool hasPreB = !string.IsNullOrEmpty(preB);
            if (!hasPreA && !hasPreB) return 0;
            if (!hasPreA && hasPreB) return 1;  // 1.0.0 > 1.0.0-beta
            if (hasPreA && !hasPreB) return -1; // 1.0.0-beta < 1.0.0

            string[] idsA = preA.Split('.');
            string[] idsB = preB.Split('.');
            int maxLen = Math.Max(idsA.Length, idsB.Length);
            for (int i = 0; i < maxLen; i++)
            {
                if (i >= idsA.Length) return -1;
                if (i >= idsB.Length) return 1;

                string idA = idsA[i];
                string idB = idsB[i];
                long numA;
                long numB;
                bool isNumA = long.TryParse(idA, NumberStyles.None, CultureInfo.InvariantCulture, out numA);
                bool isNumB = long.TryParse(idB, NumberStyles.None, CultureInfo.InvariantCulture, out numB);

                if (isNumA && isNumB)
                {
                    if (numA != numB) return numA < numB ? -1 : 1;
                }
                else if (isNumA && !isNumB)
                {
                    return -1; // Numeric prerelease identifiers have lower precedence than alphanumeric
                }
                else if (!isNumA && isNumB)
                {
                    return 1;
                }
                else
                {
                    int cmp = string.Compare(idA, idB, StringComparison.OrdinalIgnoreCase);
                    if (cmp != 0) return cmp < 0 ? -1 : 1;
                }
            }
            return 0;
        }

        private static void ParseSemVerParts(string raw, out int[] core, out string prerelease)
        {
            core = new[] { 0, 0, 0 };
            prerelease = "";

            string s = NormalizeVersion(raw);
            if (string.IsNullOrEmpty(s)) return;

            int plusIdx = s.IndexOf('+');
            if (plusIdx >= 0)
            {
                s = s.Substring(0, plusIdx);
            }

            string corePart = s;
            int dashIdx = s.IndexOf('-');
            if (dashIdx >= 0)
            {
                corePart = s.Substring(0, dashIdx);
                prerelease = s.Substring(dashIdx + 1).Trim();
            }

            string[] segs = corePart.Split('.');
            for (int i = 0; i < 3 && i < segs.Length; i++)
            {
                int val;
                if (int.TryParse(segs[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out val))
                {
                    core[i] = val;
                }
            }
        }

        /// <summary>
        /// Strictly validates that a download URL uses HTTPS and points to an allowed GitHub release host
        /// (and for github.com, belongs strictly to /JSamia36/Updraft/).
        /// </summary>
        public static bool IsTrustedDownloadUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (trimmed.IndexOf('"') >= 0 || trimmed.IndexOf('\r') >= 0 || trimmed.IndexOf('\n') >= 0)
            {
                return false;
            }

            Uri uri;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out uri)) return false;
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
            if (uri.Port != 443) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

            string host = (uri.Host ?? "").Trim().ToLowerInvariant();
            if (!TrustedHosts.Contains(host)) return false;

            string path = uri.AbsolutePath ?? "";
            if (path.IndexOf("..", StringComparison.Ordinal) >= 0) return false;

            if (string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                if (!path.StartsWith(TrustedGitHubPathPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Parses GitHub Releases API JSON and selects Updraft-Windows-Setup.zip (or the first .zip asset).
        /// </summary>
        public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
        {
            string normCur = NormalizeVersion(string.IsNullOrWhiteSpace(currentVersion) ? CurrentVersion : currentVersion);
            var res = new UpdateCheckResult
            {
                Ok = false,
                UpdateAvailable = false,
                CurrentVersion = normCur,
                LatestVersion = "",
                ReleaseTitle = "",
                ReleaseNotes = "",
                ReleaseUrl = ReleasesPageUrl,
                DownloadUrl = "",
                AssetName = "",
                AssetSizeBytes = 0,
                Error = ""
            };

            if (string.IsNullOrWhiteSpace(json))
            {
                res.Error = "Empty response from GitHub Releases API.";
                return res;
            }

            try
            {
                var root = Json.Deserialize<Dictionary<string, object>>(json);
                if (root == null)
                {
                    res.Error = "Unexpected GitHub Releases JSON payload.";
                    return res;
                }

                string tagName = ReadString(root, "tag_name");
                string relName = ReadString(root, "name");
                string body = ReadString(root, "body");
                string htmlUrl = ReadString(root, "html_url");

                string latestVer = NormalizeVersion(!string.IsNullOrEmpty(tagName) ? tagName : relName);
                if (string.IsNullOrEmpty(latestVer))
                {
                    res.Error = "Release tag_name was missing from GitHub response.";
                    return res;
                }

                res.LatestVersion = latestVer;
                res.ReleaseTitle = string.IsNullOrWhiteSpace(relName) ? ("v" + latestVer) : relName.Trim();
                res.ReleaseNotes = body ?? "";
                if (!string.IsNullOrWhiteSpace(htmlUrl) && IsTrustedDownloadUrl(htmlUrl))
                {
                    res.ReleaseUrl = htmlUrl.Trim();
                }

                // Pick Updraft-Windows-Setup.zip first, otherwise first trusted .zip asset
                string chosenUrl = "";
                string chosenName = "";
                long chosenSize = 0;

                object assetsObj;
                if (root.TryGetValue("assets", out assetsObj) && assetsObj != null)
                {
                    var assets = assetsObj as IEnumerable;
                    if (assets != null && !(assetsObj is string))
                    {
                        foreach (object item in assets)
                        {
                            var asset = item as Dictionary<string, object>;
                            if (asset == null) continue;

                            string aName = ReadString(asset, "name");
                            string aUrl = ReadString(asset, "browser_download_url");
                            long aSize = ReadLong(asset, "size");

                            if (string.IsNullOrWhiteSpace(aName) || string.IsNullOrWhiteSpace(aUrl)) continue;
                            if (!IsTrustedDownloadUrl(aUrl)) continue;

                            if (string.Equals(aName, PreferredAssetName, StringComparison.OrdinalIgnoreCase))
                            {
                                chosenName = aName;
                                chosenUrl = aUrl.Trim();
                                chosenSize = aSize;
                                break;
                            }
                            if (string.IsNullOrEmpty(chosenUrl) && aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            {
                                chosenName = aName;
                                chosenUrl = aUrl.Trim();
                                chosenSize = aSize;
                            }
                        }
                    }
                }

                res.AssetName = chosenName;
                res.DownloadUrl = chosenUrl;
                res.AssetSizeBytes = chosenSize;
                res.Ok = true;
                res.UpdateAvailable = CompareSemVer(res.LatestVersion, res.CurrentVersion) > 0 && IsTrustedDownloadUrl(res.DownloadUrl);
                return res;
            }
            catch (Exception ex)
            {
                res.Ok = false;
                res.Error = "Failed to parse GitHub release metadata: " + ex.Message;
                return res;
            }
        }

        /// <summary>
        /// Checks GitHub Releases API asynchronously without ever throwing on offline/403/rate-limit errors.
        /// </summary>
        public static Task<UpdateCheckResult> CheckForUpdatesAsync(int timeoutMs = 7000)
        {
            int effectiveTimeout = Math.Max(1500, Math.Min(30000, timeoutMs));
            return Task.Run(delegate
            {
                var fallback = new UpdateCheckResult
                {
                    Ok = false,
                    UpdateAvailable = false,
                    CurrentVersion = CurrentVersion,
                    LatestVersion = "",
                    ReleaseTitle = "",
                    ReleaseNotes = "",
                    ReleaseUrl = ReleasesPageUrl,
                    DownloadUrl = "",
                    AssetName = "",
                    AssetSizeBytes = 0,
                    Error = ""
                };

                try
                {
                    try
                    {
                        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    }
                    catch { }

                    var req = (HttpWebRequest)WebRequest.Create(LatestReleaseApiUrl);
                    req.Method = "GET";
                    req.UserAgent = "Updraft-Windows/" + CurrentVersion;
                    req.Accept = "application/vnd.github+json";
                    req.Timeout = effectiveTimeout;
                    req.ReadWriteTimeout = effectiveTimeout;
                    req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;

                    using (var resp = (HttpWebResponse)req.GetResponse())
                    using (var stream = resp.GetResponseStream())
                    {
                        if (stream == null)
                        {
                            fallback.Error = "Empty HTTP stream from GitHub.";
                            return fallback;
                        }
                        using (var reader = new StreamReader(stream, Encoding.UTF8))
                        {
                            string body = reader.ReadToEnd();
                            return ParseReleaseJson(body, CurrentVersion);
                        }
                    }
                }
                catch (WebException wex)
                {
                    var httpResp = wex.Response as HttpWebResponse;
                    if (httpResp != null)
                    {
                        int code = (int)httpResp.StatusCode;
                        if (code == 403 || code == 429)
                        {
                            fallback.Error = "GitHub API rate limit reached. Try again in a few minutes.";
                        }
                        else if (code == 404)
                        {
                            fallback.Error = "No published GitHub releases found yet.";
                        }
                        else
                        {
                            fallback.Error = "GitHub returned HTTP " + code + ".";
                        }
                    }
                    else
                    {
                        fallback.Error = "Could not reach GitHub (offline or timed out).";
                    }
                    return fallback;
                }
                catch (Exception ex)
                {
                    fallback.Error = "Update check failed: " + ex.Message;
                    return fallback;
                }
            });
        }

        public static bool LaunchUpdateInstaller(UpdateCheckResult update, string repoRoot, int currentPid)
        {
            string ignoredError;
            return LaunchUpdateInstaller(update, repoRoot, currentPid, out ignoredError);
        }

        /// <summary>
        /// Copies windows-app\update.ps1 to a unique temp path and launches a visible PowerShell window
        /// to download, verify, stage, apply, and relaunch Updraft cleanly.
        /// </summary>
        public static bool LaunchUpdateInstaller(UpdateCheckResult update, string repoRoot, int currentPid, out string error)
        {
            error = "";
            if (update == null || !IsTrustedDownloadUrl(update.DownloadUrl))
            {
                error = "Update download URL failed HTTPS GitHub trust validation.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(repoRoot) || !Directory.Exists(repoRoot))
            {
                error = "Could not locate Updraft install directory.";
                return false;
            }

            string cleanRoot = Path.GetFullPath(repoRoot).TrimEnd('\\', '/');
            if (cleanRoot.Length == 2 && cleanRoot[1] == ':')
            {
                cleanRoot += "\\";
            }

            string sourceScript = Path.Combine(cleanRoot, "windows-app", "update.ps1");
            if (!File.Exists(sourceScript))
            {
                error = "Updater script not found at " + sourceScript;
                return false;
            }

            try
            {
                string tempScript = Path.Combine(Path.GetTempPath(), "updraft-updater-" + currentPid + ".ps1");
                File.Copy(sourceScript, tempScript, true);

                string safeVersion = SanitizeVersionToken(update.LatestVersion);
                string args = string.Format(
                    CultureInfo.InvariantCulture,
                    "-NoProfile -ExecutionPolicy Bypass -File \"{0}\" -InstallDir \"{1}\" -DownloadUrl \"{2}\" -TargetVersion \"{3}\" -WaitPid {4}",
                    tempScript,
                    cleanRoot,
                    update.DownloadUrl.Trim(),
                    safeVersion,
                    currentPid
                );

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = args,
                    WorkingDirectory = Path.GetTempPath(),
                    UseShellExecute = true,
                    WindowStyle = ProcessWindowStyle.Normal
                };
                Process started = Process.Start(psi);
                if (started == null)
                {
                    error = "Failed to start PowerShell updater process.";
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                error = "Could not launch updater: " + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// Extracts a clean 1-line summary from Markdown GitHub release notes for confirmation UI.
        /// </summary>
        public static string SummarizeReleaseNotes(string notes, int maxLen = 140)
        {
            if (string.IsNullOrWhiteSpace(notes)) return "";
            string[] lines = notes.Replace("\r\n", "\n").Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (string.IsNullOrEmpty(line)) continue;
                line = line.TrimStart('#', '-', '*', '>', ' ');
                line = Regex.Replace(line, @"\s+", " ").Trim();
                if (line.Length < 4) continue;
                if (line.Length > maxLen)
                {
                    return line.Substring(0, Math.Max(10, maxLen - 1)).TrimEnd() + "\u2026";
                }
                return line;
            }
            return "";
        }

        public static string FormatSizeMb(long bytes)
        {
            if (bytes <= 0) return "";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb >= 1.0)
            {
                return mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
            }
            double kb = Math.Max(1.0, bytes / 1024.0);
            return kb.ToString("0", CultureInfo.InvariantCulture) + " KB";
        }

        private static string SanitizeVersionToken(string ver)
        {
            string norm = NormalizeVersion(ver);
            if (string.IsNullOrEmpty(norm)) return "latest";
            string cleaned = Regex.Replace(norm, @"[^A-Za-z0-9._+\-]", "");
            return string.IsNullOrEmpty(cleaned) ? "latest" : cleaned;
        }

        private static string ReadString(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is string)
            {
                return (string)v;
            }
            return "";
        }

        private static long ReadLong(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v != null)
            {
                try { return Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { }
            }
            return 0;
        }

        /// <summary>
        /// Offline self-test verifying CompareSemVer, ParseReleaseJson, and IsTrustedDownloadUrl.
        /// </summary>
        public static bool SelfTest(out string error)
        {
            error = "";

            // 1. SemVer comparison checks
            if (CompareSemVer("1.0.0", "1.0.0-beta") <= 0 ||
                CompareSemVer("1.0.0-beta", "0.9.9") <= 0 ||
                CompareSemVer("0.2.4", "0.2.3") <= 0 ||
                CompareSemVer("0.2.3", "0.2.2") <= 0 ||
                CompareSemVer("0.2.2", "0.2.1") <= 0 ||
                CompareSemVer("0.2.1", "0.2.0") <= 0 ||
                CompareSemVer("v0.2.3", "0.2.3") != 0 ||
                CompareSemVer("V0.3.0", "0.2.3") <= 0 ||
                CompareSemVer("0.2.3", "0.10.0") >= 0 ||
                CompareSemVer("1.0.0-alpha.2", "1.0.0-alpha.10") >= 0 ||
                CompareSemVer("1.0.0-rc.1", "1.0.0-beta.2") <= 0)
            {
                error = "CompareSemVer ordering checks failed";
                return false;
            }

            // 2. Trusted download URL checks (valid + rejected)
            string[] trustedUrls = new[]
            {
                "https://github.com/JSamia36/Updraft/releases/download/v0.3.0/Updraft-Windows-Setup.zip",
                "https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345/Updraft-Windows-Setup.zip",
                "https://release-assets.githubusercontent.com/github-production-release-asset/12345/Updraft-Windows-Setup.zip"
            };
            for (int i = 0; i < trustedUrls.Length; i++)
            {
                if (!IsTrustedDownloadUrl(trustedUrls[i]))
                {
                    error = "IsTrustedDownloadUrl rejected valid URL: " + trustedUrls[i];
                    return false;
                }
            }

            string[] untrustedUrls = new[]
            {
                "",
                null,
                "http://github.com/JSamia36/Updraft/releases/download/v0.3.0/Updraft-Windows-Setup.zip",
                "https://github.com/OtherUser/Updraft/releases/download/v0.3.0/Updraft-Windows-Setup.zip",
                "https://evil.example.com/JSamia36/Updraft/Updraft-Windows-Setup.zip",
                "https://github.com.evil.com/JSamia36/Updraft/releases/download/v0.3.0/Updraft-Windows-Setup.zip",
                "https://github.com/JSamia36/Updraft/../Other/Updraft-Windows-Setup.zip",
                "file:///C:/Windows/System32/cmd.exe"
            };
            for (int i = 0; i < untrustedUrls.Length; i++)
            {
                if (IsTrustedDownloadUrl(untrustedUrls[i]))
                {
                    error = "IsTrustedDownloadUrl accepted untrusted URL: " + (untrustedUrls[i] ?? "<null>");
                    return false;
                }
            }

            // 3. ParseReleaseJson checks (newer + older + malformed)
            const string sampleJson =
                "{\"tag_name\":\"v99.0.0\",\"name\":\"Updraft v99.0.0\",\"body\":\"## What's New\\n- 1-click auto-updater\\n- Faster voice\",\"html_url\":\"https://github.com/JSamia36/Updraft/releases/tag/v99.0.0\"," +
                "\"assets\":[" +
                "{\"name\":\"checksums.txt\",\"size\":256,\"browser_download_url\":\"https://github.com/JSamia36/Updraft/releases/download/v99.0.0/checksums.txt\"}," +
                "{\"name\":\"Updraft-Windows-Setup.zip\",\"size\":1456789,\"browser_download_url\":\"https://github.com/JSamia36/Updraft/releases/download/v99.0.0/Updraft-Windows-Setup.zip\"}" +
                "]}";

            UpdateCheckResult newer = ParseReleaseJson(sampleJson, CurrentVersion);
            if (!newer.Ok || !newer.UpdateAvailable ||
                newer.LatestVersion != "99.0.0" ||
                newer.CurrentVersion != CurrentVersion ||
                newer.AssetName != "Updraft-Windows-Setup.zip" ||
                newer.AssetSizeBytes != 1456789 ||
                newer.DownloadUrl != "https://github.com/JSamia36/Updraft/releases/download/v99.0.0/Updraft-Windows-Setup.zip")
            {
                error = "ParseReleaseJson newer-version check failed: " + newer.Error;
                return false;
            }

            UpdateCheckResult sameOrOlder = ParseReleaseJson(sampleJson, "99.0.0");
            if (!sameOrOlder.Ok || sameOrOlder.UpdateAvailable)
            {
                error = "ParseReleaseJson same-version check failed";
                return false;
            }

            UpdateCheckResult invalid = ParseReleaseJson("{not valid json", "0.2.1");
            if (invalid.Ok || invalid.UpdateAvailable)
            {
                error = "ParseReleaseJson should fail cleanly on malformed JSON";
                return false;
            }

            return true;
        }
    }
}
