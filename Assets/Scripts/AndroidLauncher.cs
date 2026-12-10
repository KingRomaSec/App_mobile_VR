using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>Une application installée sur le téléphone.</summary>
[Serializable]
public class AppEntry
{
    public string name;
    public string pkg;
    public string activity;

    public string Key => pkg + "/" + activity;
}

[Serializable]
internal class AppEntryList
{
    public AppEntry[] items;
}

/// <summary>
/// Écran d'accueil VR : applications installées, icônes, lancement (via LauncherBridge.java).
/// Dans l'éditeur : quelques applications fictives pour tester l'interface.
/// </summary>
public static class AndroidLauncher
{
    public static List<AppEntry> LoadApps()
    {
        var list = new List<AppEntry>();
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var bridge = new AndroidJavaClass("com.vrkiosk.LauncherBridge"))
            using (var activity = GetActivity())
            {
                var parsed = JsonUtility.FromJson<AppEntryList>(bridge.CallStatic<string>("queryApps", activity));
                if (parsed?.items != null) list.AddRange(parsed.items);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Accueil] Liste des applications impossible : " + ex.Message);
        }
#else
        for (int i = 1; i <= 40; i++) list.Add(new AppEntry { name = "Application " + i, pkg = "demo.app" + i, activity = "Main" });
#endif
        return list;
    }

    /// <summary>Demande l'icône d'une application. Réponse : UnitySendMessage(go, method, "clé|chemin_png").</summary>
    public static void RequestIcon(AppEntry app, string gameObjectName, string method)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            string outPath = Path.Combine(Application.temporaryCachePath, "icons", Hash128.Compute(app.Key) + ".png");
            using (var bridge = new AndroidJavaClass("com.vrkiosk.LauncherBridge"))
            using (var activity = GetActivity())
            {
                bridge.CallStatic("requestIcon", activity, app.pkg, app.activity, outPath, gameObjectName, method);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Accueil] Icône impossible : " + ex.Message);
        }
#endif
    }

    public static bool Launch(AppEntry app)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var bridge = new AndroidJavaClass("com.vrkiosk.LauncherBridge"))
            using (var activity = GetActivity())
            {
                return bridge.CallStatic<bool>("launchApp", activity, app.pkg, app.activity);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Accueil] Lancement impossible : " + ex.Message);
            return false;
        }
#else
        Debug.Log("[Accueil] Lancement (éditeur) : " + app.Key);
        return true;
#endif
    }

    public static bool IsDefaultHome() => CallBool("isDefaultHome");

    /// <summary>true une seule fois après chaque appui sur le bouton Home du téléphone.</summary>
    public static bool ConsumeHomeIntent() => CallBool("consumeHomeIntent");

    public static void OpenHomeSettings()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var bridge = new AndroidJavaClass("com.vrkiosk.LauncherBridge"))
            using (var activity = GetActivity())
            {
                bridge.CallStatic("openHomeSettings", activity);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Accueil] " + ex.Message);
        }
#endif
    }

    private static bool CallBool(string method)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var bridge = new AndroidJavaClass("com.vrkiosk.LauncherBridge"))
            using (var activity = GetActivity())
            {
                return bridge.CallStatic<bool>(method, activity);
            }
        }
        catch (Exception)
        {
            return false;
        }
#else
        return false;
#endif
    }

#if UNITY_ANDROID && !UNITY_EDITOR
    private static AndroidJavaObject GetActivity()
    {
        using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
        {
            return unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
        }
    }
#endif
}
