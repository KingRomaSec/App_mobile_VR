using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Google.XR.Cardboard;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using UnityEngine.XR.Management;
#if UNITY_ANDROID
using UnityEngine.Android;
#endif

/// <summary>
/// Formats vidéo pris en charge.
/// </summary>
public enum VideoFormat
{
    Mono360 = 0,
    Stereo360SBS = 1,
    Stereo360TB = 2,
    Stereo180SBS = 3,
    Flat2D = 4,
    Flat3DSBS = 5,
}

/// <summary>
/// Application VR (Google Cardboard / Shinecon G06E) :
///  - Bibliothèque : liste des vidéos de la galerie du téléphone (miniatures, pages)
///  - Lecteur : 360°, 180°, écran plat, en 2D ou 3D (côte à côte / haut-bas)
///  - Commandes au regard : viser un bouton + appui sur le bouton du casque, ou fixer 2 s
/// </summary>
[RequireComponent(typeof(VideoPlayer))]
public class VR360VideoPlayer : MonoBehaviour
{
    [Header("Affichage")]
    [Tooltip("Sphère d'affichage 360 (créée automatiquement si vide)")]
    [SerializeField] private Renderer targetSphereRenderer;

    [Header("Contrôles")]
    [Tooltip("Durée d'appui (s) pour recentrer la vue")]
    [SerializeField] private float longPressDuration = 1.2f;

    [Tooltip("Clic automatique en fixant un bouton")]
    [SerializeField] private bool gazeDwellClick = true;

    [Tooltip("Durée de fixation (s) pour le clic automatique")]
    [SerializeField] private float gazeDwellTime = 2f;

    [Tooltip("Masquage automatique des commandes pendant la lecture (s)")]
    [SerializeField] private float controlsAutoHide = 5f;

    [Header("Casque (Cardboard)")]
    [Tooltip("URL du QR code du casque (https://google.com/cardboard/cfg?p=...). Vide = scan au 1er lancement.")]
    [SerializeField] private string deviceParamsUri = "";

    [Header("Mode kiosque (désactivé par défaut)")]
    [Tooltip("Épingle l'application et empêche d'en sortir (✕ et Retour ne quittent plus).")]
    [SerializeField] private bool kioskMode = false;

    private const int TilesPerPage = 12;
    private const string FormatPrefsPrefix = "vrkiosk.format.";

    private static readonly string[] FormatNames =
    {
        "360° 2D",
        "360° 3D côte à côte",
        "360° 3D haut/bas",
        "180° 3D côte à côte",
        "Écran 2D",
        "Écran 3D côte à côte",
    };

    private enum AppState { Home, Library, Player, AppView }

    // Composants
    private VideoPlayer _videoPlayer;
    private AudioSource _audioSource;
    private Camera _camera;
    private VRGazeController _gaze;

    // Rendu vidéo
    private RenderTexture _videoTexture;
    private Material _sphereMaterial;
    private Material _screenMaterial;
    private Renderer _screenRenderer;

    // État
    private AppState _state = AppState.Home;
    private List<VideoEntry> _videos = new List<VideoEntry>();
    private int _page;
    private VideoEntry _current;
    private bool _loopVideo;            // false = enchaîne sur la vidéo suivante à la fin
    private VideoFormat _format = VideoFormat.Stereo360SBS;
    private string _playerMessage = "";
    private int _volumePercent = -1;
    private bool _permissionAsked;
    private float _controlsHideAt;
    private readonly Dictionary<long, Texture2D> _thumbnails = new Dictionary<long, Texture2D>();

    // Entrées
    private bool _pressed;
    private bool _pressFromHeadset;
    private bool _longFired;
    private float _pressStart;
    private bool _headsetDown;
    private bool _headsetUp;

    // Interface : accueil (applications du téléphone)
    private const int AppsPerPage = 18;
    private Canvas _homeCanvas;
    private Text _homeStatus;
    private Text _homePageLabel;
    private GazeButton _defaultHomeButton;
    private List<AppEntry> _apps = new List<AppEntry>();
    private int _appPage;
    private bool _libraryLoaded;
    private readonly List<GazeButton> _appButtons = new List<GazeButton>();
    private readonly List<RawImage> _appIcons = new List<RawImage>();
    private readonly List<Text> _appNames = new List<Text>();
    private readonly Dictionary<string, Texture2D> _iconCache = new Dictionary<string, Texture2D>();

    // Interface : application du téléphone affichée dans le casque (écran virtuel)
    private Canvas _appCanvas;
    private Text _appTitle;
    private Text _appHint;
    private RawImage _appImageLandscape, _appImagePortrait;
    private GazeButton _appScreenLandscape, _appScreenPortrait;
    private GazeButton _orientationButton;
    private Texture2D _appTexture;
    private bool _appPortrait;
    private bool _appTouching;
    private Vector2 _appTouchPos;
    private AppEntry _currentApp;
    private bool _appStreamLost;
    private const int AppLongSide = 1280, AppShortSide = 720;

    // Interface : bibliothèque
    private Canvas _libraryCanvas;
    private Text _libraryStatus;
    private Text _pageLabel;
    private GazeButton _permissionButton;
    private readonly List<GazeButton> _tileButtons = new List<GazeButton>();
    private readonly List<RawImage> _tileThumbs = new List<RawImage>();
    private readonly List<Text> _tileNames = new List<Text>();
    private readonly List<Text> _tileInfos = new List<Text>();

    // Interface : lecteur
    private Canvas _controlsCanvas;
    private Text _videoTitle;
    private Text _timeLabel;
    private Text _infoLabel;
    private Image _progressFill;
    private GazeButton _playPauseButton;
    private GazeButton _loopButton;

    #region CYCLE DE VIE

    private void Awake()
    {
        _videoPlayer = GetComponent<VideoPlayer>();
        _audioSource = GetComponent<AudioSource>();
        if (_audioSource == null) _audioSource = gameObject.AddComponent<AudioSource>();

        _camera = Camera.main;
        if (_camera == null) _camera = FindFirstObjectByType<Camera>();

        SetupKioskDisplay();
        ConfigureVideoPlayer();
        SetupVideoSurfaces();
        BuildHomeUI();
        BuildAppViewUI();
        BuildLibraryUI();
        BuildControlsUI();

        _gaze = new VRGazeController(_camera) { DwellEnabled = gazeDwellClick, DwellTime = gazeDwellTime };
        foreach (var b in _tileButtons) _gaze.Register(b);
        foreach (var b in _appButtons) _gaze.Register(b);
        RegisterAllButtons();
    }

    private void Start()
    {
        InitCardboardDeviceParams();
        StartHeadsetButtonBridge();
        if (!kioskMode) AndroidGallery.StopLockTask();

        AndroidLauncher.ConsumeHomeIntent();
        ShowHome();
        StartCoroutine(KeepVirtualDisplayAlive());
        StartCoroutine(PlacePanelsNextFrame());
    }

    private void Update()
    {
        UpdateCardboard();
#if UNITY_EDITOR
        EditorMouseLook();
#endif
        _gaze.Update();
        HandleInputs();

        if (_state == AppState.Player) UpdatePlayerUI();
        if (_state == AppState.AppView) UpdateAppView();
    }

    private void OnApplicationFocus(bool hasFocus)
    {
        if (!hasFocus) return;
        ApplyAndroidImmersiveMode();
        _volumePercent = AndroidGallery.VolumePercent();

        // Retour des réglages Android : la permission a pu être accordée entre-temps
        if (_state == AppState.Library && _permissionAsked) RefreshLibrary();
        if (_state == AppState.Home) RenderHomePage();
    }

