using System;
using System.IO;
using Unity.Collections;
using UnityEngine;

/// <summary>
/// Affichage des autres applications dans le casque : image de l'écran virtuel Android
/// (service VRServer lancé par ADB, voir tools/start-vr-server.sh) et envoi des touchers.
/// </summary>
public static class AppStream
{
    public const int Dpi = 240;

#if UNITY_ANDROID && !UNITY_EDITOR
    private static AndroidJavaClass _bridge;
    private static AndroidJavaClass Bridge => _bridge ?? (_bridge = new AndroidJavaClass("com.vrkiosk.AppStreamBridge"));
#endif
    private static long _lastFrame = -1;

    /// <summary>Tente (en arrière-plan) de joindre le service d'écran virtuel.</summary>
    public static void Connect()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            Bridge.CallStatic("connect", Path.Combine(Application.persistentDataPath, "vrserver.token"));
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Écran virtuel] " + ex.Message);
        }
#endif
    }

    public static bool IsConnected
    {
        get
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try { return Bridge.CallStatic<bool>("isConnected"); }
            catch (Exception) { return false; }
#else
            return false;
#endif
        }
    }

    /// <summary>Démarre le service d'écran virtuel via le démon ADB du téléphone (sans PC).</summary>
    public static void StartServer()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var starter = new AndroidJavaClass("com.vrkiosk.AdbStarter"))
            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
            {
                starter.CallStatic("start", activity);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Écran virtuel] démarrage : " + ex.Message);
        }
#endif
    }

    /// <summary>true tant que la connexion ADB locale qui porte le service est ouverte (ou en cours).</summary>
    public static bool ServerRunning
    {
        get
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var starter = new AndroidJavaClass("com.vrkiosk.AdbStarter"))
                {
                    return starter.CallStatic<bool>("isRunning");
                }
            }
            catch (Exception) { return false; }
#else
            return false;
#endif
        }
    }

    /// <summary>"", "connecting", "waiting-auth", "refused", "started" ou "error".</summary>
    public static string ServerStatus
    {
        get
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var starter = new AndroidJavaClass("com.vrkiosk.AdbStarter"))
                {
                    return starter.CallStatic<string>("status");
                }
            }
            catch (Exception) { return "error"; }
#else
            return "";
#endif
        }
    }

    /// <summary>Pourquoi ADB par réseau n'a pas pu être rouvert : "", "permission", "android", "wifi" ou "key".</summary>
    public static string ServerDetail
    {
        get
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using (var starter = new AndroidJavaClass("com.vrkiosk.AdbStarter"))
                {
                    return starter.CallStatic<string>("detail");
                }
            }
            catch (Exception) { return ""; }
#else
            return "";
#endif
        }
    }

    public static void StartApp(int width, int height, string component)
    {
        _lastFrame = -1;
        Call("startApp", width, height, Dpi, component);
    }

    public static void Resize(int width, int height) => Call("resize", width, height, Dpi);

    /// <summary>action : 0 = appui, 1 = relâche, 2 = déplace. Coordonnées en pixels de l'écran virtuel.</summary>
    public static void Touch(int action, float x, float y) => Call("touch", action, x, y);

    public static void Key(int androidKeyCode) => Call("key", androidKeyCode);

    public static void Swipe(int direction) => Call("swipe", direction);

    private static void Call(string method, params object[] args)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            Bridge.CallStatic(method, args);
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Écran virtuel] " + method + " : " + ex.Message);
        }
#endif
    }

    /// <summary>
    /// Copie la dernière image reçue dans la texture (recréée si la taille change).
    /// Retourne true si la texture a été mise à jour.
    /// </summary>
    public static bool UpdateTexture(ref Texture2D texture)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            long counter = Bridge.CallStatic<long>("frameCounter");
            if (counter == _lastFrame) return false;

            using (var buffer = Bridge.CallStatic<AndroidJavaObject>("acquireFrame"))
            {
                if (buffer == null) return false;
                int w = Bridge.CallStatic<int>("frameWidth");
                int h = Bridge.CallStatic<int>("frameHeight");
                if (w <= 0 || h <= 0) return false;

                if (texture == null || texture.width != w || texture.height != h)
                {
                    if (texture != null) UnityEngine.Object.Destroy(texture);
                    texture = new Texture2D(w, h, TextureFormat.RGBA32, false)
                    {
                        name = "AppScreen",
                        wrapMode = TextureWrapMode.Clamp,
                        filterMode = FilterMode.Bilinear,
                    };
                }

                NativeArray<byte> pixels = AndroidJNI.GetDirectByteBuffer(buffer.GetRawObject());
                if (pixels.Length < w * h * 4) return false;
                texture.LoadRawTextureData(pixels);
                texture.Apply(false);
                _lastFrame = counter;
                return true;
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Écran virtuel] image : " + ex.Message);
        }
#endif
        return false;
    }
}
