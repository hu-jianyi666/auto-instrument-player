using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AutoInstrumentPlayer.Engine
{
    public class ReleaseUpdateInfo
    {
        public string LatestVersion;
        public string TagName;
        public string ReleaseUrl;
        public string DirectExeUrl;
        public string ReleaseNotes;
        public bool HasUpdate;
        public string ErrorMessage;
    }

    public static class UpdateChecker
    {
        public const string CurrentVersion = "2.2.0";
        public const string RepoOwner = "hu-jianyi666";
        public const string RepoName = "auto-instrument-player";
        public const string LatestReleaseApiUrl = "https://api.github.com/repos/hu-jianyi666/auto-instrument-player/releases/latest";
        public const string ReleasesPageUrl = "https://github.com/hu-jianyi666/auto-instrument-player/releases";

        public static void CheckForUpdatesAsync(Action<ReleaseUpdateInfo> callback)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                ReleaseUpdateInfo info = CheckForUpdatesSync();
                if (callback != null)
                {
                    try { callback(info); } catch { }
                }
            });
        }

        public static ReleaseUpdateInfo CheckForUpdatesSync()
        {
            ReleaseUpdateInfo info = new ReleaseUpdateInfo();
            info.LatestVersion = CurrentVersion;
            info.ReleaseUrl = ReleasesPageUrl;

            try
            {
                // Ensure TLS 1.2 is enabled on .NET Framework 4.8 for GitHub API
                ServicePointManager.SecurityProtocol = (SecurityProtocolType)3072 | SecurityProtocolType.Tls12;

                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(LatestReleaseApiUrl);
                req.Method = "GET";
                req.UserAgent = "AutoInstrumentPlayer/" + CurrentVersion;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 7000;
                req.ReadWriteTimeout = 7000;

                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream stream = resp.GetResponseStream())
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8))
                {
                    string json = reader.ReadToEnd();
                    JavaScriptSerializer ser = new JavaScriptSerializer();
                    Dictionary<string, object> root = ser.Deserialize<Dictionary<string, object>>(json);
                    if (root != null)
                    {
                        string tag = GetString(root, "tag_name");
                        string htmlUrl = GetString(root, "html_url");
                        string body = GetString(root, "body");

                        info.TagName = tag;
                        info.LatestVersion = NormalizeVersion(tag);
                        if (!string.IsNullOrEmpty(htmlUrl)) info.ReleaseUrl = htmlUrl;
                        info.ReleaseNotes = body ?? "";

                        object assetsObj;
                        System.Collections.IList assets = null;
                        if (root.TryGetValue("assets", out assetsObj))
                        {
                            assets = assetsObj as System.Collections.IList;
                        }
                        if (assets != null)
                        {
                            for (int i = 0; i < assets.Count; i++)
                            {
                                Dictionary<string, object> asset = assets[i] as Dictionary<string, object>;
                                if (asset == null) continue;
                                string name = GetString(asset, "name");
                                string dlUrl = GetString(asset, "browser_download_url");
                                if (!string.IsNullOrEmpty(name) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dlUrl))
                                {
                                    info.DirectExeUrl = dlUrl;
                                    break;
                                }
                            }
                        }

                        info.HasUpdate = IsNewerVersion(info.LatestVersion, CurrentVersion);
                    }
                }
            }
            catch (Exception ex)
            {
                info.ErrorMessage = ex.Message;
            }

            return info;
        }

        public static string NormalizeVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return "0.0.0";
            string s = tag.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dash = s.IndexOf('-');
            if (dash >= 0) s = s.Substring(0, dash);
            return s;
        }

        public static bool IsNewerVersion(string candidate, string current)
        {
            int[] a = ParseParts(candidate);
            int[] b = ParseParts(current);
            for (int i = 0; i < 3; i++)
            {
                if (a[i] > b[i]) return true;
                if (a[i] < b[i]) return false;
            }
            return false;
        }

        private static int[] ParseParts(string ver)
        {
            int[] parts = new int[] { 0, 0, 0 };
            if (string.IsNullOrWhiteSpace(ver)) return parts;
            string[] tokens = NormalizeVersion(ver).Split('.');
            for (int i = 0; i < Math.Min(3, tokens.Length); i++)
            {
                int val;
                if (int.TryParse(tokens[i], out val)) parts[i] = val;
            }
            return parts;
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict != null && dict.TryGetValue(key, out val) && val != null)
            {
                return val.ToString();
            }
            return "";
        }
    }
}
