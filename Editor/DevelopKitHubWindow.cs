using System;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.PackageManager;
using UnityEditor.PackageManager.Requests;
using UnityEngine;
using UnityEngine.UIElements;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace PJDev.DevelopKit.Editors
{
    public class DevelopKitHubWindow : EditorWindow
    {
        private static readonly Vector2 WindowSize = new Vector2(500, 500);

        [SerializeField] private VisualTreeAsset m_VisualTreeAsset = default;

        private VisualElement dimmed;
        private Label dimmedText;

        [MenuItem("PJDev/DevelopKit Hub", priority = -10000)]
        public static void Open()
        {
            var window = GetWindow<DevelopKitHubWindow>();
            window.titleContent = new GUIContent("DevelopKit Hub");
            window.minSize = WindowSize;
            window.maxSize = WindowSize + Vector2.one * 0.1f;
        }

        public async void CreateGUI()
        {
            rootVisualElement.Clear();
            await BuildUIAsync();
        }

        private async Task BuildUIAsync(bool refresh = false)
        {
            VisualElement root = rootVisualElement;
            root.Clear();

            VisualElement uxml = m_VisualTreeAsset.Instantiate();
            dimmed = uxml.Q("Dimmed");
            dimmedText = uxml.Q<Label>("DimmedText");
            root.Add(uxml);
            Button checkUpdates = uxml.Q<Button>("CheckUpdates");
            checkUpdates.tooltip = "Check for new package versions. Server rate limits still apply.";
            checkUpdates.clicked += async () => await BuildUIAsync(refresh: true);
            checkUpdates.SetEnabled(false);

            SetDimmed(true, "로딩 중...");

            try
            {
                PackageCollection installedPackages = await DevelopKitHubUpdateService.GetInstalledPackagesAsync();

                SetDimmed(true, "버전 확인 중...");

                await SetDevelopKitUpdateSectionAsync(installedPackages, uxml.Q("DevelopKit"), refresh);
                await SetPackageSectionAsync(
                    installedPackages,
                    uxml.Q("BasicTemplate"),
                    DevelopKitHubPackages.BasicTemplateName,
                    DevelopKitHubPackages.BasicTemplateUrl,
                    "Basic Template", refresh);
                await SetPackageSectionAsync(
                    installedPackages,
                    uxml.Q("Framework"),
                    DevelopKitHubPackages.FrameworkName,
                    DevelopKitHubPackages.FrameworkUrl,
                    "Framework", refresh);
                string hubVersionStatus = uxml.Q("DevelopKit").tooltip;
                if (!string.IsNullOrEmpty(hubVersionStatus))
                    checkUpdates.tooltip += $"\nDevelopKit: {hubVersionStatus}";
            }
            catch (Exception exception)
            {
                checkUpdates.tooltip = exception.Message;
                Debug.LogWarning($"DevelopKit Hub update check failed: {exception.Message}");
            }
            finally
            {
                SetDimmed(false);
                checkUpdates.SetEnabled(true);
            }
        }

        private void SetDimmed(bool isDimmed, string message = null)
        {
            dimmed.visible = isDimmed;

            if (!string.IsNullOrEmpty(message) && dimmedText != null)
                dimmedText.text = message;
        }

        private async Task SetDevelopKitUpdateSectionAsync(PackageCollection installed, VisualElement section, bool refresh)
        {
            section.style.display = DisplayStyle.None;
            section.tooltip = null;

            PackageInfo packageInfo = installed.FirstOrDefault(p => p.name == DevelopKitHubPackages.DevelopKitName);
            if (packageInfo == null)
                return;

            var check = await DevelopKitHubUpdateService.FetchRemotePackageVersionAsync(DevelopKitHubPackages.DevelopKitUrl, refresh);
            if (check.Error != null)
                section.tooltip = BuildVersionTooltip(packageInfo.version, check);
            if (string.IsNullOrEmpty(check.Version) ||
                DevelopKitHubUpdateService.CompareVersions(check.Version, packageInfo.version) <= 0)
                return;

            Button updateBtn = section.Q<Button>("Btn_Update");
            updateBtn.tooltip = BuildVersionTooltip(packageInfo.version, check);
            updateBtn.clicked += async () =>
            {
                SetDimmed(true, "업데이트 중...");
                try
                {
                    await UpdatePackageAsync(DevelopKitHubPackages.DevelopKitUrl);
                    await BuildUIAsync();
                }
                catch (Exception exception)
                {
                    Debug.LogError(exception.Message);
                    SetDimmed(false);
                }
            };

            section.style.display = DisplayStyle.Flex;
        }

        private async Task SetPackageSectionAsync(
            PackageCollection installed,
            VisualElement section,
            string packageName,
            string packageUrl,
            string displayName,
            bool refresh)
        {
            VisualElement background = section.Q("Background");
            Button btn = background.Q<Button>("Btn_Install");
            Button updateBtn = background.Q<Button>("Btn_Update");
            updateBtn.style.display = DisplayStyle.None;

            PackageInfo packageInfo = installed.FirstOrDefault(p => p.name == packageName);

            if (packageInfo != null)
            {
                btn.text = $"Remove {displayName}";
                SetSectionRemoveable(section);
                btn.clicked += async () =>
                {
                    SetDimmed(true, "제거 중...");
                    try
                    {
                        await RemovePackageAsync(packageName);
                        await BuildUIAsync();
                    }
                    catch (Exception exception)
                    {
                        Debug.LogError(exception.Message);
                        SetDimmed(false);
                    }
                };

                var check = await DevelopKitHubUpdateService.FetchRemotePackageVersionAsync(packageUrl, refresh);
                string latestVersion = check.Version;
                btn.tooltip = BuildVersionTooltip(packageInfo.version, check);
                if (!string.IsNullOrEmpty(latestVersion) &&
                    DevelopKitHubUpdateService.CompareVersions(latestVersion, packageInfo.version) > 0)
                {
                    updateBtn.text = $"Update {displayName}";
                    updateBtn.tooltip = btn.tooltip;
                    updateBtn.style.display = DisplayStyle.Flex;
                    SetSectionUpdatable(section);
                    updateBtn.clicked += async () =>
                    {
                        SetDimmed(true, "업데이트 중...");
                        try
                        {
                            await UpdatePackageAsync(packageUrl);
                            await BuildUIAsync();
                        }
                        catch (Exception exception)
                        {
                            Debug.LogError(exception.Message);
                            SetDimmed(false);
                        }
                    };
                }
            }
            else
            {
                btn.text = $"Install {displayName}";
                SetSectionInstallable(section);
                btn.clicked += async () =>
                {
                    SetDimmed(true, "설치 중...");
                    try
                    {
                        await InstallPackageAsync(packageUrl);
                        await BuildUIAsync();
                    }
                    catch (Exception exception)
                    {
                        Debug.LogError(exception.Message);
                        SetDimmed(false);
                    }
                };
            }
        }

        private static string BuildVersionTooltip(string installed, DevelopKitHubUpdateService.VersionCheck check)
        {
            string version = string.IsNullOrEmpty(check.Version) ? "No remote version known."
                : $"Latest known: {check.Version}.";
            return check.Error == null ? $"Installed: {installed}. {version}"
                : $"Installed: {installed}. {version}\nRemote check failed: {check.Error}";
        }

        private void SetSectionInstallable(VisualElement section)
        {
            section.RemoveFromClassList("removeable");
            section.RemoveFromClassList("updatable");
            section.AddToClassList("installable");
        }

        private void SetSectionRemoveable(VisualElement section)
        {
            section.RemoveFromClassList("installable");
            section.RemoveFromClassList("updatable");
            section.AddToClassList("removeable");
        }

        private void SetSectionUpdatable(VisualElement section)
        {
            section.AddToClassList("updatable");
        }

        private static Task InstallPackageAsync(string url) => AddPackageAsync(url);

        private static Task UpdatePackageAsync(string url) => AddPackageAsync(url);

        private static Task AddPackageAsync(string url)
        {
            var completion = new TaskCompletionSource<bool>();
            AddRequest request = Client.Add(url);

            void Progress()
            {
                if (!request.IsCompleted)
                    return;

                EditorApplication.update -= Progress;

                if (request.Status == StatusCode.Success)
                    completion.TrySetResult(true);
                else
                    completion.TrySetException(new Exception(request.Error.message));
            }

            EditorApplication.update += Progress;
            return completion.Task;
        }

        private static Task RemovePackageAsync(string name)
        {
            var completion = new TaskCompletionSource<bool>();
            RemoveRequest request = Client.Remove(name);

            void Progress()
            {
                if (!request.IsCompleted)
                    return;

                EditorApplication.update -= Progress;

                if (request.Status == StatusCode.Success)
                    completion.TrySetResult(true);
                else
                    completion.TrySetException(new Exception(request.Error.message));
            }

            EditorApplication.update += Progress;
            return completion.Task;
        }
    }
}
