using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using UnityEngine.Networking;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace PJDev.DevelopKit.Editors
{
#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    internal static class DevelopKitHubPackages
    {
        public readonly struct Entry
        {
            public Entry(string name, string url, string displayName)
            {
                Name = name;
                Url = url;
                DisplayName = displayName;
            }

            public string Name { get; }
            public string Url { get; }
            public string DisplayName { get; }
        }

        public const string DevelopKitName = "com.pjdev.developkit";
        public const string DevelopKitUrl = "https://github.com/Parkjung2016/DevelopKit.git";

        public const string BasicTemplateName = "com.pjdev.developkit.basictemplate";
        public const string BasicTemplateUrl = "https://github.com/Parkjung2016/DevelopKit_BasicTemplate.git";

        public const string FrameworkName = "com.pjdev.developkit.framework";
        public const string FrameworkUrl = "https://github.com/Parkjung2016/DevelopKit_Framework.git";

        public static readonly Entry[] Tracked =
        {
            new(DevelopKitName, DevelopKitUrl, "DevelopKit"),
            new(BasicTemplateName, BasicTemplateUrl, "Basic Template"),
            new(FrameworkName, FrameworkUrl, "Framework"),
        };
    }

#if UNITY_6000_5_OR_NEWER
    [Unity.Scripting.LifecycleManagement.AutoStaticsCleanup]
#endif
    internal static partial class DevelopKitHubUpdateService
    {
        internal const int CheckIntervalSeconds = 15 * 60;
        private const int FailureRetrySeconds = 5 * 60;
        private const int ManualRetrySeconds = 10;
        private const string CachePrefix = "PJDev.DevelopKit.Hub.Update.";
        private const string RateLimitKey = CachePrefix + "RetryAfter";
        private static readonly Dictionary<string, Task<VersionCheck>> pendingVersions = new();

        internal readonly struct VersionCheck
        {
            internal readonly string Version;
            internal readonly string Error;

            internal VersionCheck(string version, string error = null)
            {
                Version = version;
                Error = error;
            }
        }

        [Serializable]
        private sealed class PackageManifest
        {
            public string version;
        }

        public static async Task<bool> HasAnyUpdateAvailableAsync()
        {
            PackageCollection installed = await GetInstalledPackagesAsync();

            foreach (DevelopKitHubPackages.Entry entry in DevelopKitHubPackages.Tracked)
            {
                PackageInfo packageInfo = installed.FirstOrDefault(p => p.name == entry.Name);
                if (packageInfo == null)
                    continue;

                if (await IsUpdateAvailableAsync(packageInfo, entry.Url))
                    return true;
            }

            return false;
        }

        public static async Task<bool> IsUpdateAvailableAsync(PackageInfo packageInfo, string packageUrl, bool refresh = false)
        {
            if (string.IsNullOrEmpty(packageInfo?.version))
                return false;

            string latestVersion = (await FetchRemotePackageVersionAsync(packageUrl, refresh)).Version;
            if (string.IsNullOrEmpty(latestVersion))
                return false;

            return CompareVersions(latestVersion, packageInfo.version) > 0;
        }

        public static async Task<PackageCollection> GetInstalledPackagesAsync()
        {
            var completion = new TaskCompletionSource<PackageCollection>();
            ListRequest request = Client.List(true);

            void Progress()
            {
                if (!request.IsCompleted)
                    return;

                EditorApplication.update -= Progress;

                if (request.Status == StatusCode.Success)
                    completion.TrySetResult(request.Result);
                else
                    completion.TrySetException(new Exception(request.Error.message));
            }

            EditorApplication.update += Progress;
            return await completion.Task;
        }

        public static int CompareVersions(string left, string right)
        {
            int[] leftParts = ParseVersion(left);
            int[] rightParts = ParseVersion(right);

            for (int i = 0; i < 3; i++)
            {
                int cmp = leftParts[i].CompareTo(rightParts[i]);
                if (cmp != 0)
                    return cmp;
            }

            return 0;
        }

        internal static async Task<VersionCheck> FetchRemotePackageVersionAsync(string packageUrl, bool refresh = false)
        {
            if (!TryParseGitHubUrl(packageUrl, out string owner, out string repo, out string gitRef, out string packagePath))
                return new VersionCheck(null, "Not a supported GitHub package URL.");

            string packageJsonPath = string.IsNullOrEmpty(packagePath)
                ? "package.json"
                : $"{packagePath.Trim('/')}/package.json";
            string rawUrl = $"https://raw.githubusercontent.com/{owner}/{repo}/{gitRef}/{packageJsonPath}";
            if (pendingVersions.TryGetValue(rawUrl, out Task<VersionCheck> pending))
                return await pending;

            // 같은 공개 패키지의 조회 결과는 에디터를 다시 열거나 프로젝트를 바꿔도 공유합니다.
            string key = CachePrefix + rawUrl;
            string cachedVersion = EditorPrefs.GetString(key + ".Version", null);
            string cachedError = EditorPrefs.GetString(key + ".Error", string.Empty);
            var cached = new VersionCheck(cachedVersion, string.IsNullOrEmpty(cachedError) ? null : cachedError);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long rateLimitUntil = ReadTimestamp(RateLimitKey);
            if (now < rateLimitUntil)
                return new VersionCheck(cachedVersion, $"GitHub rate limit. Try again in {rateLimitUntil - now}s.");

            if (refresh)
            {
                if (now < ReadTimestamp(key + ".ManualRetryAfter"))
                    return cached;
                WriteTimestamp(key + ".ManualRetryAfter", now + ManualRetrySeconds);
            }
            else if (now < ReadTimestamp(key + ".RetryAfter") || now < ReadTimestamp(key + ".NextCheck"))
            {
                return cached;
            }

            WriteTimestamp(key + ".RetryAfter", now + FailureRetrySeconds);
            // 수동 확인에서는 CDN에 남은 이전 manifest도 건너뜁니다.
            string requestUrl = refresh ? $"{rawUrl}?check={now.ToString(CultureInfo.InvariantCulture)}" : rawUrl;
            Task<VersionCheck> fetch = FetchVersionAsync(requestUrl, key, cachedVersion);
            pendingVersions.Add(rawUrl, fetch);
            try
            {
                return await fetch;
            }
            finally
            {
                pendingVersions.Remove(rawUrl);
            }
        }

        private static async Task<VersionCheck> FetchVersionAsync(string rawUrl, string key, string cachedVersion)
        {
            using UnityWebRequest request = UnityWebRequest.Get(rawUrl);
            request.timeout = 15;
            request.SetRequestHeader("User-Agent", "DevelopKit-Hub");

            UnityWebRequestAsyncOperation operation = request.SendWebRequest();
            while (!operation.isDone)
                await Task.Yield();

            if (request.result != UnityWebRequest.Result.Success)
            {
                RecordRateLimit(request);
                string reason = request.responseCode > 0
                    ? $"GitHub returned HTTP {request.responseCode}: {request.error}"
                    : $"Could not reach GitHub: {request.error}";
                return RememberFailure(key, cachedVersion, reason);
            }

            string version;
            try
            {
                string manifest = request.downloadHandler.text?.TrimStart('\uFEFF');
                version = JsonUtility.FromJson<PackageManifest>(manifest)?.version;
            }
            catch (ArgumentException)
            {
                return RememberFailure(key, cachedVersion, "Remote package.json is not valid JSON.");
            }

            if (string.IsNullOrWhiteSpace(version))
                return RememberFailure(key, cachedVersion, "Remote package.json is missing its version.");
            version = version.Trim();
            EditorPrefs.SetString(key + ".Version", version);
            EditorPrefs.DeleteKey(key + ".Error");
            EditorPrefs.DeleteKey(key + ".RetryAfter");
            WriteTimestamp(key + ".NextCheck", DateTimeOffset.UtcNow.ToUnixTimeSeconds() + CheckIntervalSeconds);
            return new VersionCheck(version);
        }

        private static VersionCheck RememberFailure(string key, string cachedVersion, string reason)
        {
            EditorPrefs.SetString(key + ".Error", reason);
            return new VersionCheck(cachedVersion, reason);
        }

        private static void RecordRateLimit(UnityWebRequest request)
        {
            string remaining = request.GetResponseHeader("X-RateLimit-Remaining");
            string retryAfter = request.GetResponseHeader("Retry-After");
            bool limited = request.responseCode == 429 || (request.responseCode == 403 &&
                (remaining == "0" || !string.IsNullOrEmpty(retryAfter) ||
                 request.downloadHandler?.text?.IndexOf("rate limit", StringComparison.OrdinalIgnoreCase) >= 0));
            if (!limited)
                return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long retryAt = now + FailureRetrySeconds;
            if (long.TryParse(retryAfter, out long seconds) && seconds >= 0 && seconds <= long.MaxValue - now)
                retryAt = Math.Max(retryAt, now + seconds);
            else if (DateTimeOffset.TryParse(retryAfter, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
                retryAt = Math.Max(retryAt, date.ToUnixTimeSeconds());

            if (remaining == "0" && long.TryParse(request.GetResponseHeader("X-RateLimit-Reset"), out long reset))
                retryAt = Math.Max(retryAt, reset);

            WriteTimestamp(RateLimitKey, Math.Max(ReadTimestamp(RateLimitKey), retryAt));
        }

        private static long ReadTimestamp(string key) =>
            long.TryParse(EditorPrefs.GetString(key), out long value) ? value : 0;

        private static void WriteTimestamp(string key, long value) =>
            EditorPrefs.SetString(key, value.ToString(CultureInfo.InvariantCulture));

        private static int[] ParseVersion(string version)
        {
            string core = version.Split('-')[0];
            string[] parts = core.Split('.');

            return new[]
            {
                parts.Length > 0 && int.TryParse(parts[0], out int major) ? major : 0,
                parts.Length > 1 && int.TryParse(parts[1], out int minor) ? minor : 0,
                parts.Length > 2 && int.TryParse(parts[2], out int patch) ? patch : 0,
            };
        }

        private static bool TryParseGitHubUrl(
            string packageUrl,
            out string owner,
            out string repo,
            out string gitRef,
            out string packagePath)
        {
            owner = null;
            repo = null;
            gitRef = "HEAD";
            packagePath = null;

            if (string.IsNullOrEmpty(packageUrl))
                return false;

            if (!Uri.TryCreate(packageUrl, UriKind.Absolute, out Uri uri))
                return false;

            if (!uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
                return false;

            string[] parts = uri.AbsolutePath.Trim('/').Split('/');
            if (parts.Length < 2)
                return false;

            owner = parts[0];
            repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase)
                ? parts[1][..^4]
                : parts[1];

            if (!string.IsNullOrEmpty(uri.Fragment))
                gitRef = uri.Fragment.TrimStart('#');

            if (!string.IsNullOrEmpty(uri.Query))
            {
                Match pathMatch = Regex.Match(uri.Query, "[?&]path=([^&]+)");
                if (pathMatch.Success)
                    packagePath = Uri.UnescapeDataString(pathMatch.Groups[1].Value);
            }

            return true;
        }
    }
}
