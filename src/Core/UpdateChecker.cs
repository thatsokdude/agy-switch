using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using AntigravitySwitcher.Security;

namespace AntigravitySwitcher.Core
{
    public sealed class UpdateCheckResult
    {
        public bool UpdateAvailable { get; set; }
        public string CurrentVersion { get; set; }
        public string LatestVersion { get; set; }
        public string ReleaseUrl { get; set; }
        public string ErrorMessage { get; set; }
    }

    /// <summary>
    /// Lightweight, read-only GitHub Releases update checker for AGY Switch.
    /// Never auto-executes downloaded binaries — opens the verified GitHub Releases page cleanly.
    /// </summary>
    public static class UpdateChecker
    {
        public const string CurrentVersion = "1.1.0";
        public const string RepoOwnerAndName = "thatsokdude/agy-switch";
        private const string LatestReleaseApiUrl = "https://api.github.com/repos/" + RepoOwnerAndName + "/releases/latest";

        public static Task<UpdateCheckResult> CheckLatestAsync(CancellationToken ct)
        {
            return Task.Run(delegate
            {
                UpdateCheckResult res = new UpdateCheckResult
                {
                    CurrentVersion = CurrentVersion,
                    LatestVersion = CurrentVersion,
                    ReleaseUrl = "https://github.com/" + RepoOwnerAndName + "/releases/latest"
                };

                try
                {
                    ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                    HttpWebRequest req = (HttpWebRequest)WebRequest.Create(LatestReleaseApiUrl);
                    req.Method = "GET";
                    req.UserAgent = "AGYSwitch/" + CurrentVersion;
                    req.Accept = "application/vnd.github+json";
                    req.Timeout = 8000;
                    req.ReadWriteTimeout = 8000;

                    using (ct.Register(delegate { try { req.Abort(); } catch { } }))
                    using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                    using (System.IO.StreamReader sr = new System.IO.StreamReader(resp.GetResponseStream()))
                    {
                        string body = sr.ReadToEnd();
                        Dictionary<string, object> json = JsonCodec.DeserializeObject(body);
                        string tag = (JsonCodec.GetString(json, "tag_name") ?? string.Empty).Trim();
                        string htmlUrl = (JsonCodec.GetString(json, "html_url") ?? string.Empty).Trim();
                        string normalized = tag.TrimStart('v', 'V');

                        if (!string.IsNullOrEmpty(normalized))
                        {
                            res.LatestVersion = normalized;
                            res.UpdateAvailable = CompareSemVer(normalized, CurrentVersion) > 0;
                        }
                        if (htmlUrl.StartsWith("https://github.com/" + RepoOwnerAndName + "/", StringComparison.OrdinalIgnoreCase))
                        {
                            res.ReleaseUrl = htmlUrl;
                        }
                    }
                }
                catch (Exception ex)
                {
                    res.ErrorMessage = "Could not check for updates: " + ex.Message;
                }

                return res;
            }, ct);
        }

        public static int CompareSemVer(string a, string b)
        {
            int[] va = ParseSemVer(a);
            int[] vb = ParseSemVer(b);
            for (int i = 0; i < 3; i++)
            {
                if (va[i] != vb[i]) return va[i].CompareTo(vb[i]);
            }
            return 0;
        }

        private static int[] ParseSemVer(string s)
        {
            int[] nums = new int[3];
            if (string.IsNullOrWhiteSpace(s)) return nums;
            string clean = s.Trim().TrimStart('v', 'V');
            int dash = clean.IndexOf('-');
            if (dash > 0) clean = clean.Substring(0, dash);
            string[] parts = clean.Split('.');
            for (int i = 0; i < Math.Min(3, parts.Length); i++)
            {
                int val;
                if (int.TryParse(parts[i], out val)) nums[i] = val;
            }
            return nums;
        }
    }
}