    private void OnApplicationPause(bool isPaused)
    {
        if (isPaused)
        {
            if (_state == AppState.Player && _videoPlayer.isPlaying) _videoPlayer.Pause();
        }
        else
        {
            ApplyAndroidImmersiveMode();
            if (_homeCanvas == null) return;

            // Bouton Home du téléphone : retour au menu des applications
            if (AndroidLauncher.ConsumeHomeIntent() || _state == AppState.Home)
            {
                if (_state == AppState.Player) StopVideo();
                ShowHome();
            }
            // Au retour d'une autre application, l'interface se replace devant le regard
            StartCoroutine(PlacePanelsNextFrame());
        }
    }

    private void OnDestroy()
    {
        StopHeadsetButtonBridge();
        if (_videoTexture != null) _videoTexture.Release();
    }

    #endregion

    #region KIOSQUE & ANDROID

    private void SetupKioskDisplay()
    {
        Screen.sleepTimeout = SleepTimeout.NeverSleep;
        Screen.brightness = 1.0f;
        Screen.fullScreen = true;
        ApplyAndroidImmersiveMode();
    }

    private static void RunOnAndroidUiThread(Action<AndroidJavaObject> action)
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            {
                AndroidJavaObject activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                activity.Call("runOnUiThread", new AndroidJavaRunnable(() =>
                {
                    try { action(activity); }
                    catch (Exception ex) { Debug.LogWarning("[Android] " + ex.Message); }
                }));
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Android] Activity inaccessible : " + ex.Message);
        }
#endif
    }

    /// <summary>Masque les barres système (mode immersif sticky).</summary>
    private static void ApplyAndroidImmersiveMode()
    {
        RunOnAndroidUiThread(activity =>
        {
            using (var window = activity.Call<AndroidJavaObject>("getWindow"))
            using (var decorView = window.Call<AndroidJavaObject>("getDecorView"))
            {
                int flags = 4 | 2 | 4096 | 256 | 512 | 1024;
                decorView.Call("setSystemUiVisibility", flags);
            }
        });
    }

    private void StartScreenPinning()
    {
        if (!kioskMode) return;
        RunOnAndroidUiThread(activity => activity.Call("startLockTask"));
    }

    private void StartHeadsetButtonBridge()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer"))
            using (var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity"))
            using (var bridge = new AndroidJavaClass("com.vrkiosk.HeadsetButtonBridge"))
            {
                bridge.CallStatic("start", activity, gameObject.name, nameof(OnHeadsetButton));
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Contrôles] Bouton casque audio indisponible : " + ex.Message);
        }
#endif
    }

    private void StopHeadsetButtonBridge()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            using (var bridge = new AndroidJavaClass("com.vrkiosk.HeadsetButtonBridge"))
            {
                bridge.CallStatic("stop");
            }
        }
        catch (Exception) { }
#endif
    }

    /// <summary>Appelé depuis Java : "down" ou "up" (bouton Play/Pause d'un casque audio).</summary>
    public void OnHeadsetButton(string state)
    {
        if (state == "down") _headsetDown = true;
        else if (state == "up") _headsetUp = true;
    }

    #endregion

    #region CARDBOARD

    private static bool IsCardboardActive
    {
        get
        {
            var settings = XRGeneralSettings.Instance;
            return settings != null && settings.Manager != null &&
                   settings.Manager.activeLoader is Google.XR.Cardboard.XRLoader;
        }
    }

    private void InitCardboardDeviceParams()
    {
        if (!IsCardboardActive)
        {
            Debug.LogWarning("[Cardboard] Loader inactif (éditeur ou XR désactivé) : rendu non stéréo.");
            return;
        }

        if (Api.HasDeviceParams())
        {
            StartScreenPinning();
        }
        else if (!string.IsNullOrWhiteSpace(deviceParamsUri))
        {
            Api.SaveDeviceParams(deviceParamsUri.Trim());
            Api.ReloadDeviceParams();
            StartScreenPinning();
        }
        else
        {
            Api.ScanDeviceParams();
        }
    }

    private void UpdateCardboard()
    {
        if (!IsCardboardActive) return;

        if (Api.HasNewDeviceParams())
        {
            Api.ReloadDeviceParams();
            StartScreenPinning();
        }
        Api.UpdateScreenParams();
    }

    #endregion

    #region ENTRÉES

    private void HandleInputs()
    {
        // Touche Retour Android (= Échap)
        if (Input.GetKeyDown(KeyCode.Escape))
        {
            GoBack();
            return;
        }

        // Boutons du widget Cardboard : ✕ = retour / quitter, ⚙ = scanner le QR code du casque
        if (IsCardboardActive)
        {
            if (Api.IsCloseButtonPressed)
            {
                GoBack();
                return;
            }
            if (Api.IsGearButtonPressed)
            {
                Api.ScanDeviceParams();
                return;
            }
        }

        bool down = false, up = false, headset = false;

        // Bouton du casque VR (touche l'écran) / doigt / souris
        if (Input.touchCount > 0)
        {
            Touch touch = Input.GetTouch(0);
            if (touch.phase == TouchPhase.Began) down = true;
            if (touch.phase == TouchPhase.Ended || touch.phase == TouchPhase.Canceled) up = true;
        }
        else
        {
            if (Input.GetMouseButtonDown(0)) down = true;
            if (Input.GetMouseButtonUp(0)) up = true;
        }

        // Bouton Play/Pause d'un casque audio (USB-C / jack / Bluetooth)
        if (_headsetDown) { down = true; headset = true; _headsetDown = false; }
        if (_headsetUp) { up = true; headset = true; _headsetUp = false; }

        // Clavier (éditeur)
        if (Input.GetKeyDown(KeyCode.Space)) down = true;
        if (Input.GetKeyUp(KeyCode.Space)) up = true;

        // Application affichée dans le casque : l'appui devient un toucher sur son écran
        if (_state == AppState.AppView && HandleAppTouch(down, up)) return;

        if (down && !_pressed)
        {
            _pressed = true;
            _longFired = false;
            _pressFromHeadset = headset;
            _pressStart = Time.unscaledTime;
        }

        // Appui long : recentrer la vue
        if (_pressed && !_longFired && Time.unscaledTime - _pressStart >= longPressDuration)
        {
            _longFired = true;
            RecenterView();
        }

        if (up && _pressed)
        {
            _pressed = false;
            if (!_longFired) OnShortPress(_pressFromHeadset);
        }
    }

    private void OnShortPress(bool fromHeadsetAudioButton)
    {
        if (_state == AppState.Player && fromHeadsetAudioButton)
        {
            TogglePlayPause();
            ShowControls();
            return;
        }

        if (_gaze.Click())
        {
            if (_state == AppState.Player) ShowControls();
            return;
        }

        // Appui sans viser de bouton : l'image et les commandes reviennent devant le regard
        if (_state == AppState.Player) ShowControls();
        CenterOnGaze();
    }

    /// <summary>Retour : lecteur → bibliothèque → accueil (l'accueil ne se quitte pas : c'est le menu du téléphone).</summary>
    private void GoBack()
    {
        if (_state == AppState.Player)
        {
            StopVideo();
            ShowLibrary();
        }
        else if (_state == AppState.Library || _state == AppState.AppView)
        {
            ShowHome();
        }
    }

#if UNITY_EDITOR
    private float _yaw, _pitch;

    /// <summary>Dans l'éditeur : clic droit maintenu pour tourner la tête.</summary>
    private void EditorMouseLook()
    {
        if (!Input.GetMouseButton(1)) return;
        _yaw += Input.GetAxis("Mouse X") * 3f;
        _pitch = Mathf.Clamp(_pitch - Input.GetAxis("Mouse Y") * 3f, -85f, 85f);
        _camera.transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
    }
