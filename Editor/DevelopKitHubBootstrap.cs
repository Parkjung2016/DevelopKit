using System;
using UnityEditor;
using UnityEngine;

namespace PJDev.DevelopKit.Editors
{
    [InitializeOnLoad]
    internal static class DevelopKitHubBootstrap
    {
        private const string CheckedSessionKey = "PJDev.DevelopKit.Hub.StartupCheck";

        static DevelopKitHubBootstrap()
        {
            if (!SessionState.GetBool(CheckedSessionKey, false))
                EditorApplication.delayCall += CheckAndOpenAsync;
        }

        private static async void CheckAndOpenAsync()
        {
            if (SessionState.GetBool(CheckedSessionKey, false))
                return;

            // 스크립트를 다시 컴파일해도 같은 에디터 세션에서는 자동으로 확인하지 않습니다.
            SessionState.SetBool(CheckedSessionKey, true);
            try
            {
                if (await DevelopKitHubUpdateService.HasAnyUpdateAvailableAsync() &&
                    !EditorWindow.HasOpenInstances<DevelopKitHubWindow>())
                    DevelopKitHubWindow.Open();
            }
            catch (Exception exception)
            {
                Debug.LogWarning($"DevelopKit Hub update check failed: {exception.Message}");
            }
        }
    }
}
