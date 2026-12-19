#if UNITY_EDITOR && UNITY_ANDROID
using System.IO;
using System.Xml;
using UnityEditor.Android;
using UnityEngine;

/// <summary>
/// Ajoute au manifeste Android les permissions de lecture des vidéos du dossier public Movies :
///  - READ_MEDIA_VIDEO (Android 13+)
///  - READ_EXTERNAL_STORAGE (Android 12 et inférieur)
/// </summary>
public class AndroidManifestPermissions : IPostGenerateGradleAndroidProject
{
    private const string AndroidNs = "http://schemas.android.com/apk/res/android";

    public int callbackOrder => 100;

    public void OnPostGenerateGradleAndroidProject(string unityLibraryPath)
    {
        string manifestPath = Path.Combine(unityLibraryPath, "src", "main", "AndroidManifest.xml");
        if (!File.Exists(manifestPath))
        {
            Debug.LogWarning("[VR Kiosk] AndroidManifest.xml introuvable : " + manifestPath);
            return;
        }

        var doc = new XmlDocument();
        doc.Load(manifestPath);
        XmlElement manifest = doc.DocumentElement;

        AddPermission(doc, manifest, "android.permission.READ_MEDIA_VIDEO", null);
        AddPermission(doc, manifest, "android.permission.READ_EXTERNAL_STORAGE", "32");
        // Accordée par ADB (tools/start-vr-server.sh) : permet de rouvrir ADB par réseau après un redémarrage
        AddPermission(doc, manifest, "android.permission.WRITE_SECURE_SETTINGS", null);

        AddLauncherQuery(doc, manifest);
        AddHomeIntentFilter(doc, manifest);

        doc.Save(manifestPath);
    }

    /// <summary>Autorise l'application à voir les applications du tiroir (Android 11+).</summary>
    private static void AddLauncherQuery(XmlDocument doc, XmlElement manifest)
    {
        if (manifest.SelectSingleNode("queries") != null) return;

        XmlElement queries = doc.CreateElement("queries");
        XmlElement intent = doc.CreateElement("intent");
        XmlElement action = doc.CreateElement("action");
        action.SetAttribute("name", AndroidNs, "android.intent.action.MAIN");
        XmlElement category = doc.CreateElement("category");
        category.SetAttribute("name", AndroidNs, "android.intent.category.LAUNCHER");
        intent.AppendChild(action);
        intent.AppendChild(category);
        queries.AppendChild(intent);
        manifest.AppendChild(queries);
    }

    /// <summary>Déclare l'activité principale comme écran d'accueil possible du téléphone (bouton Home).</summary>
    private static void AddHomeIntentFilter(XmlDocument doc, XmlElement manifest)
    {
        foreach (XmlNode node in manifest.SelectNodes("application/activity"))
        {
            if (!(node is XmlElement activity)) continue;

            bool isLauncher = false, hasHome = false;
            foreach (XmlNode cat in activity.SelectNodes("intent-filter/category"))
            {
                string name = ((XmlElement)cat).GetAttribute("name", AndroidNs);
                if (name == "android.intent.category.LAUNCHER") isLauncher = true;
                if (name == "android.intent.category.HOME") hasHome = true;
            }
            if (!isLauncher || hasHome) continue;

            XmlElement filter = doc.CreateElement("intent-filter");
            XmlElement action = doc.CreateElement("action");
            action.SetAttribute("name", AndroidNs, "android.intent.action.MAIN");
            filter.AppendChild(action);
            foreach (string cat in new[] { "android.intent.category.HOME", "android.intent.category.DEFAULT" })
            {
                XmlElement category = doc.CreateElement("category");
                category.SetAttribute("name", AndroidNs, cat);
                filter.AppendChild(category);
            }
            activity.AppendChild(filter);
            return;
        }
        Debug.LogWarning("[VR Kiosk] Activité principale introuvable : l'application ne pourra pas être l'écran d'accueil.");
    }

    private static void AddPermission(XmlDocument doc, XmlElement manifest, string name, string maxSdk)
    {
        foreach (XmlNode node in manifest.SelectNodes("uses-permission"))
        {
            if (node is XmlElement el && el.GetAttribute("name", AndroidNs) == name) return;
        }

        XmlElement perm = doc.CreateElement("uses-permission");
        perm.SetAttribute("name", AndroidNs, name);
        if (maxSdk != null) perm.SetAttribute("maxSdkVersion", AndroidNs, maxSdk);
        manifest.PrependChild(perm);
    }
}
#endif