#endif

    #endregion

    #region RECENTRAGE

    /// <summary>Ramène l'image, la bibliothèque et les commandes devant le regard actuel.</summary>
    public void RecenterView()
    {
        CenterOnGaze();
    }

    private void CenterOnGaze()
    {
        PlaceInFront(_homeCanvas.transform, 2.4f, 0f);
        PlaceInFront(_appCanvas.transform, 2.4f, 0f);
        PlaceInFront(_libraryCanvas.transform, 2.4f, 0f);
        PlaceInFront(_controlsCanvas.transform, 2.0f, -0.8f);
        PlaceScreen();

        // Vidéos 360°/180° : l'avant de la vidéo se place dans la direction du regard (l'horizon reste droit)
        Vector3 forward = _camera.transform.forward;
        forward.y = 0f;
        if (forward.sqrMagnitude > 0.001f && targetSphereRenderer != null)
        {
            targetSphereRenderer.transform.rotation = Quaternion.LookRotation(forward.normalized, Vector3.up);
        }
    }

    private IEnumerator PlacePanelsNextFrame()
    {
        // Attend que le suivi de tête ait fourni une première orientation
        yield return null;
        yield return null;
        CenterOnGaze();
    }

    /// <summary>
    /// Place un objet face à l'utilisateur, dans la direction exacte du regard (y compris vers le haut
    /// ou le bas), sans inclinaison latérale. "height" décale l'objet vers le bas/haut du champ de vision.
    /// </summary>
    private void PlaceInFront(Transform t, float distance, float height)
    {
        Vector3 head = _camera.transform.position;
        Vector3 forward = _camera.transform.forward;

        Vector3 right = Vector3.Cross(Vector3.up, forward);
        // Regard très incliné (plus de 60° vers le haut ou le bas, ex. allongé) : l'horizon n'est plus
        // une référence fiable, l'image s'aligne alors sur l'inclinaison de la tête.
        if (right.sqrMagnitude < 0.25f) right = _camera.transform.right;
        right.Normalize();
        Vector3 up = Vector3.Cross(forward, right).normalized;

        t.position = head + forward * distance + up * height;
        t.rotation = Quaternion.LookRotation(forward, up);
    }

    #endregion

    #region SURFACES VIDÉO

    private void SetupVideoSurfaces()
    {
        // Sphère 360/180
        if (targetSphereRenderer == null)
        {
            var sphere = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            sphere.name = "VR360_Sphere";
            Destroy(sphere.GetComponent<Collider>());
            targetSphereRenderer = sphere.GetComponent<Renderer>();
        }
        targetSphereRenderer.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
        targetSphereRenderer.transform.localScale = Vector3.one * 50f;

        Shader shader = targetSphereRenderer.sharedMaterial != null
            ? targetSphereRenderer.sharedMaterial.shader
            : Shader.Find("VR/Stereo360_SideBySide");

        _sphereMaterial = new Material(shader);
        _sphereMaterial.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Front);
        targetSphereRenderer.sharedMaterial = _sphereMaterial;
        targetSphereRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

        // Écran plat
        // Maillage construit à la main : CreatePrimitive(Quad) exige MeshCollider, retiré du build par le stripping
        var screen = new GameObject("VR_FlatScreen", typeof(MeshFilter), typeof(MeshRenderer));
        screen.GetComponent<MeshFilter>().sharedMesh = CreateQuadMesh();
        _screenRenderer = screen.GetComponent<Renderer>();
        _screenMaterial = new Material(shader);
        _screenMaterial.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
        _screenMaterial.SetFloat("_Projection", 2f);
        _screenRenderer.sharedMaterial = _screenMaterial;
        _screenRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;

        targetSphereRenderer.gameObject.SetActive(false);
        screen.SetActive(false);
    }

    /// <summary>Quad 1 × 1 centré, face vers -Z (identique au Quad intégré de Unity).</summary>
    private static Mesh CreateQuadMesh()
    {
        var mesh = new Mesh { name = "FlatScreenQuad" };
        mesh.vertices = new[]
        {
            new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f),
            new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f),
        };
        mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f) };
        mesh.normals = new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back };
        mesh.triangles = new[] { 0, 3, 1, 3, 0, 2 };
        mesh.RecalculateBounds();
        return mesh;
    }

    private void ApplyFormat()
    {
        bool flat = _format == VideoFormat.Flat2D || _format == VideoFormat.Flat3DSBS;
        float projection = _format == VideoFormat.Stereo180SBS ? 1f : 0f;
        float layout;
        switch (_format)
        {
            case VideoFormat.Stereo360SBS:
            case VideoFormat.Stereo180SBS:
            case VideoFormat.Flat3DSBS:
                layout = 1f;
                break;
            case VideoFormat.Stereo360TB:
                layout = 2f;
                break;
            default:
                layout = 0f;
                break;
        }

        _sphereMaterial.SetFloat("_Projection", projection);
        _sphereMaterial.SetFloat("_Layout", layout);
        _screenMaterial.SetFloat("_Layout", layout);

        bool inPlayer = _state == AppState.Player;
        targetSphereRenderer.gameObject.SetActive(inPlayer && !flat);
        _screenRenderer.gameObject.SetActive(inPlayer && flat);
        _camera.clearFlags = CameraClearFlags.SolidColor;
        _camera.backgroundColor = inPlayer && !flat ? Color.black : new Color(0.05f, 0.06f, 0.09f);

        if (flat) PlaceScreen();
    }

    /// <summary>Taille et place l'écran plat (largeur 4 m à 4 m de distance).</summary>
    private void PlaceScreen()
    {
        if (_screenRenderer == null) return;
        float aspect = 16f / 9f;
        if (_videoPlayer.width > 0 && _videoPlayer.height > 0)
        {
            aspect = (float)_videoPlayer.width / _videoPlayer.height;
            if (_format == VideoFormat.Flat3DSBS) aspect *= 0.5f;
        }
        PlaceInFront(_screenRenderer.transform, 4f, 0f);
        _screenRenderer.transform.localScale = new Vector3(4f, 4f / aspect, 1f);
    }

    private VideoFormat DetectFormat(VideoEntry entry, int width, int height)
    {
        string saved = PlayerPrefs.GetString(FormatPrefsPrefix + entry.path, "");
        if (Enum.TryParse(saved, out VideoFormat remembered)) return remembered;

        string n = (entry.name ?? "").ToLowerInvariant();
        float ratio = height > 0 ? (float)width / height : 2f;
        bool tb = n.Contains("_tb") || n.Contains("_ou") || n.Contains("topbottom") || n.Contains("top_bottom");
        bool sbs = n.Contains("sbs") || n.Contains("_lr") || n.Contains("3d");

        if (n.Contains("180")) return VideoFormat.Stereo180SBS;
        if (tb) return n.Contains("360") || ratio < 1.2f ? VideoFormat.Stereo360TB : VideoFormat.Flat2D;
        if (Mathf.Abs(ratio - 1f) < 0.1f) return VideoFormat.Stereo360TB;          // carré = 360° haut/bas
        if (ratio > 3.2f) return VideoFormat.Flat3DSBS;                             // 32:9 = écran 3D
        if (Mathf.Abs(ratio - 2f) < 0.15f) return sbs ? VideoFormat.Stereo360SBS : VideoFormat.Mono360;
        if (n.Contains("360")) return sbs ? VideoFormat.Stereo360SBS : VideoFormat.Mono360;
        return sbs ? VideoFormat.Flat3DSBS : VideoFormat.Flat2D;                    // 16:9 = écran
    }

    #endregion

    #region LECTEUR VIDÉO

    private void ConfigureVideoPlayer()
    {
        _videoPlayer.playOnAwake = false;
        _videoPlayer.isLooping = false;
        _videoPlayer.source = VideoSource.Url;
        _videoPlayer.skipOnDrop = true;
        _videoPlayer.renderMode = VideoRenderMode.RenderTexture;

        _videoPlayer.audioOutputMode = VideoAudioOutputMode.AudioSource;
        _videoPlayer.EnableAudioTrack(0, true);
        _videoPlayer.SetTargetAudioSource(0, _audioSource);
        _audioSource.playOnAwake = false;
        _audioSource.spatialBlend = 0f;

        _videoPlayer.prepareCompleted += OnVideoPrepared;
        _videoPlayer.errorReceived += OnVideoError;
        _videoPlayer.loopPointReached += OnVideoEnded;
    }

    /// <summary>Fin de la vidéo : enchaîne sur la suivante (sauf si « Boucle » est activé).</summary>
    private void OnVideoEnded(VideoPlayer source)
    {
        if (_state != AppState.Player || _loopVideo) return;
        if (_videos.Count > 1) PlayNeighbour(1);
        else { source.Pause(); ShowControls(); }
    }

    /// <summary>Lit la vidéo suivante (+1) ou précédente (-1) de la bibliothèque.</summary>
    private void PlayNeighbour(int direction)
    {
        if (_videos.Count == 0) return;
        int index = _current != null ? _videos.FindIndex(v => v.path == _current.path) : -1;
        index = index < 0 ? 0 : (index + direction + _videos.Count) % _videos.Count;
        PlayVideo(_videos[index]);
    }

    private void PreviousVideo()
    {
        // Comme sur un lecteur classique : revient d'abord au début si la vidéo est déjà entamée
        if (_videoPlayer.isPrepared && _videoPlayer.time > 3.0) Seek(0);
        else PlayNeighbour(-1);
    }

    private void StopPlayback()
    {
        if (!_videoPlayer.isPrepared) return;
        _videoPlayer.Pause();
        Seek(0);
    }

    private void ToggleLoop()
    {
        _loopVideo = !_loopVideo;
        _videoPlayer.isLooping = _loopVideo;
        _loopButton.SetLabel(_loopVideo ? "Boucle : oui" : "Boucle : non");
    }

    private void PlayVideo(VideoEntry entry)
    {
        _current = entry;
        _state = AppState.Player;
        _libraryCanvas.gameObject.SetActive(false);

        _format = DetectFormat(entry, entry.width, entry.height);
        ApplyFormat();

        _playerMessage = "Chargement...";
        int position = _videos.FindIndex(v => v.path == entry.path);
        _videoTitle.text = position >= 0 ? $"{entry.name}   ({position + 1} / {_videos.Count})" : entry.name;
        ShowControls();

        _videoPlayer.Stop();
        _videoPlayer.isLooping = _loopVideo;
        _videoPlayer.url = entry.path;
        _videoPlayer.Prepare();
        Debug.Log("[Video] Ouverture : " + entry.path);
    }

    private void OnVideoPrepared(VideoPlayer source)
    {
        int w = (int)source.width, h = (int)source.height;
        if (w <= 0 || h <= 0) { w = 1920; h = 1080; }

        if (_videoTexture == null || _videoTexture.width != w || _videoTexture.height != h)
        {
            if (_videoTexture != null) _videoTexture.Release();
            _videoTexture = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { name = "VideoTexture" };
            _videoTexture.Create();
        }
        source.targetTexture = _videoTexture;
        _sphereMaterial.mainTexture = _videoTexture;
        _screenMaterial.mainTexture = _videoTexture;

        // Les dimensions réelles sont connues : affine le format si rien n'a été mémorisé
        if (_current != null && (_current.width <= 0 || _current.height <= 0))
        {
            _format = DetectFormat(_current, w, h);
        }
        ApplyFormat();

        _playerMessage = "";
        source.Play();
        RecenterView();
        _controlsHideAt = Time.unscaledTime + controlsAutoHide;
        Debug.Log($"[Video] Lecture {w}x{h}, format {FormatNames[(int)_format]}");
    }

    private void OnVideoError(VideoPlayer source, string message)
    {
        Debug.LogError("[Video] Erreur : " + message);
        _playerMessage = "Lecture impossible : " + message;
        ShowControls();
    }

    private void StopVideo()
    {
        _videoPlayer.Stop();
        _current = null;
    }

    public void TogglePlayPause()
    {
        if (!_videoPlayer.isPrepared) return;
        if (_videoPlayer.isPlaying) _videoPlayer.Pause();
        else _videoPlayer.Play();
    }

    private void Seek(double seconds)
    {
        if (!_videoPlayer.isPrepared || !_videoPlayer.canSetTime) return;
        double length = _videoPlayer.length;
        _videoPlayer.time = Math.Max(0, length > 0 ? Math.Min(length - 0.5, seconds) : seconds);
    }

    private void CycleFormat()
    {
        _format = (VideoFormat)(((int)_format + 1) % FormatNames.Length);
        if (_current != null) PlayerPrefs.SetString(FormatPrefsPrefix + _current.path, _format.ToString());
        PlayerPrefs.Save();
        ApplyFormat();
    }

    private void ChangeVolume(int direction)
    {
        _volumePercent = AndroidGallery.AdjustVolume(direction);
    }

    #endregion

    #region BIBLIOTHÈQUE

    private IEnumerator InitialLibraryLoad()
    {
        if (!AndroidGallery.HasPermission())
        {
            _libraryStatus.text = "Autorisez l'accès aux vidéos sur l'écran du téléphone...";
            yield return RequestGalleryPermission();
        }
        RefreshLibrary();
    }

    private IEnumerator RequestGalleryPermission()
    {
        _permissionAsked = true;
#if UNITY_ANDROID && !UNITY_EDITOR
        string permission = AndroidGallery.MediaPermission;
        if (Permission.HasUserAuthorizedPermission(permission)) yield break;

        bool done = false;
        bool blocked = false;
        var callbacks = new PermissionCallbacks();
        callbacks.PermissionGranted += _ => done = true;
        callbacks.PermissionDenied += _ => done = true;
#pragma warning disable 0618
        callbacks.PermissionDeniedAndDontAskAgain += _ => { done = true; blocked = true; };
#pragma warning restore 0618
        Permission.RequestUserPermission(permission, callbacks);

        float timeout = Time.realtimeSinceStartup + 120f;
        while (!done && Time.realtimeSinceStartup < timeout) yield return null;

        ApplyAndroidImmersiveMode();
        if (blocked) AndroidGallery.OpenAppSettings();
#else
        yield break;
#endif
    }

    private void ShowLibrary()
    {
        _state = AppState.Library;
        HideControls();
        ApplyFormat();
        _homeCanvas.gameObject.SetActive(false);
        _appCanvas.gameObject.SetActive(false);
        _libraryCanvas.gameObject.SetActive(true);
        PlaceInFront(_libraryCanvas.transform, 2.4f, 0f);
        RenderLibraryPage();

        if (!_libraryLoaded)
        {
            _libraryLoaded = true;
            StartCoroutine(InitialLibraryLoad());
        }
    }

    private void RefreshLibrary()
    {
        _videos = AndroidGallery.LoadVideos();
        _page = Mathf.Clamp(_page, 0, Mathf.Max(0, PageCount - 1));
        RenderLibraryPage();
    }

    private int PageCount => Mathf.Max(1, Mathf.CeilToInt(_videos.Count / (float)TilesPerPage));

    private void RenderLibraryPage()
    {
        bool hasPermission = AndroidGallery.HasPermission();
        _permissionButton.Rect.gameObject.SetActive(!hasPermission && _videos.Count == 0);

        if (_videos.Count == 0)
        {
            _libraryStatus.text = hasPermission
                ? "Aucune vidéo trouvée. Ajoutez des vidéos dans la galerie du téléphone puis « Actualiser »."
                : "L'application n'a pas accès à vos vidéos.";
        }
        else
        {
            _libraryStatus.text = $"{_videos.Count} vidéo(s) — visez une vidéo puis appuyez sur le bouton du casque (ou fixez-la 2 s).";
        }
        _pageLabel.text = $"Page {_page + 1} / {PageCount}";

        for (int i = 0; i < TilesPerPage; i++)
        {
            int index = _page * TilesPerPage + i;
            bool visible = index < _videos.Count;
            _tileButtons[i].Rect.gameObject.SetActive(visible);
            if (!visible) continue;

            VideoEntry v = _videos[index];
            _tileNames[i].text = v.name;
            _tileInfos[i].text = FormatInfo(v);

            if (_thumbnails.TryGetValue(v.id, out Texture2D tex) && tex != null)
            {
                _tileThumbs[i].texture = tex;
                _tileThumbs[i].color = Color.white;
            }
            else
            {
                _tileThumbs[i].texture = null;
                _tileThumbs[i].color = new Color(0.1f, 0.1f, 0.12f, 1f);
                if (!_thumbnails.ContainsKey(v.id))
                {
                    _thumbnails[v.id] = null; // demande en cours
                    AndroidGallery.RequestThumbnail(v, gameObject.name, nameof(OnThumbnailReady));
                }
            }
        }
    }

    /// <summary>Appelé depuis Java : "id|chemin_jpg".</summary>
    public void OnThumbnailReady(string message)
    {
        int sep = message.IndexOf('|');
        if (sep <= 0 || !long.TryParse(message.Substring(0, sep), out long id)) return;
        string path = message.Substring(sep + 1);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGB24, false);
            if (tex.LoadImage(File.ReadAllBytes(path)))
            {
                _thumbnails[id] = tex;
                if (_state == AppState.Library) RenderLibraryPage();
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Galerie] Miniature illisible : " + ex.Message);
        }
    }

    private void OnTileClicked(int slot)
    {
        int index = _page * TilesPerPage + slot;
        if (index >= 0 && index < _videos.Count) PlayVideo(_videos[index]);
    }

    private static string FormatInfo(VideoEntry v)
    {
        var parts = new List<string>();
        if (v.duration > 0) parts.Add(FormatTime(v.duration / 1000.0));
        if (v.width > 0 && v.height > 0) parts.Add($"{v.width}x{v.height}");
        if (v.size > 0) parts.Add($"{v.size / (1024f * 1024f):0} Mo");
        return string.Join("  ·  ", parts);
    }

    private static string FormatTime(double seconds)
    {
        if (double.IsNaN(seconds) || seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(seconds);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"mm\:ss");
    }

    #endregion

    #region INTERFACE

    private readonly List<GazeButton> _pendingButtons = new List<GazeButton>();

    private GazeButton Track(GazeButton b)
    {
        _pendingButtons.Add(b);
        return b;
    }

    private void RegisterAllButtons()
    {
        foreach (var b in _pendingButtons) _gaze.Register(b);
        _pendingButtons.Clear();
    }

    private void BuildLibraryUI()
    {
        _libraryCanvas = VRUI.CreateCanvas("Library", new Vector2(1600, 1000), 0.0015f);
        Transform root = _libraryCanvas.transform;

        VRUI.Fill(VRUI.CreateImage("Background", root, 0, 0, 1600, 1000, new Color(0.06f, 0.07f, 0.10f, 0.92f)).rectTransform);
        VRUI.CreateText("Title", root, 60, 30, 1000, 80, "Mes vidéos", 60, TextAnchor.MiddleLeft, Color.white);
        _libraryStatus = VRUI.CreateText("Status", root, 60, 110, 1480, 50, "", 30, TextAnchor.MiddleLeft,
                                         new Color(0.75f, 0.8f, 0.9f));

        // Grille 4 × 3
        const float tileW = 340, tileH = 220, gap = 40, startX = 60, startY = 180, rowGap = 20;
        const float thumbW = tileW - 20, thumbH = 150;
        for (int i = 0; i < TilesPerPage; i++)
        {
            int slot = i;
            float x = startX + (i % 4) * (tileW + gap);
            float y = startY + (i / 4) * (tileH + rowGap);

            var tile = VRUI.CreateButton(root, x, y, tileW, tileH, "", 26, () => OnTileClicked(slot));
            tile.Label.gameObject.SetActive(false);

            var thumbRt = VRUI.CreateRect("Thumb", tile.Rect, 10, 10, thumbW, thumbH);
            var thumb = thumbRt.gameObject.AddComponent<RawImage>();
            thumb.raycastTarget = false;

            var tileName = VRUI.CreateText("Name", tile.Rect, 12, thumbH + 12, tileW - 24, 30, "", 22, TextAnchor.UpperLeft, Color.white);
            tileName.horizontalOverflow = HorizontalWrapMode.Wrap;
            var info = VRUI.CreateText("Info", tile.Rect, 12, thumbH + 40, tileW - 24, 26, "", 18, TextAnchor.UpperLeft,
                                       new Color(0.7f, 0.75f, 0.85f));

            _tileButtons.Add(tile);
            _tileThumbs.Add(thumb);
            _tileNames.Add(tileName);
            _tileInfos.Add(info);
        }

        _permissionButton = Track(VRUI.CreateButton(root, 400, 420, 800, 140, "Autoriser l'accès aux vidéos", 40, () =>
        {
            StartCoroutine(PermissionThenRefresh());
        }));
        _permissionButton.Normal = new Color(0.12f, 0.45f, 0.25f, 0.95f);
        _permissionButton.Background.color = _permissionButton.Normal;

        // Barre du bas
        const float barY = 890, barH = 80;
        Track(VRUI.CreateButton(root, 60, barY, 220, barH, "< Précédent", 30, () =>
        {
            if (_page > 0) { _page--; RenderLibraryPage(); }
        }));
        _pageLabel = VRUI.CreateText("Page", root, 290, barY, 200, barH, "", 30, TextAnchor.MiddleCenter, Color.white);
        Track(VRUI.CreateButton(root, 500, barY, 220, barH, "Suivant >", 30, () =>
        {
            if (_page < PageCount - 1) { _page++; RenderLibraryPage(); }
        }));
        Track(VRUI.CreateButton(root, 780, barY, 230, barH, "Actualiser", 30, RefreshLibrary));
        Track(VRUI.CreateButton(root, 1030, barY, 230, barH, "Recentrer", 30, RecenterView));
        var home = Track(VRUI.CreateButton(root, 1280, barY, 260, barH, "Accueil", 30, ShowHome));
        home.Normal = new Color(0.12f, 0.35f, 0.45f, 0.95f);
        home.Background.color = home.Normal;
    }

    #endregion

    #region ACCUEIL (APPLICATIONS)

    private void BuildHomeUI()
    {
        _homeCanvas = VRUI.CreateCanvas("Home", new Vector2(1600, 1000), 0.0015f);
        Transform root = _homeCanvas.transform;

        VRUI.Fill(VRUI.CreateImage("Background", root, 0, 0, 1600, 1000, new Color(0.06f, 0.07f, 0.10f, 0.92f)).rectTransform);
        VRUI.CreateText("Title", root, 60, 30, 1000, 80, "Applications", 60, TextAnchor.MiddleLeft, Color.white);
        _homeStatus = VRUI.CreateText("Status", root, 60, 110, 1340, 50, "", 30, TextAnchor.MiddleLeft,
                                      new Color(0.75f, 0.8f, 0.9f));

        // Logo RedAnt DEFENSE (Assets/Resources/redant_logo.png) sur une carte blanche, en haut à droite
        var logo = Resources.Load<Texture2D>("redant_logo");
        if (logo != null)
        {
            const float cardW = 124, cardH = 144, pad = 10;
            var card = VRUI.CreateImage("LogoCard", root, 1600 - 60 - cardW, 18, cardW, cardH, Color.white);
            float scale = Mathf.Min((cardW - 2 * pad) / logo.width, (cardH - 2 * pad) / logo.height);
            float w = logo.width * scale, h = logo.height * scale;
            var logoRt = VRUI.CreateRect("Logo", card.rectTransform, (cardW - w) * 0.5f, (cardH - h) * 0.5f, w, h);
            var logoImage = logoRt.gameObject.AddComponent<RawImage>();
            logoImage.texture = logo;
            logoImage.raycastTarget = false;
        }

        // Grille 6 × 3
        const float tileW = 220, tileH = 215, gap = 32, startX = 60, startY = 180, rowGap = 20, icon = 120;
        for (int i = 0; i < AppsPerPage; i++)
        {
            int slot = i;
            float x = startX + (i % 6) * (tileW + gap);
            float y = startY + (i / 6) * (tileH + rowGap);

            var tile = VRUI.CreateButton(root, x, y, tileW, tileH, "", 26, () => OnAppClicked(slot));
            tile.Label.gameObject.SetActive(false);
            // Pas de clic par fixation : téléphone posé hors du casque, une application s'ouvrirait toute seule
            tile.AllowDwell = false;

            var iconRt = VRUI.CreateRect("Icon", tile.Rect, (tileW - icon) * 0.5f, 14, icon, icon);
            var image = iconRt.gameObject.AddComponent<RawImage>();
            image.raycastTarget = false;

            var label = VRUI.CreateText("Name", tile.Rect, 8, icon + 22, tileW - 16, 66, "", 24, TextAnchor.UpperCenter, Color.white);

            _appButtons.Add(tile);
            _appIcons.Add(image);
            _appNames.Add(label);
        }

        // Barre du bas
        const float barY = 890, barH = 80;
        Track(VRUI.CreateButton(root, 60, barY, 220, barH, "< Précédent", 30, () =>
        {
            if (_appPage > 0) { _appPage--; RenderHomePage(); }
        }));
        _homePageLabel = VRUI.CreateText("Page", root, 290, barY, 200, barH, "", 30, TextAnchor.MiddleCenter, Color.white);
        Track(VRUI.CreateButton(root, 500, barY, 220, barH, "Suivant >", 30, () =>
        {
            if (_appPage < AppPageCount - 1) { _appPage++; RenderHomePage(); }
        }));
        var videos = Track(VRUI.CreateButton(root, 780, barY, 230, barH, "Mes vidéos", 30, ShowLibrary));
        videos.Normal = new Color(0.12f, 0.45f, 0.25f, 0.95f);
        videos.Background.color = videos.Normal;
        Track(VRUI.CreateButton(root, 1030, barY, 210, barH, "Recentrer", 30, RecenterView));
        _defaultHomeButton = Track(VRUI.CreateButton(root, 1260, barY, 280, barH, "Écran d'accueil", 28,
                                                     AndroidLauncher.OpenHomeSettings));
        _defaultHomeButton.AllowDwell = false; // ouvre les réglages Android : pas de clic involontaire

        _homeCanvas.gameObject.SetActive(false);
    }

    private int AppPageCount => Mathf.Max(1, Mathf.CeilToInt(_apps.Count / (float)AppsPerPage));

    private void ShowHome()
    {
        _state = AppState.Home;
        HideControls();
        ApplyFormat();
        _libraryCanvas.gameObject.SetActive(false);
        _appCanvas.gameObject.SetActive(false);
        _homeCanvas.gameObject.SetActive(true);
        PlaceInFront(_homeCanvas.transform, 2.4f, 0f);
        _appTouching = false;

        _apps = AndroidLauncher.LoadApps();
        _appPage = Mathf.Clamp(_appPage, 0, AppPageCount - 1);
        RenderHomePage();
    }

    private void RenderHomePage()
    {
        bool isDefault = AndroidLauncher.IsDefaultHome();
        string vr = VirtualDisplayStatusText();
        _homeStatus.text = isDefault
            ? $"{_apps.Count} application(s), {vr} — visez une application puis appuyez sur le bouton du casque."
            : $"{_apps.Count} application(s), {vr} — « Écran d'accueil » : pour que le bouton Home revienne ici.";
        _defaultHomeButton.SetLabel(isDefault ? "Accueil : actif" : "Écran d'accueil");
        _homePageLabel.text = $"Page {_appPage + 1} / {AppPageCount}";

        for (int i = 0; i < AppsPerPage; i++)
        {
            int index = _appPage * AppsPerPage + i;
            bool visible = index < _apps.Count;
            _appButtons[i].Rect.gameObject.SetActive(visible);
            if (!visible) continue;

            AppEntry app = _apps[index];
            _appNames[i].text = app.name;

            if (_iconCache.TryGetValue(app.Key, out Texture2D tex) && tex != null)
            {
                _appIcons[i].texture = tex;
                _appIcons[i].color = Color.white;
            }
            else
            {
                _appIcons[i].texture = null;
                _appIcons[i].color = new Color(0.2f, 0.22f, 0.28f, 1f);
                if (!_iconCache.ContainsKey(app.Key))
                {
                    _iconCache[app.Key] = null; // demande en cours
                    AndroidLauncher.RequestIcon(app, gameObject.name, nameof(OnAppIconReady));
                }
            }
        }
    }

    /// <summary>Appelé depuis Java : "paquet/activité|chemin_png".</summary>
    public void OnAppIconReady(string message)
    {
        int sep = message.LastIndexOf('|');
        if (sep <= 0) return;
        string key = message.Substring(0, sep);
        string path = message.Substring(sep + 1);
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

        try
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (tex.LoadImage(File.ReadAllBytes(path)))
            {
                _iconCache[key] = tex;
                if (_state == AppState.Home) RenderHomePage();
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning("[Accueil] Icône illisible : " + ex.Message);
        }
    }

    private void OnAppClicked(int slot)
    {
        int index = _appPage * AppsPerPage + slot;
        if (index < 0 || index >= _apps.Count) return;

        AppEntry app = _apps[index];
        Debug.Log("[Accueil] Ouverture de " + app.Key);
        if (AppStream.IsConnected)
        {
            ShowAppView(app);
        }
        else if (_virtualDisplayUnavailable)
        {
            // ADB par réseau désactivé (téléphone redémarré...) : on ne quitte pas le casque par surprise.
            // Premier appui = explication ; second appui sur la même application = ouverture à plat.
            if (_flatLaunchConfirm == app.Key && Time.unscaledTime < _flatLaunchConfirmUntil)
            {
                _flatLaunchConfirm = null;
                if (!AndroidLauncher.Launch(app)) _homeStatus.text = "Impossible d'ouvrir " + app.name + ".";
            }
            else
            {
                _flatLaunchConfirm = app.Key;
                _flatLaunchConfirmUntil = Time.unscaledTime + 8f;
                _homeStatus.text = (AppStream.ServerDetail == "wifi"
                                       ? "Affichage VR inactif : connectez le téléphone au Wi-Fi. "
                                       : "Affichage VR inactif : relancez tools/start-vr-server.sh depuis le PC. ")
                                 + "Appuyez encore pour ouvrir " + app.name + " hors du casque.";
            }
        }
        else
        {
            _homeStatus.text = "Affichage VR en cours de démarrage : réessayez dans quelques secondes.";
        }
    }

    private bool _virtualDisplayUnavailable;
    private string _flatLaunchConfirm;
    private float _flatLaunchConfirmUntil;
    private string _virtualDisplayStatus = "";

    private string VirtualDisplayStatusText()
    {
        if (AppStream.IsConnected) return "affichage VR actif";
        switch (AppStream.ServerStatus)
        {
            case "waiting-auth": return "ACCEPTEZ « Autoriser le débogage » sur l'écran du téléphone (toujours autoriser)";
            case "refused":
                switch (AppStream.ServerDetail)
                {
                    case "wifi": return "affichage VR inactif : connectez le Wi-Fi (et acceptez le débogage sans fil sur ce réseau)";
                    case "key": return "affichage VR inactif : autorisation ADB perdue (relancez tools/start-vr-server.sh depuis le PC)";
                    default: return "affichage VR inactif (lancez tools/start-vr-server.sh depuis le PC)";
                }
            case "error": return "affichage VR indisponible";
            default: return "affichage VR en cours de démarrage";
        }
    }

    /// <summary>
    /// Maintient la liaison avec le service d'écran virtuel : reconnexion, et redémarrage du service
    /// via le démon ADB du téléphone quand il a été tué (débranchement USB, redémarrage d'ADB).
    /// </summary>
    private IEnumerator KeepVirtualDisplayAlive()
    {
        float nextStart = 0f;
        var wait = new WaitForSecondsRealtime(2f);
        while (true)
        {
            if (!AppStream.IsConnected)
            {
                AppStream.Connect();
                yield return wait;

                if (!AppStream.IsConnected && !AppStream.ServerRunning && Time.unscaledTime >= nextStart)
                {
                    AppStream.StartServer();
                    nextStart = Time.unscaledTime + 6f;
                }
            }
            else
            {
                yield return wait;
            }

            string status = (AppStream.IsConnected ? "ok:" : "ko:") + AppStream.ServerStatus + ":" + AppStream.ServerDetail;
            _virtualDisplayUnavailable = !AppStream.IsConnected && AppStream.ServerStatus == "refused";
            if (status != _virtualDisplayStatus)
            {
                _virtualDisplayStatus = status;
                if (_state == AppState.Home) RenderHomePage();
            }
        }
    }

    #endregion

    #region APPLICATION DANS LE CASQUE (ÉCRAN VIRTUEL)

    private void BuildAppViewUI()
    {
        _appCanvas = VRUI.CreateCanvas("AppView", new Vector2(1600, 1090), 0.0015f);
        Transform root = _appCanvas.transform;

        VRUI.Fill(VRUI.CreateImage("Background", root, 0, 0, 1600, 1090, new Color(0.03f, 0.03f, 0.05f, 0.96f)).rectTransform);
        _appTitle = VRUI.CreateText("Title", root, 30, 6, 900, 48, "", 30, TextAnchor.MiddleLeft, Color.white);
        _appHint = VRUI.CreateText("Hint", root, 700, 6, 870, 48, "", 24, TextAnchor.MiddleRight, new Color(0.7f, 0.75f, 0.85f));

        // Écran de l'application : paysage (16:9) ou portrait (9:16), un seul visible à la fois
        _appScreenLandscape = CreateAppScreen(root, 0, 60, 1600, 900, out _appImageLandscape);
        _appScreenPortrait = CreateAppScreen(root, (1600 - 506) * 0.5f, 60, 506, 900, out _appImagePortrait);

        const float y = 975, h = 100, w = 245, step = 259, x0 = 30;
        Track(VRUI.CreateButton(root, x0 + step * 0, y, w, h, "<  Retour", 32, () => AppStream.Key(4)));
        Track(VRUI.CreateButton(root, x0 + step * 1, y, w, h, "Défiler haut", 30, () => AppStream.Swipe(-1)));
        Track(VRUI.CreateButton(root, x0 + step * 2, y, w, h, "Défiler bas", 30, () => AppStream.Swipe(1)));
        _orientationButton = Track(VRUI.CreateButton(root, x0 + step * 3, y, w, h, "Portrait", 30, ToggleAppOrientation));
        Track(VRUI.CreateButton(root, x0 + step * 4, y, w, h, "Recentrer", 30, RecenterView));
        var menu = Track(VRUI.CreateButton(root, x0 + step * 5, y, w, h, "Menu VR", 32, ShowHome));
        menu.Normal = new Color(0.12f, 0.35f, 0.45f, 0.95f);
        menu.Background.color = menu.Normal;

        _appCanvas.gameObject.SetActive(false);
    }

    /// <summary>Zone d'affichage de l'application : image + cible du regard (sans surbrillance ni clic par fixation).</summary>
    private GazeButton CreateAppScreen(Transform root, float x, float y, float w, float h, out RawImage image)
    {
        var rt = VRUI.CreateRect("Screen", root, x, y, w, h);
        image = rt.gameObject.AddComponent<RawImage>();
        image.raycastTarget = false;
        image.color = Color.black;
        image.uvRect = new Rect(0f, 1f, 1f, -1f); // l'image Android commence par la ligne du haut
        return Track(new GazeButton { Rect = rt, AllowDwell = false });
    }

    private GazeButton ActiveAppScreen => _appPortrait ? _appScreenPortrait : _appScreenLandscape;
    private int AppWidth => _appPortrait ? AppShortSide : AppLongSide;
    private int AppHeight => _appPortrait ? AppLongSide : AppShortSide;

    private void ShowAppView(AppEntry app)
    {
        _state = AppState.AppView;
        _currentApp = app;
        _appStreamLost = false;
        _appTouching = false;
        HideControls();
        ApplyFormat();
        _homeCanvas.gameObject.SetActive(false);
        _libraryCanvas.gameObject.SetActive(false);
        _appCanvas.gameObject.SetActive(true);
        PlaceInFront(_appCanvas.transform, 2.4f, 0f);

        _appTitle.text = app.name;
        _appHint.text = "Visez puis appuyez = toucher · maintenez et bougez la tête = glisser";
        ApplyAppOrientation();
        _appImageLandscape.color = _appImagePortrait.color = Color.black;
        AppStream.StartApp(AppWidth, AppHeight, app.Key);
    }

    private void ApplyAppOrientation()
    {
        _appScreenLandscape.Rect.gameObject.SetActive(!_appPortrait);
        _appScreenPortrait.Rect.gameObject.SetActive(_appPortrait);
        _orientationButton.SetLabel(_appPortrait ? "Paysage" : "Portrait");
    }

    private void ToggleAppOrientation()
    {
        _appPortrait = !_appPortrait;
        ApplyAppOrientation();
        AppStream.Resize(AppWidth, AppHeight);
    }

    private void UpdateAppView()
    {
        if (AppStream.UpdateTexture(ref _appTexture))
        {
            // N'affiche l'image que si elle correspond à l'orientation demandée (évite une image étirée)
            bool portraitFrame = _appTexture.height > _appTexture.width;
            RawImage target = portraitFrame ? _appImagePortrait : _appImageLandscape;
            target.texture = _appTexture;
            target.color = Color.white;
        }

        // Liaison perdue (débranchement USB...) : le service est relancé automatiquement, puis l'application rouverte
        bool connected = AppStream.IsConnected;
        if (!connected && !_appStreamLost)
        {
            _appStreamLost = true;
            _appHint.text = "Affichage VR interrompu, reconnexion en cours...";
        }
        else if (connected && _appStreamLost && _currentApp != null)
        {
            _appStreamLost = false;
            _appHint.text = "Visez puis appuyez = toucher · maintenez et bougez la tête = glisser";
            AppStream.StartApp(AppWidth, AppHeight, _currentApp.Key);
        }
    }

    /// <summary>
    /// Transforme l'appui du bouton du casque en toucher sur l'écran de l'application :
    /// appui = doigt posé à l'endroit visé, mouvement de tête = glissement, relâchement = doigt levé.
    /// Retourne true si l'appui a été consommé.
    /// </summary>
    private bool HandleAppTouch(bool down, bool up)
    {
        GazeButton screen = ActiveAppScreen;
        bool onScreen = _gaze.Hovered == screen;
        Vector2 pos = _appTouchPos;
        if (onScreen)
        {
            Vector2 local = _gaze.HoverLocal;
            pos = new Vector2(local.x * AppWidth, (1f - local.y) * AppHeight);
        }

        if (!_appTouching)
        {
            if (!down || !onScreen) return false;
            _appTouching = true;
            _appTouchPos = pos;
            AppStream.Touch(0, pos.x, pos.y);
            return true;
        }

        if (up)
        {
            _appTouching = false;
            AppStream.Touch(1, _appTouchPos.x, _appTouchPos.y);
            return true;
        }

        if (onScreen && (pos - _appTouchPos).sqrMagnitude > 4f)
        {
            _appTouchPos = pos;
            AppStream.Touch(2, pos.x, pos.y);
        }
        return true;
    }

    #endregion

    #region INTERFACE (suite)

    private IEnumerator PermissionThenRefresh()
    {
        yield return RequestGalleryPermission();
        RefreshLibrary();
    }

    private void BuildControlsUI()
    {
        _controlsCanvas = VRUI.CreateCanvas("PlayerControls", new Vector2(1600, 560), 0.0013f);
        Transform root = _controlsCanvas.transform;

        VRUI.Fill(VRUI.CreateImage("Background", root, 0, 0, 1600, 560, new Color(0.06f, 0.07f, 0.10f, 0.88f)).rectTransform);
        _videoTitle = VRUI.CreateText("Title", root, 30, 15, 1540, 55, "", 34, TextAnchor.MiddleLeft, Color.white);

        // Barre de progression cliquable
        var progress = Track(VRUI.CreateButton(root, 30, 85, 1540, 36, "", 20, null));
        progress.Normal = new Color(0.25f, 0.27f, 0.32f, 1f);
        progress.Hover = new Color(0.32f, 0.35f, 0.42f, 1f);
        progress.Background.color = progress.Normal;
        progress.AllowDwell = false;
        progress.OnClick = pos =>
        {
            if (_videoPlayer.isPrepared && _videoPlayer.length > 0) Seek(pos.x * _videoPlayer.length);
        };
        _progressFill = VRUI.CreateImage("Fill", progress.Rect, 0, 0, 1540, 36, new Color(0.2f, 0.6f, 1f, 1f));
        _progressFill.type = Image.Type.Filled;
        _progressFill.fillMethod = Image.FillMethod.Horizontal;
        // Un sprite est requis pour le remplissage partiel
        _progressFill.sprite = Sprite.Create(Texture2D.whiteTexture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f));
        _progressFill.fillAmount = 0f;

        _timeLabel = VRUI.CreateText("Time", root, 30, 125, 1540, 45, "", 28, TextAnchor.MiddleCenter, Color.white);

        // Ligne 1 : transport
        const float y1 = 185, y2 = 305, h = 105, w = 245, step = 259, x0 = 30;
        Track(VRUI.CreateButton(root, x0 + step * 0, y1, w, h, "|<  Préc.", 32, PreviousVideo));
        Track(VRUI.CreateButton(root, x0 + step * 1, y1, w, h, "<<  -10 s", 32, () => Seek(_videoPlayer.time - 10)));
        _playPauseButton = Track(VRUI.CreateButton(root, x0 + step * 2, y1, w, h, "Pause", 36, TogglePlayPause));
        _playPauseButton.Normal = new Color(0.10f, 0.35f, 0.60f, 0.95f);
        _playPauseButton.Background.color = _playPauseButton.Normal;
        Track(VRUI.CreateButton(root, x0 + step * 3, y1, w, h, "+10 s  >>", 32, () => Seek(_videoPlayer.time + 10)));
        Track(VRUI.CreateButton(root, x0 + step * 4, y1, w, h, "Suiv.  >|", 32, () => PlayNeighbour(1)));
        Track(VRUI.CreateButton(root, x0 + step * 5, y1, w, h, "Stop", 32, StopPlayback));

        // Ligne 2 : bibliothèque, volume, options
        Track(VRUI.CreateButton(root, x0 + step * 0, y2, w, h, "Vidéos", 32, () => { StopVideo(); ShowLibrary(); }));
        Track(VRUI.CreateButton(root, x0 + step * 1, y2, w, h, "Vol -", 32, () => ChangeVolume(-1)));
        Track(VRUI.CreateButton(root, x0 + step * 2, y2, w, h, "Vol +", 32, () => ChangeVolume(1)));
        Track(VRUI.CreateButton(root, x0 + step * 3, y2, w, h, "Format", 32, CycleFormat));
        _loopButton = Track(VRUI.CreateButton(root, x0 + step * 4, y2, w, h, "Boucle : non", 30, ToggleLoop));
        Track(VRUI.CreateButton(root, x0 + step * 5, y2, w, h, "Recentrer", 30, RecenterView));

        _infoLabel = VRUI.CreateText("Info", root, 30, 425, 1540, 115, "", 28, TextAnchor.MiddleCenter,
                                     new Color(0.75f, 0.8f, 0.9f));

        _controlsCanvas.gameObject.SetActive(false);
    }

    private void ShowControls()
    {
        if (!_controlsCanvas.gameObject.activeSelf)
        {
            _controlsCanvas.gameObject.SetActive(true);
            PlaceInFront(_controlsCanvas.transform, 2.0f, -0.8f);
        }
        _controlsHideAt = Time.unscaledTime + controlsAutoHide;
    }

    private void HideControls()
    {
        _controlsCanvas.gameObject.SetActive(false);
    }

    private void UpdatePlayerUI()
    {
        if (!_controlsCanvas.gameObject.activeSelf) return;

        bool prepared = _videoPlayer.isPrepared;
        double length = prepared ? _videoPlayer.length : 0;
        double time = prepared ? _videoPlayer.time : 0;

        _progressFill.fillAmount = length > 0 ? (float)(time / length) : 0f;
        _timeLabel.text = length > 0 ? $"{FormatTime(time)} / {FormatTime(length)}" : "";
        _playPauseButton.SetLabel(_videoPlayer.isPlaying ? "Pause" : "Lecture");

        string volume = _volumePercent >= 0 ? $"Volume {_volumePercent} %" : "";
        string info = $"Format : {FormatNames[(int)_format]}    {volume}";
        _infoLabel.text = string.IsNullOrEmpty(_playerMessage)
            ? info + "\nAppui hors bouton : ramène l'image devant vous · X : retour aux vidéos"
            : _playerMessage;

        // Masquage automatique pendant la lecture, sauf si l'utilisateur regarde les commandes
        bool lookingAtControls = _gaze.Hovered != null && _gaze.Hovered.Rect.IsChildOf(_controlsCanvas.transform);
        if (lookingAtControls) _controlsHideAt = Time.unscaledTime + controlsAutoHide;
        if (_videoPlayer.isPlaying && string.IsNullOrEmpty(_playerMessage) && Time.unscaledTime > _controlsHideAt)
        {
            HideControls();
        }
    }

    #endregion
}
