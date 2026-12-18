using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace Q4DDroneCamera
{
    public enum DroneCameraPreset
    {
        Custom,
        MilitaryEO,
        LowBitrateDatalink,
        AnalogVHS,
        NightFLIR_Green,
        Thermal_WHOT,
        CleanHD
    }

    public enum DatalinkSignalMode
    {
        LaunchPoint,
        DatalinkNetwork
    }

    public enum MenuLanguage
    {
        English,
        Russian
    }

    // =========================================================================
    // 100% Native GPU URP RenderGraph Pass
    // Runs on the REAL Camera.main at RenderPassEvent 490 (strictly AFTER grass,
    // terrain, trees, clouds, transparents — and strictly BEFORE Physical HMD
    // at 500, cockpitCamRender, and ScreenSpaceOverlay HUD/minimap!).
    // =========================================================================
    internal sealed class Q4DSensorRenderPass : ScriptableRenderPass
    {
        private RTHandle _heldFrameRT;
        private int _heldW;
        private int _heldH;
        private GraphicsFormat _heldFormat;
        private bool _hasHeldFrame;
        private bool _errorLogged;

        public bool UsePixelation;
        public float ResolutionScale = 0.35f;
        public bool PointFilter = true;
        public bool UseFrameHold;
        public bool CaptureThisFrame = true;
        public int LastWidth { get; private set; }
        public int LastHeight { get; private set; }

        public Q4DSensorRenderPass()
        {
            // HUDUnifiedGlowFeature runs at 500 (AfterRenderingTransparents).
            // Running at 490 keeps 100% of grass/details/clouds AND keeps HMD, cockpit, and HUD razor-sharp!
            renderPassEvent = (RenderPassEvent)490;
        }

        public void ResetHeldFrame()
        {
            _hasHeldFrame = false;
        }

        public void Dispose()
        {
            _heldFrameRT?.Release();
            _heldFrameRT = null;
            _heldW = 0;
            _heldH = 0;
            _hasHeldFrame = false;
        }

        private void EnsureHeldRT(int w, int h, GraphicsFormat fmt)
        {
            if (_heldFrameRT != null && _heldW == w && _heldH == h && _heldFormat == fmt)
                return;

            _heldFrameRT?.Release();
            _heldW = w;
            _heldH = h;
            _heldFormat = fmt;
            _heldFrameRT = RTHandles.Alloc(
                w, h,
                format: fmt,
                filterMode: FilterMode.Point,
                wrapMode: TextureWrapMode.Clamp,
                name: "Q4D_HeldFrameRT");
            _hasHeldFrame = false;
        }

        public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
        {
            try
            {
                var resourceData = frameData.Get<UniversalResourceData>();
                if (resourceData == null || resourceData.isActiveTargetBackBuffer) return;

                TextureHandle activeColor = resourceData.activeColorTexture;
                if (!activeColor.IsValid()) return;

                var srcDesc = renderGraph.GetTextureDesc(activeColor);
                int srcW = srcDesc.width > 0 ? srcDesc.width : Screen.width;
                int srcH = srcDesc.height > 0 ? srcDesc.height : Screen.height;

                float scale = UsePixelation ? Mathf.Clamp(ResolutionScale, 0.08f, 1.0f) : 1.0f;
                int targetW = Mathf.Clamp(Mathf.RoundToInt(srcW * scale), 64, srcW);
                int targetH = Mathf.Clamp(Mathf.RoundToInt(srcH * scale), 36, srcH);
                LastWidth = targetW;
                LastHeight = targetH;

                var upFilter = (UsePixelation && PointFilter)
                    ? RenderGraphUtils.BlitFilterMode.ClampNearest
                    : RenderGraphUtils.BlitFilterMode.ClampBilinear;

                if (UseFrameHold)
                {
                    EnsureHeldRT(targetW, targetH, srcDesc.format);
                    TextureHandle held = renderGraph.ImportTexture(_heldFrameRT);

                    if (!_hasHeldFrame || CaptureThisFrame)
                    {
                        RenderGraphUtils.AddBlitPass(
                            renderGraph, activeColor, held,
                            Vector2.one, Vector2.zero, 0, 0, -1, 0, 0, 1,
                            RenderGraphUtils.BlitFilterMode.ClampBilinear,
                            "Q4D_CaptureFrame");
                        _hasHeldFrame = true;
                    }

                    RenderGraphUtils.AddBlitPass(
                        renderGraph, held, activeColor,
                        Vector2.one, Vector2.zero, 0, 0, -1, 0, 0, 1,
                        upFilter,
                        "Q4D_PresentHeldFrame");
                }
                else if (UsePixelation && (targetW < srcW || targetH < srcH))
                {
                    var lowDesc = srcDesc;
                    lowDesc.sizeMode = TextureSizeMode.Explicit;
                    lowDesc.width = targetW;
                    lowDesc.height = targetH;
                    lowDesc.msaaSamples = MSAASamples.None;
                    lowDesc.bindTextureMS = false;
                    lowDesc.clearBuffer = false;
                    lowDesc.name = "Q4D_PixelatedTemp";

                    TextureHandle lowRes = renderGraph.CreateTexture(lowDesc);

                    RenderGraphUtils.AddBlitPass(
                        renderGraph, activeColor, lowRes,
                        Vector2.one, Vector2.zero, 0, 0, -1, 0, 0, 1,
                        RenderGraphUtils.BlitFilterMode.ClampBilinear,
                        "Q4D_Downsample");

                    RenderGraphUtils.AddBlitPass(
                        renderGraph, lowRes, activeColor,
                        Vector2.one, Vector2.zero, 0, 0, -1, 0, 0, 1,
                        upFilter,
                        "Q4D_Upsample");
                }
            }
            catch (Exception ex)
            {
                if (!_errorLogged)
                {
                    _errorLogged = true;
                    Q4DDroneCameraPlugin.Instance?.LogWarning("RenderGraph pass error: " + ex);
                }
            }
        }
    }

    [BepInPlugin("com.necoarc1.q4ddronecamera", "Q-4D Drone Camera Realism", "1.0.0")]
    public class Q4DDroneCameraPlugin : BaseUnityPlugin
    {
        internal static Q4DDroneCameraPlugin Instance;

        // 01. General
        private ConfigEntry<bool> _enabled;
        private ConfigEntry<MenuLanguage> _language;
        private ConfigEntry<KeyboardShortcut> _menuToggleKey;
        private ConfigEntry<DroneCameraPreset> _preset;
        private ConfigEntry<bool> _unlock360Camera;
        private ConfigEntry<bool> _onlyFirstPerson;

        // 02. Sensor & FPS
        private ConfigEntry<bool> _enablePixelation;
        private ConfigEntry<float> _resolutionScale;
        private ConfigEntry<bool> _pointFilterPixelation;
        private ConfigEntry<bool> _enableFpsLimit;
        private ConfigEntry<int> _targetFps;

        // 03. Color Grading (100% GPU via URP Volume: ColorAdjustments + ColorLookup 2D LUT)
        private ConfigEntry<bool> _enableColorGrading;
        private ConfigEntry<float> _saturation;
        private ConfigEntry<float> _contrast;
        private ConfigEntry<float> _brightness;
        private ConfigEntry<bool> _enableColorLevels;
        private ConfigEntry<int> _colorLevels;
        private ConfigEntry<Color> _colorTint;
        private ConfigEntry<bool> _invertColors;

        // 04. Datalink Signal
        private ConfigEntry<bool> _enableDynamicSignal;
        private ConfigEntry<DatalinkSignalMode> _signalMode;
        private ConfigEntry<float> _datalinkMaxRangeKm;
        private ConfigEntry<bool> _freezeOnSignalLoss;
        private ConfigEntry<float> _signalDegradationStrength;

        // 05. Overlay & Optics
        private ConfigEntry<bool> _enableScanlines;
        private ConfigEntry<bool> _enableNoise;
        private ConfigEntry<bool> _enableGlitches;
        private ConfigEntry<bool> _enableVignette;
        private ConfigEntry<bool> _showOpticsFrame;
        private ConfigEntry<float> _effectIntensity;
        private ConfigEntry<bool> _showTelemetry;
        private ConfigEntry<bool> _showRecIndicator;

        // 06. Audio
        private ConfigEntry<bool> _servoSoundEnabled;
        private ConfigEntry<float> _servoVolume;
        private ConfigEntry<float> _servoSensitivity;

        private bool _applyingPreset;
        private Harmony _harmony;
        private FieldInfo _aircraftSelectionMenuField;

        // 100% GPU URP RenderGraph pass + URP Volume (ColorAdjustments + ColorLookup LUT)
        private Q4DSensorRenderPass _renderPass;
        private GameObject _volumeObj;
        private Volume _urpVolume;
        private VolumeProfile _urpProfile;
        private ColorAdjustments _colorAdjustments;
        private ColorLookup _colorLookup;
        private Texture2D _lutTex;
        private int _lutBuiltSize;
        private int _lutBuiltLevels = -1;
        private bool _lutBuiltInvert;
        private float _frameTimer;

        // Procedural overlay textures (pure transparent effects on sortingOrder = -500, NEVER opaque!)
        private Texture2D _scanlineTex;
        private Texture2D _noiseTex;
        private Texture2D _vignetteTex;
        private Texture2D _barTex;
        private Texture2D _solidWhiteTex;
        private GUIStyle _hudStyle;
        private GUIStyle _recStyle;
        private GUIStyle _lostTitleStyle;
        private GUIStyle _lostSubStyle;

        // Custom minimalist F7 menu state & styles
        private bool _menuOpen;
        private int _activeTab;
        private Rect _menuRect = new Rect(60f, 80f, 450f, 540f);
        private Vector2 _scrollPos;
        private bool _menuStylesInit;
        private Texture2D _uiBgTex;
        private Texture2D _uiAccentTex;
        private Texture2D _uiBtnTex;
        private Texture2D _uiBtnHoverTex;
        private Texture2D _uiOffTex;
        private Texture2D _uiSwatchTex;
        private Texture2D _uiInputTex;
        private GUIStyle _winStyle;
        private GUIStyle _titleStyle;
        private GUIStyle _sectionStyle;
        private GUIStyle _labelStyle;
        private GUIStyle _valueStyle;
        private GUIStyle _inputStyle;
        private GUIStyle _tabStyle;
        private GUIStyle _tabActiveStyle;
        private GUIStyle _pillOnStyle;
        private GUIStyle _pillOffStyle;
        private GUIStyle _btnStyle;
        private GUIStyle _presetStyle;
        private GUIStyle _presetActiveStyle;
        private readonly Dictionary<string, string> _editBuffers = new Dictionary<string, string>();
        private readonly Dictionary<string, float> _lastRenderedFloats = new Dictionary<string, float>();
        private readonly Dictionary<string, int> _lastRenderedInts = new Dictionary<string, int>();

        // Transparent overlay Canvas (sortingOrder = -500 -> BEHIND ScreenSpaceOverlay HUD & minimap)
        private GameObject _canvasObj;
        private Canvas _overlayCanvas;
        private RawImage _noiseImg;
        private RawImage _scanlineImg;
        private RawImage _glitchImg;
        private RawImage _vignetteImg;
        private GameObject _opticsFrameGroup;
        private readonly List<RawImage> _opticsFrameParts = new List<RawImage>();

        // Gimbal servo + end-stop audio
        private AudioSource _servoSource;
        private AudioSource _tickSource;
        private AudioClip _servoClip;
        private AudioClip _endStopClip;
        private bool _wasAtTiltLimit;

        // Runtime aircraft & signal state
        private bool _inQ4D;
        private bool _effectActive;
        private Aircraft _currentAircraft;
        private Transform _aircraftTransform;
        private Vector3 _originRefPos;
        private bool _hasOriginRef;
        private float _signalQuality = 1f;
        private float _signalScanTimer;
        private float _cachedRelaySignal = 1f;
        private string _activeRelayName = "BASE";
        private float _jamPenalty;
        private bool _signalLostFrozen;
        private Aircraft _jamHookedAircraft;

        private Quaternion _prevLocalCamRot;
        private bool _hasPrevRot;
        private float _smoothedAngVel;
        private float _noiseTimer;
        private float _noiseOffsetX;
        private float _noiseOffsetY;
        private float _glitchTimer;
        private float _glitchY;
        private float _glitchH;
        private float _glitchAlpha;
        private float _azDeg;
        private float _elDeg;
        private readonly System.Random _rng = new System.Random();

        internal void LogWarning(string msg) => Logger.LogWarning(msg);

        private void Awake()
        {
            Instance = this;

            // 01. General
            _enabled = Config.Bind("01. General", "Enabled", true, "Enable Q-4D drone camera visual & audio effects.");
            _language = Config.Bind("01. General", "Language", MenuLanguage.English, "Settings menu interface language (English / Russian).");
            _menuToggleKey = Config.Bind("01. General", "MenuToggleKey", new KeyboardShortcut(KeyCode.F7), "Hotkey to open/close the Q-4D Drone Camera settings menu.");
            _preset = Config.Bind("01. General", "Preset", DroneCameraPreset.Custom, "Quick visual preset (Custom = manual).");
            _unlock360Camera = Config.Bind("01. General", "Unlock360Camera", true, "Unlock full 360-degree horizontal and +-88-degree vertical camera rotation on Q-4D.");
            _onlyFirstPerson = Config.Bind("01. General", "OnlyFirstPerson", false, "Only apply effect in cockpit/drone camera view (CameraCockpitState).");

            // 02. Sensor & FPS
            _enablePixelation = Config.Bind("02. Sensor & FPS", "EnablePixelation", false, "Enable GPU resolution reduction / pixelation.");
            _resolutionScale = Config.Bind("02. Sensor & FPS", "ResolutionScale", 0.35f, new ConfigDescription("Sensor resolution scale (8% to 100%; lower = stronger pixelation).", new AcceptableValueRange<float>(0.08f, 1.0f)));
            _pointFilterPixelation = Config.Bind("02. Sensor & FPS", "PointFilterPixelation", true, "Use crisp pixel blocks (Point filter) instead of blurry scaling (Bilinear).");
            _enableFpsLimit = Config.Bind("02. Sensor & FPS", "EnableFpsLimit", false, "Enable GPU drone camera FPS cap.");
            _targetFps = Config.Bind("02. Sensor & FPS", "TargetFPS", 24, new ConfigDescription("Drone camera feed FPS cap (0 = unlimited).", new AcceptableValueRange<int>(0, 60)));

            // 03. Color Grading
            _enableColorGrading = Config.Bind("03. Color Grading", "EnableColorGrading", true, "Enable GPU saturation, contrast, brightness, tint, and invert.");
            _saturation = Config.Bind("03. Color Grading", "Saturation", 0.70f, new ConfigDescription("Color saturation (0 = grayscale, 1 = normal, 1.5 = vivid).", new AcceptableValueRange<float>(0f, 1.5f)));
            _contrast = Config.Bind("03. Color Grading", "Contrast", 1.08f, new ConfigDescription("Image contrast.", new AcceptableValueRange<float>(0.5f, 2.0f)));
            _brightness = Config.Bind("03. Color Grading", "Brightness", 0.0f, new ConfigDescription("Image brightness offset (exposure).", new AcceptableValueRange<float>(-0.4f, 0.4f)));
            _enableColorLevels = Config.Bind("03. Color Grading", "EnableColorLevels", false, "Enable GPU color depth reduction / posterization (2D LUT).");
            _colorLevels = Config.Bind("03. Color Grading", "ColorLevels", 32, new ConfigDescription("Color levels per RGB channel (256 = off, 4-32 = strong banding).", new AcceptableValueRange<int>(2, 256)));
            _colorTint = Config.Bind("03. Color Grading", "ColorTint", new Color(0.88f, 1.0f, 0.90f, 1.0f), "Color grading tint multiplier.");
            _invertColors = Config.Bind("03. Color Grading", "InvertColors", false, "Invert image colors via GPU LUT (BHOT thermal style).");

            // 04. Datalink Signal
            _enableDynamicSignal = Config.Bind("04. Datalink Signal", "EnableDynamicSignal", true, "Simulate datalink signal degradation from distance, low altitude, terrain, and high G-loads.");
            _signalMode = Config.Bind("04. Datalink Signal", "SignalMode", DatalinkSignalMode.DatalinkNetwork, "LaunchPoint = distance from spawn; DatalinkNetwork = friendly airbases/AWACS/relays + terrain LOS + EW jamming.");
            _datalinkMaxRangeKm = Config.Bind("04. Datalink Signal", "DatalinkMaxRangeKm", 55f, new ConfigDescription("Maximum datalink range (km) in DatalinkNetwork mode.", new AcceptableValueRange<float>(15f, 120f)));
            _freezeOnSignalLoss = Config.Bind("04. Datalink Signal", "FreezeOnSignalLoss", true, "When signal drops to 0%, freeze the camera image until the drone crashes or you press Eject.");
            _signalDegradationStrength = Config.Bind("04. Datalink Signal", "DegradationStrength", 1.0f, new ConfigDescription("How strongly weak signal increases noise, glitches, and packet loss.", new AcceptableValueRange<float>(0f, 2f)));

            // 05. Overlay & Optics
            _enableScanlines = Config.Bind("05. Overlay & Optics", "EnableScanlines", true, "Enable horizontal CRT/EO scanlines.");
            _enableNoise = Config.Bind("05. Overlay & Optics", "EnableNoise", true, "Enable dynamic digital sensor grain/noise.");
            _enableGlitches = Config.Bind("05. Overlay & Optics", "EnableGlitches", true, "Enable occasional datalink interference bars.");
            _enableVignette = Config.Bind("05. Overlay & Optics", "EnableVignette", true, "Enable optical lens vignette.");
            _showOpticsFrame = Config.Bind("05. Overlay & Optics", "ShowOpticsFrame", true, "Show subtle EO-camera corner viewfinder brackets.");
            _effectIntensity = Config.Bind("05. Overlay & Optics", "EffectIntensity", 1.0f, new ConfigDescription("Overall intensity of enabled overlay effects.", new AcceptableValueRange<float>(0f, 2f)));
            _showTelemetry = Config.Bind("05. Overlay & Optics", "ShowDatalinkOverlay", true, "Show Q-4D EO/DATALINK corner telemetry stamp.");
            _showRecIndicator = Config.Bind("05. Overlay & Optics", "ShowRecIndicator", true, "Show blinking REC indicator in telemetry.");

            // 06. Audio
            _servoSoundEnabled = Config.Bind("06. Audio", "ServoSoundEnabled", true, "Play camera gimbal servo & end-stop sound when moving the camera on Q-4D.");
            _servoVolume = Config.Bind("06. Audio", "ServoVolume", 0.35f, new ConfigDescription("Maximum volume of camera gimbal servo sound.", new AcceptableValueRange<float>(0f, 1f)));
            _servoSensitivity = Config.Bind("06. Audio", "ServoSensitivity", 1.0f, new ConfigDescription("Sensitivity of servo sound to camera rotation speed.", new AcceptableValueRange<float>(0.2f, 3f)));

            _preset.SettingChanged += OnPresetChanged;
            HookManualSettingChanges();

            _aircraftSelectionMenuField = typeof(GameplayUI).GetField("aircraftSelectionMenu", BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance);

            BuildProceduralTextures();
            BuildUrpGpuVolume();
            BuildWorldOverlayCanvas();
            BuildServoAudio();

            _renderPass = new Q4DSensorRenderPass();
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;

            _harmony = new Harmony("com.necoarc1.q4ddronecamera");
            var updateState = typeof(CameraCockpitState).GetMethod("UpdateState", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (updateState != null)
            {
                _harmony.Patch(updateState, transpiler: new HarmonyMethod(typeof(Q4DDroneCameraPlugin), nameof(CockpitCamera360Transpiler)));
                Logger.LogInfo("Q-4D 360-degree cockpit camera patch applied.");
            }

            Logger.LogInfo("Q-4D Drone Camera Realism 1.0.0 by necoarc1 loaded!");
        }

        // =====================================================================
        // 100% GPU URP Volume (ColorAdjustments + 2D Strip LUT ColorLookup)
        // =====================================================================
        private void BuildUrpGpuVolume()
        {
            try
            {
                _volumeObj = new GameObject("Q4D_GPUColorVolume");
                DontDestroyOnLoad(_volumeObj);
                _urpVolume = _volumeObj.AddComponent<Volume>();
                _urpVolume.isGlobal = true;
                _urpVolume.priority = 100000f;
                _urpVolume.weight = 0f;

                _urpProfile = ScriptableObject.CreateInstance<VolumeProfile>();

                _colorAdjustments = _urpProfile.Add<ColorAdjustments>(true);
                _colorAdjustments.active = true;
                _colorAdjustments.saturation.overrideState = true;
                _colorAdjustments.contrast.overrideState = true;
                _colorAdjustments.postExposure.overrideState = true;
                _colorAdjustments.colorFilter.overrideState = true;

                _colorLookup = _urpProfile.Add<ColorLookup>(true);
                _colorLookup.active = false;
                _colorLookup.texture.overrideState = true;
                _colorLookup.contribution.overrideState = true;

                _urpVolume.profile = _urpProfile;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("URP GPU Volume init failed: " + ex);
            }
        }

        private void SyncVolumeLayer(Camera mainCam)
        {
            if (_volumeObj == null || _urpVolume == null) return;
            try
            {
                // Match Nuclear Option's own post-process volume layer & exceed its priority!
                var csm = SceneSingleton<CameraStateManager>.i;
                var gameVol = csm != null ? csm.GetPostProcessVolume() : null;
                if (gameVol != null)
                {
                    if (_volumeObj.layer != gameVol.gameObject.layer)
                        _volumeObj.layer = gameVol.gameObject.layer;
                    float wantPrio = Mathf.Max(100000f, gameVol.priority + 1000f);
                    if (_urpVolume.priority < wantPrio)
                        _urpVolume.priority = wantPrio;
                    return;
                }

                // Fallback: ensure layer is inside mainCam's volumeLayerMask
                if (mainCam != null)
                {
                    var uacd = mainCam.GetUniversalAdditionalCameraData();
                    if (uacd != null)
                    {
                        int mask = uacd.volumeLayerMask.value;
                        if (mask != 0 && (mask & (1 << _volumeObj.layer)) == 0)
                        {
                            for (int l = 0; l < 32; l++)
                            {
                                if ((mask & (1 << l)) != 0)
                                {
                                    _volumeObj.layer = l;
                                    break;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
        }

        private void EnsureColorLookupLut(int levels, bool invert)
        {
            var urpAsset = UniversalRenderPipeline.asset;
            int size = urpAsset != null ? Mathf.Clamp(urpAsset.colorGradingLutSize, 16, 65) : 32;

            if (_lutTex != null && _lutBuiltSize == size && _lutBuiltLevels == levels && _lutBuiltInvert == invert)
                return;

            if (_lutTex != null)
                Destroy(_lutTex);

            int width = size * size;
            int height = size;
            // URP ColorLookup.ValidateLUT() strictly requires non-sRGB (linear: true), height == lutSize, width == lutSize^2
            _lutTex = new Texture2D(width, height, TextureFormat.RGBA32, mipChain: false, linear: true)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = levels < 256 ? FilterMode.Point : FilterMode.Bilinear
            };

            var pixels = new Color[width * height];
            float invSize = 1f / (size - 1f);
            bool posterize = levels < 256;
            float steps = posterize ? (levels - 1f) : 255f;
            float invSteps = posterize ? (1f / steps) : 1f;

            for (int b = 0; b < size; b++)
            {
                float fb = b * invSize;
                for (int g = 0; g < size; g++)
                {
                    float fg = g * invSize;
                    int rowOffset = g * width + b * size;
                    for (int r = 0; r < size; r++)
                    {
                        float fr = r * invSize;

                        float or = invert ? (1f - fr) : fr;
                        float og = invert ? (1f - fg) : fg;
                        float ob = invert ? (1f - fb) : fb;

                        if (posterize)
                        {
                            or = Mathf.Round(or * steps) * invSteps;
                            og = Mathf.Round(og * steps) * invSteps;
                            ob = Mathf.Round(ob * steps) * invSteps;
                        }

                        pixels[rowOffset + r] = new Color(or, og, ob, 1f);
                    }
                }
            }

            _lutTex.SetPixels(pixels);
            _lutTex.Apply(false, false);

            _lutBuiltSize = size;
            _lutBuiltLevels = levels;
            _lutBuiltInvert = invert;
        }

        private void UpdateUrpGpuVolume(Camera mainCam)
        {
            if (_urpVolume == null || _colorAdjustments == null || _colorLookup == null) return;

            bool wantGrade = _effectActive && _enableColorGrading.Value;
            bool wantPosterize = _effectActive && _enableColorLevels.Value && _colorLevels.Value < 256;
            bool wantInvert = wantGrade && _invertColors.Value;
            bool wantLut = wantPosterize || wantInvert;

            bool anyVolume = wantGrade || wantLut;
            _urpVolume.weight = anyVolume ? 1f : 0f;
            if (!anyVolume) return;

            SyncVolumeLayer(mainCam);

            // 1. Native GPU HDR ColorAdjustments (saturation, contrast, brightness, color tint)
            _colorAdjustments.active = wantGrade;
            if (wantGrade)
            {
                _colorAdjustments.saturation.overrideState = true;
                _colorAdjustments.saturation.value = (_saturation.Value - 1f) * 100f;
                _colorAdjustments.contrast.overrideState = true;
                _colorAdjustments.contrast.value = (_contrast.Value - 1f) * 100f;
                // Only override game's auto-exposure when user actually shifts Brightness away from 0
                bool customBright = Mathf.Abs(_brightness.Value) > 0.005f;
                _colorAdjustments.postExposure.overrideState = customBright;
                if (customBright) _colorAdjustments.postExposure.value = _brightness.Value * 4f;
                _colorAdjustments.colorFilter.overrideState = true;
                _colorAdjustments.colorFilter.value = _colorTint.Value;
            }

            // 2. Native GPU 2D Strip LUT ColorLookup (posterization + color inversion)
            _colorLookup.active = wantLut;
            if (wantLut)
            {
                int levels = wantPosterize ? Mathf.Clamp(_colorLevels.Value, 2, 256) : 256;
                EnsureColorLookupLut(levels, wantInvert);
                _colorLookup.texture.value = _lutTex;
                _colorLookup.contribution.value = 1f;
            }
            else
            {
                _colorLookup.contribution.value = 0f;
            }
        }

        // =====================================================================
        // 100% Native GPU RenderGraph hook on REAL Camera.main
        // =====================================================================
        private bool NeedsRenderGraphPass()
        {
            return _signalLostFrozen ||
                   (_enablePixelation.Value && _resolutionScale.Value < 0.995f) ||
                   (_enableFpsLimit.Value && _targetFps.Value > 0);
        }

        private void OnBeginCameraRendering(ScriptableRenderContext ctx, Camera cam)
        {
            if (!_effectActive || _renderPass == null || cam == null) return;

            // ONLY inject on the real main world camera — NEVER on cockpitCamRender, hudOverlayCamera, or TargetCam!
            Camera mainCam = null;
            try { mainCam = SceneSingleton<CameraStateManager>.i?.mainCamera; } catch { }
            if (mainCam == null) mainCam = Camera.main;
            if (cam != mainCam) return;

            if (!NeedsRenderGraphPass()) return;

            var uacd = cam.GetUniversalAdditionalCameraData();
            if (uacd == null || uacd.scriptableRenderer == null) return;

            bool useFpsHold = _signalLostFrozen || (_enableFpsLimit.Value && _targetFps.Value > 0);
            bool captureNow = true;

            if (_signalLostFrozen)
            {
                captureNow = false;
            }
            else if (_enableFpsLimit.Value && _targetFps.Value > 0)
            {
                float weakFactor = _enableDynamicSignal.Value ? (1f - _signalQuality) * _signalDegradationStrength.Value : 0f;
                float effectiveFps = Mathf.Max(5f, _targetFps.Value * (1f - weakFactor * 0.40f));
                float interval = 1f / effectiveFps;
                _frameTimer += Time.unscaledDeltaTime;
                if (_frameTimer >= interval)
                {
                    _frameTimer %= interval;
                    // Occasional packet-loss frame skip when signal is very weak
                    captureNow = !(weakFactor > 0.35f && _rng.NextDouble() < weakFactor * 0.22f);
                }
                else
                {
                    captureNow = false;
                }
            }

            _renderPass.UsePixelation = _enablePixelation.Value;
            _renderPass.ResolutionScale = _resolutionScale.Value;
            _renderPass.PointFilter = _pointFilterPixelation.Value;
            _renderPass.UseFrameHold = useFpsHold;
            _renderPass.CaptureThisFrame = captureNow;

            uacd.scriptableRenderer.EnqueuePass(_renderPass);
        }

        // =====================================================================
        // Presets & Defaults
        // =====================================================================
        private void HookManualSettingChanges()
        {
            void Watch<T>(ConfigEntry<T> entry)
            {
                entry.SettingChanged += (s, e) =>
                {
                    if (!_applyingPreset && _preset.Value != DroneCameraPreset.Custom)
                    {
                        _applyingPreset = true;
                        _preset.Value = DroneCameraPreset.Custom;
                        _applyingPreset = false;
                    }
                };
            }

            Watch(_enablePixelation);
            Watch(_resolutionScale);
            Watch(_pointFilterPixelation);
            Watch(_enableFpsLimit);
            Watch(_targetFps);
            Watch(_enableColorGrading);
            Watch(_saturation);
            Watch(_contrast);
            Watch(_brightness);
            Watch(_enableColorLevels);
            Watch(_colorLevels);
            Watch(_colorTint);
            Watch(_invertColors);
            Watch(_effectIntensity);
        }

        private void ApplyPreset(DroneCameraPreset p)
        {
            if (p == DroneCameraPreset.Custom)
            {
                _preset.Value = DroneCameraPreset.Custom;
                return;
            }

            _applyingPreset = true;
            try
            {
                _preset.Value = p;
                switch (p)
                {
                    case DroneCameraPreset.MilitaryEO:
                        _enablePixelation.Value = true;
                        _enableFpsLimit.Value = true;
                        _enableColorGrading.Value = true;
                        _enableColorLevels.Value = true;
                        _resolutionScale.Value = 0.35f;
                        _pointFilterPixelation.Value = true;
                        _targetFps.Value = 24;
                        _saturation.Value = 0.55f;
                        _contrast.Value = 1.12f;
                        _brightness.Value = -0.02f;
                        _colorLevels.Value = 24;
                        _colorTint.Value = new Color(0.88f, 1.0f, 0.90f, 1.0f);
                        _invertColors.Value = false;
                        _effectIntensity.Value = 0.95f;
                        break;

                    case DroneCameraPreset.LowBitrateDatalink:
                        _enablePixelation.Value = true;
                        _enableFpsLimit.Value = true;
                        _enableColorGrading.Value = true;
                        _enableColorLevels.Value = true;
                        _resolutionScale.Value = 0.18f;
                        _pointFilterPixelation.Value = true;
                        _targetFps.Value = 14;
                        _saturation.Value = 0.40f;
                        _contrast.Value = 1.22f;
                        _brightness.Value = -0.03f;
                        _colorLevels.Value = 12;
                        _colorTint.Value = new Color(0.84f, 0.96f, 0.88f, 1.0f);
                        _invertColors.Value = false;
                        _effectIntensity.Value = 1.35f;
                        break;

                    case DroneCameraPreset.AnalogVHS:
                        _enablePixelation.Value = true;
                        _enableFpsLimit.Value = true;
                        _enableColorGrading.Value = true;
                        _enableColorLevels.Value = true;
                        _resolutionScale.Value = 0.28f;
                        _pointFilterPixelation.Value = false;
                        _targetFps.Value = 25;
                        _saturation.Value = 0.68f;
                        _contrast.Value = 1.08f;
                        _brightness.Value = 0.02f;
                        _colorLevels.Value = 20;
                        _colorTint.Value = new Color(1.04f, 0.98f, 0.86f, 1.0f);
                        _invertColors.Value = false;
                        _effectIntensity.Value = 1.25f;
                        break;

                    case DroneCameraPreset.NightFLIR_Green:
                        _enablePixelation.Value = true;
                        _enableFpsLimit.Value = true;
                        _enableColorGrading.Value = true;
                        _enableColorLevels.Value = true;
                        _resolutionScale.Value = 0.30f;
                        _pointFilterPixelation.Value = true;
                        _targetFps.Value = 24;
                        _saturation.Value = 0.0f;
                        _contrast.Value = 1.38f;
                        _brightness.Value = 0.04f;
                        _colorLevels.Value = 16;
                        _colorTint.Value = new Color(0.28f, 1.0f, 0.38f, 1.0f);
                        _invertColors.Value = false;
                        _effectIntensity.Value = 1.10f;
                        break;

                    case DroneCameraPreset.Thermal_WHOT:
                        _enablePixelation.Value = true;
                        _enableFpsLimit.Value = true;
                        _enableColorGrading.Value = true;
                        _enableColorLevels.Value = true;
                        _resolutionScale.Value = 0.26f;
                        _pointFilterPixelation.Value = true;
                        _targetFps.Value = 20;
                        _saturation.Value = 0.0f;
                        _contrast.Value = 1.55f;
                        _brightness.Value = 0.05f;
                        _colorLevels.Value = 14;
                        _colorTint.Value = new Color(0.95f, 0.98f, 1.0f, 1.0f);
                        _invertColors.Value = false;
                        _effectIntensity.Value = 0.90f;
                        break;

                    case DroneCameraPreset.CleanHD:
                        _enablePixelation.Value = false;
                        _enableFpsLimit.Value = false;
                        _enableColorGrading.Value = false;
                        _enableColorLevels.Value = false;
                        _resolutionScale.Value = 1.0f;
                        _pointFilterPixelation.Value = false;
                        _targetFps.Value = 0;
                        _saturation.Value = 1.0f;
                        _contrast.Value = 1.0f;
                        _brightness.Value = 0.0f;
                        _colorLevels.Value = 256;
                        _colorTint.Value = Color.white;
                        _invertColors.Value = false;
                        _effectIntensity.Value = 0.35f;
                        break;
                }
            }
            finally
            {
                _applyingPreset = false;
            }
        }

        private void OnPresetChanged(object sender, EventArgs e)
        {
            if (_applyingPreset) return;
            ApplyPreset(_preset.Value);
        }

        private void ResetDefaults()
        {
            _applyingPreset = true;
            try
            {
                _enabled.Value = true;
                _preset.Value = DroneCameraPreset.Custom;
                _unlock360Camera.Value = true;
                _onlyFirstPerson.Value = false;
                _enablePixelation.Value = false;
                _resolutionScale.Value = 0.35f;
                _pointFilterPixelation.Value = true;
                _enableFpsLimit.Value = false;
                _targetFps.Value = 24;
                _enableColorGrading.Value = true;
                _saturation.Value = 0.70f;
                _contrast.Value = 1.08f;
                _brightness.Value = 0.0f;
                _enableColorLevels.Value = false;
                _colorLevels.Value = 32;
                _colorTint.Value = new Color(0.88f, 1.0f, 0.90f, 1.0f);
                _invertColors.Value = false;
                _enableDynamicSignal.Value = true;
                _signalMode.Value = DatalinkSignalMode.DatalinkNetwork;
                _datalinkMaxRangeKm.Value = 55f;
                _freezeOnSignalLoss.Value = true;
                _signalDegradationStrength.Value = 1.0f;
                _enableScanlines.Value = true;
                _enableNoise.Value = true;
                _enableGlitches.Value = true;
                _enableVignette.Value = true;
                _showOpticsFrame.Value = true;
                _effectIntensity.Value = 1.0f;
                _showTelemetry.Value = true;
                _showRecIndicator.Value = true;
                _servoSoundEnabled.Value = true;
                _servoVolume.Value = 0.35f;
                _servoSensitivity.Value = 1.0f;
            }
            finally
            {
                _applyingPreset = false;
            }
        }

        // =====================================================================
        // 360-degree camera transpiler
        // =====================================================================
        internal static bool ShouldUnlock360()
        {
            return Instance != null && Instance._enabled.Value && Instance._unlock360Camera.Value && Instance._inQ4D;
        }

        internal static float ClampPanOrTilt(float value, float min, float max)
        {
            if (ShouldUnlock360())
            {
                if (min <= -160f && max >= 160f)
                    return Mathf.Repeat(value + 180f, 360f) - 180f;

                if (min <= -60f && min >= -70f && max >= 40f && max <= 70f)
                    return Mathf.Clamp(value, -88f, 88f);
            }
            return Mathf.Clamp(value, min, max);
        }

        internal static float LerpAngleForQ4D(float a, float b, float t)
        {
            return ShouldUnlock360() ? Mathf.LerpAngle(a, b, t) : Mathf.Lerp(a, b, t);
        }

        private static IEnumerable<CodeInstruction> CockpitCamera360Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var mathfClamp = typeof(Mathf).GetMethod(nameof(Mathf.Clamp), new[] { typeof(float), typeof(float), typeof(float) });
            var customClamp = typeof(Q4DDroneCameraPlugin).GetMethod(nameof(ClampPanOrTilt), BindingFlags.NonPublic | BindingFlags.Static);

            var mathfLerp = typeof(Mathf).GetMethod(nameof(Mathf.Lerp), new[] { typeof(float), typeof(float), typeof(float) });
            var customLerp = typeof(Q4DDroneCameraPlugin).GetMethod(nameof(LerpAngleForQ4D), BindingFlags.NonPublic | BindingFlags.Static);

            foreach (var ci in instructions)
            {
                if (ci.opcode == OpCodes.Call && Equals(ci.operand, mathfClamp))
                    yield return new CodeInstruction(OpCodes.Call, customClamp);
                else if (ci.opcode == OpCodes.Call && Equals(ci.operand, mathfLerp))
                    yield return new CodeInstruction(OpCodes.Call, customLerp);
                else
                    yield return ci;
            }
        }

        // =====================================================================
        // Transparent Overlay Canvas (behind HUD & minimap; never opaque!)
        // =====================================================================
        private Texture2D MakeSolidTex(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        private void BuildProceduralTextures()
        {
            _scanlineTex = new Texture2D(1, 4, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
            _scanlineTex.SetPixels(new[]
            {
                new Color(0f, 0f, 0f, 0.28f),
                new Color(0f, 0f, 0f, 0.0f),
                new Color(0f, 0f, 0f, 0.08f),
                new Color(0f, 0f, 0f, 0.0f),
            });
            _scanlineTex.Apply();

            const int nSize = 128;
            _noiseTex = new Texture2D(nSize, nSize, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Point };
            var nPixels = new Color32[nSize * nSize];
            for (int i = 0; i < nPixels.Length; i++)
            {
                byte v = (byte)_rng.Next(0, 256);
                byte a = (byte)_rng.Next(0, 60);
                nPixels[i] = new Color32(v, (byte)Mathf.Min(255, v + 8), v, a);
            }
            _noiseTex.SetPixels32(nPixels);
            _noiseTex.Apply();

            const int vSize = 128;
            _vignetteTex = new Texture2D(vSize, vSize, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var vPixels = new Color[vSize * vSize];
            for (int y = 0; y < vSize; y++)
            {
                float ny = (y / (float)(vSize - 1)) * 2f - 1f;
                for (int x = 0; x < vSize; x++)
                {
                    float nx = (x / (float)(vSize - 1)) * 2f - 1f;
                    float r = Mathf.Sqrt(nx * nx + ny * ny);
                    float a = Mathf.Clamp01((r - 0.58f) / 0.85f);
                    a = a * a * 0.72f;
                    vPixels[y * vSize + x] = new Color(0f, 0.02f, 0.01f, a);
                }
            }
            _vignetteTex.SetPixels(vPixels);
            _vignetteTex.Apply();

            _barTex = MakeSolidTex(new Color(0.75f, 0.90f, 0.80f, 1f));
            _solidWhiteTex = MakeSolidTex(Color.white);

            _uiBgTex = MakeSolidTex(new Color(0.06f, 0.08f, 0.10f, 0.94f));
            _uiAccentTex = MakeSolidTex(new Color(0.22f, 0.76f, 0.48f, 0.95f));
            _uiBtnTex = MakeSolidTex(new Color(0.14f, 0.18f, 0.22f, 0.95f));
            _uiBtnHoverTex = MakeSolidTex(new Color(0.20f, 0.26f, 0.31f, 0.98f));
            _uiOffTex = MakeSolidTex(new Color(0.20f, 0.15f, 0.16f, 0.95f));
            _uiSwatchTex = MakeSolidTex(Color.white);
            _uiInputTex = MakeSolidTex(new Color(0.09f, 0.12f, 0.15f, 0.98f));
        }

        private void BuildWorldOverlayCanvas()
        {
            _canvasObj = new GameObject("Q4D_DroneCameraCanvas");
            DontDestroyOnLoad(_canvasObj);

            _overlayCanvas = _canvasObj.AddComponent<Canvas>();
            _overlayCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _overlayCanvas.sortingOrder = -500;

            var cg = _canvasObj.AddComponent<CanvasGroup>();
            cg.blocksRaycasts = false;
            cg.interactable = false;

            _noiseImg = CreateFullscreenLayer("Noise", _noiseTex);
            _scanlineImg = CreateFullscreenLayer("Scanlines", _scanlineTex);
            _glitchImg = CreateFullscreenLayer("GlitchBar", _barTex);
            _vignetteImg = CreateFullscreenLayer("Vignette", _vignetteTex);

            BuildOpticsFrame();
            _overlayCanvas.enabled = false;
        }

        private void BuildOpticsFrame()
        {
            _opticsFrameGroup = new GameObject("OpticsFrame");
            _opticsFrameGroup.transform.SetParent(_canvasObj.transform, false);
            var rootRt = _opticsFrameGroup.AddComponent<RectTransform>();
            rootRt.anchorMin = Vector2.zero;
            rootRt.anchorMax = Vector2.one;
            rootRt.offsetMin = Vector2.zero;
            rootRt.offsetMax = Vector2.zero;

            void AddLine(Vector2 aMin, Vector2 aMax)
            {
                var go = new GameObject("Bracket");
                go.transform.SetParent(_opticsFrameGroup.transform, false);
                var rt = go.AddComponent<RectTransform>();
                rt.anchorMin = aMin;
                rt.anchorMax = aMax;
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
                var img = go.AddComponent<RawImage>();
                img.texture = _solidWhiteTex;
                img.raycastTarget = false;
                _opticsFrameParts.Add(img);
            }

            const float m = 0.045f, lenX = 0.032f, lenY = 0.055f, thX = 0.0016f, thY = 0.0028f;
            AddLine(new Vector2(m, 1f - m - thY), new Vector2(m + lenX, 1f - m));
            AddLine(new Vector2(m, 1f - m - lenY), new Vector2(m + thX, 1f - m));
            AddLine(new Vector2(1f - m - lenX, 1f - m - thY), new Vector2(1f - m, 1f - m));
            AddLine(new Vector2(1f - m - thX, 1f - m - lenY), new Vector2(1f - m, 1f - m));
            AddLine(new Vector2(m, m), new Vector2(m + lenX, m + thY));
            AddLine(new Vector2(m, m), new Vector2(m + thX, m + lenY));
            AddLine(new Vector2(1f - m - lenX, m), new Vector2(1f - m, m + thY));
            AddLine(new Vector2(1f - m - thX, m), new Vector2(1f - m, m + lenY));
        }

        private RawImage CreateFullscreenLayer(string name, Texture2D tex)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_canvasObj.transform, false);
            var rt = go.AddComponent<RectTransform>();
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;

            var img = go.AddComponent<RawImage>();
            img.texture = tex;
            img.raycastTarget = false;
            return img;
        }

        // =====================================================================
        // Audio setup
        // =====================================================================
        private void BuildServoAudio()
        {
            const int sampleRate = 22050;
            const int length = sampleRate * 2;
            var samples = new float[length];
            var rng = new System.Random(4242);

            float lp = 0f;
            for (int i = 0; i < length; i++)
            {
                float t = i / (float)sampleRate;
                float motor =
                    0.32f * Mathf.Sin(2f * Mathf.PI * 145f * t) +
                    0.22f * Mathf.Sin(2f * Mathf.PI * 290f * t) +
                    0.15f * Mathf.Sin(2f * Mathf.PI * 580f * t) +
                    0.10f * Mathf.Sin(2f * Mathf.PI * 1160f * t) +
                    0.06f * Mathf.Sin(2f * Mathf.PI * 1740f * t);

                float gearMod = 0.82f + 0.18f * Mathf.Sin(2f * Mathf.PI * 24f * t);
                float white = (float)(rng.NextDouble() * 2.0 - 1.0);
                lp = lp * 0.78f + white * 0.22f;

                samples[i] = Mathf.Clamp((motor * gearMod * 0.65f + lp * 0.28f), -1f, 1f);
            }

            _servoClip = AudioClip.Create("Q4D_GimbalServo", length, 1, sampleRate, false);
            _servoClip.SetData(samples, 0);

            int tickLen = (int)(sampleRate * 0.06f);
            var tickSamples = new float[tickLen];
            for (int i = 0; i < tickLen; i++)
            {
                float t = i / (float)sampleRate;
                float env = Mathf.Exp(-t * 75f);
                float thud = 0.6f * Mathf.Sin(2f * Mathf.PI * 190f * t) + 0.4f * Mathf.Sin(2f * Mathf.PI * 620f * t);
                tickSamples[i] = thud * env;
            }
            _endStopClip = AudioClip.Create("Q4D_GimbalEndStop", tickLen, 1, sampleRate, false);
            _endStopClip.SetData(tickSamples, 0);

            _servoSource = gameObject.AddComponent<AudioSource>();
            _servoSource.clip = _servoClip;
            _servoSource.loop = true;
            _servoSource.playOnAwake = false;
            _servoSource.spatialBlend = 0f;
            _servoSource.volume = 0f;
            _servoSource.pitch = 0.85f;

            _tickSource = gameObject.AddComponent<AudioSource>();
            _tickSource.loop = false;
            _tickSource.playOnAwake = false;
            _tickSource.spatialBlend = 0f;
        }

        // =====================================================================
        // Per-frame update
        // =====================================================================
        private void Update()
        {
            if (_menuToggleKey.Value.IsDown())
                _menuOpen = !_menuOpen;

            if (_menuOpen)
            {
                Cursor.visible = true;
                Cursor.lockState = CursorLockMode.None;
            }

            if (!_enabled.Value)
            {
                SetEffectActive(false, null);
                _inQ4D = false;
                return;
            }

            UpdateAircraftState();

            Camera cam = null;
            try { cam = SceneSingleton<CameraStateManager>.i?.mainCamera; } catch { }
            if (cam == null) cam = Camera.main;

            if (!_inQ4D || cam == null || _aircraftTransform == null || IsMenuOrMapOpen())
            {
                SetEffectActive(false, cam);
                _hasPrevRot = false;
                return;
            }

            if (_onlyFirstPerson.Value && !IsInCockpitCamera(cam))
            {
                SetEffectActive(false, cam);
                _hasPrevRot = false;
                return;
            }

            if (_currentAircraft != null && (_currentAircraft.disabled || _currentAircraft.HasEjected()))
            {
                _signalLostFrozen = false;
                SetEffectActive(false, cam);
                _hasPrevRot = false;
                return;
            }

            SetEffectActive(true, cam);

            float dt = Mathf.Max(Time.unscaledDeltaTime, 0.0001f);
            UpdateSignalQuality(dt);

            if (_signalLostFrozen)
            {
                if (!_freezeOnSignalLoss.Value || !_enableDynamicSignal.Value)
                {
                    _signalLostFrozen = false;
                    _renderPass?.ResetHeldFrame();
                }
                else
                {
                    DeactivateAudio();
                    return;
                }
            }

            Quaternion localRot = Quaternion.Inverse(_aircraftTransform.rotation) * cam.transform.rotation;
            Vector3 localEuler = localRot.eulerAngles;
            _azDeg = localEuler.y > 180f ? localEuler.y - 360f : localEuler.y;
            _elDeg = -(localEuler.x > 180f ? localEuler.x - 360f : localEuler.x);

            bool atTiltLimit = Mathf.Abs(_elDeg) >= 86.5f;
            if (atTiltLimit && !_wasAtTiltLimit && _servoSoundEnabled.Value && _tickSource != null && _smoothedAngVel > 5f)
                _tickSource.PlayOneShot(_endStopClip, Mathf.Clamp01(_servoVolume.Value * 0.65f));
            _wasAtTiltLimit = atTiltLimit;

            if (_hasPrevRot)
            {
                float deltaAngle = Quaternion.Angle(_prevLocalCamRot, localRot);
                float angVel = deltaAngle > 60f ? 0f : (deltaAngle / dt);
                _smoothedAngVel = Mathf.Lerp(_smoothedAngVel, angVel, Mathf.Clamp01(dt * 14f));
            }
            else
            {
                _smoothedAngVel = 0f;
                _hasPrevRot = true;
            }
            _prevLocalCamRot = localRot;

            UpdateServoSound(dt);
            UpdateVisualTimers(dt);
            UpdateOverlayVisuals();
        }

        private bool IsInCockpitCamera(Camera mainCam)
        {
            try
            {
                var csm = SceneSingleton<CameraStateManager>.i;
                if (csm != null)
                    return csm.currentState is CameraCockpitState;
            }
            catch { }
            return Vector3.Distance(mainCam.transform.position, _aircraftTransform.position) < 4.5f;
        }

        private void OnAircraftJammed(Unit.JamEventArgs args)
        {
            _jamPenalty = Mathf.Clamp(_jamPenalty + 0.35f, 0f, 1.0f);
        }

        private void UpdateSignalQuality(float dt)
        {
            if (!_enableDynamicSignal.Value || _currentAircraft == null)
            {
                _signalQuality = 1f;
                _signalLostFrozen = false;
                return;
            }

            if (_signalLostFrozen)
                return;

            try
            {
                _jamPenalty = Mathf.Max(0f, _jamPenalty - dt * 0.25f);
                float targetSig;

                if (_signalMode.Value == DatalinkSignalMode.DatalinkNetwork)
                {
                    _signalScanTimer -= dt;
                    if (_signalScanTimer <= 0f)
                    {
                        _signalScanTimer = 0.35f;
                        _cachedRelaySignal = ComputeDatalinkNetworkSignal();
                    }
                    targetSig = _cachedRelaySignal - _jamPenalty;

                    float absG = Mathf.Abs(_currentAircraft.gForce);
                    if (absG > 5.0f)
                        targetSig -= Mathf.Clamp01((absG - 5.0f) / 6f) * 0.18f;

                    targetSig = Mathf.Clamp01(targetSig);
                }
                else
                {
                    if (!_hasOriginRef)
                    {
                        _originRefPos = _aircraftTransform.position;
                        _hasOriginRef = true;
                    }

                    targetSig = 1f;
                    _activeRelayName = "ORIGIN";

                    float distKm = Vector3.Distance(_aircraftTransform.position, _originRefPos) / 1000f;
                    if (distKm > 20f)
                        targetSig -= Mathf.Clamp01((distKm - 20f) / 65f) * 0.45f;

                    float radarAlt = _currentAircraft.radarAlt;
                    if (radarAlt >= 0f && radarAlt < 90f)
                        targetSig -= Mathf.Clamp01((90f - radarAlt) / 90f) * 0.32f;

                    float absG = Mathf.Abs(_currentAircraft.gForce);
                    if (absG > 4.5f)
                        targetSig -= Mathf.Clamp01((absG - 4.5f) / 6f) * 0.22f;

                    targetSig = Mathf.Clamp(targetSig, 0.12f, 1f);
                }

                _signalQuality = Mathf.Lerp(_signalQuality, targetSig, Mathf.Clamp01(dt * 2.8f));

                if (_signalMode.Value == DatalinkSignalMode.DatalinkNetwork && _freezeOnSignalLoss.Value && _signalQuality <= 0.015f)
                {
                    _signalQuality = 0f;
                    _signalLostFrozen = true;
                    DeactivateAudio();
                }
            }
            catch
            {
                _signalQuality = 1f;
            }
        }

        private float ComputeDatalinkNetworkSignal()
        {
            Vector3 dronePos = _aircraftTransform.position;
            float maxBaseRange = Mathf.Max(15f, _datalinkMaxRangeKm.Value);
            float bestSignal = 0f;
            string bestName = "NO RELAY";

            FactionHQ hq = _currentAircraft.MapHQ;
            if (hq == null)
            {
                try
                {
                    var prop = typeof(Unit).GetProperty("NetworkHQ", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    hq = prop?.GetValue(_currentAircraft) as FactionHQ;
                }
                catch { }
            }

            if (hq == null)
            {
                if (!_hasOriginRef) { _originRefPos = dronePos; _hasOriginRef = true; }
                float distKm = Vector3.Distance(dronePos, _originRefPos) / 1000f;
                _activeRelayName = "BASE";
                return Mathf.Clamp01(1f - Mathf.Max(0f, distKm - maxBaseRange * 0.35f) / (maxBaseRange * 0.65f));
            }

            try
            {
                var airbases = hq.GetAirbases();
                if (airbases != null)
                {
                    foreach (var ab in airbases)
                    {
                        if (ab == null || ab.disabled) continue;
                        float s = EvaluateLink(dronePos, ab.transform.position, maxBaseRange, isAirborne: false);
                        if (s > bestSignal) { bestSignal = s; bestName = "AIRBASE"; }
                    }
                }
            }
            catch { }

            try
            {
                var units = hq.factionUnits;
                if (units != null)
                {
                    for (int i = 0; i < units.Count; i++)
                    {
                        if (!UnitRegistry.TryGetUnit(units[i], out var u) || u == null || u == _currentAircraft || u.disabled) continue;
                        bool isAircraft = u is Aircraft;
                        bool hasRadar = u.radar != null;
                        float relayRange = isAircraft ? (hasRadar ? maxBaseRange * 0.95f : maxBaseRange * 0.60f)
                                         : (hasRadar ? maxBaseRange * 0.85f : maxBaseRange * 0.32f);
                        float s = EvaluateLink(dronePos, u.transform.position, relayRange, isAirborne: isAircraft);
                        if (s > bestSignal)
                        {
                            bestSignal = s;
                            bestName = isAircraft ? (hasRadar ? "AWACS RELAY" : "AIR RELAY") : (hasRadar ? "RADAR LINK" : "UNIT RELAY");
                        }
                    }
                }
            }
            catch { }

            _activeRelayName = bestName;
            return bestSignal;
        }

        private float EvaluateLink(Vector3 dronePos, Vector3 relayPos, float maxRangeKm, bool isAirborne)
        {
            float distKm = Vector3.Distance(dronePos, relayPos) / 1000f;
            if (distKm >= maxRangeKm) return 0f;

            float rangeFrac = distKm / maxRangeKm;
            float sig = rangeFrac <= 0.35f ? 1f : Mathf.Clamp01(1f - (rangeFrac - 0.35f) / 0.65f);

            float radarAlt = _currentAircraft.radarAlt;
            if (!isAirborne && radarAlt >= 0f && radarAlt < 85f && distKm > 8f)
            {
                float lowFactor = Mathf.Clamp01((85f - radarAlt) / 85f) * Mathf.Clamp01((distKm - 8f) / 20f);
                sig -= lowFactor * 0.65f;
            }

            if (sig > 0.05f && distKm > 3f)
            {
                int terrainLayer = LayerMask.NameToLayer("Terrain");
                if (terrainLayer >= 0)
                {
                    Vector3 dir = relayPos - dronePos;
                    float len = dir.magnitude;
                    if (len > 200f && Physics.Raycast(dronePos + dir.normalized * 40f, dir.normalized, len - 80f, 1 << terrainLayer))
                    {
                        sig *= 0.15f;
                        if (distKm > 12f) sig = 0f;
                    }
                }
            }

            return Mathf.Clamp01(sig);
        }

        private void SetEffectActive(bool active, Camera mainCam)
        {
            _effectActive = active;
            UpdateUrpGpuVolume(mainCam);
            if (_overlayCanvas != null)
                _overlayCanvas.enabled = active && (_effectIntensity.Value > 0.001f || _showOpticsFrame.Value);
            if (!active)
            {
                _renderPass?.ResetHeldFrame();
                DeactivateAudio();
            }
        }

        private void UpdateOverlayVisuals()
        {
            if (_overlayCanvas == null || !_overlayCanvas.enabled) return;

            float intensity = _effectIntensity.Value;
            float weakBoost = _enableDynamicSignal.Value ? (1f - _signalQuality) * _signalDegradationStrength.Value : 0f;
            float w = Screen.width;
            float h = Screen.height;

            bool showOverlay = intensity > 0.001f;
            _noiseImg.enabled = showOverlay && _enableNoise.Value;
            _scanlineImg.enabled = showOverlay && _enableScanlines.Value;
            _vignetteImg.enabled = showOverlay && _enableVignette.Value;

            if (_opticsFrameGroup != null)
            {
                _opticsFrameGroup.SetActive(_showOpticsFrame.Value);
                if (_showOpticsFrame.Value)
                {
                    Color c = _signalQuality < 0.55f
                        ? new Color(1f, 0.45f, 0.35f, 0.55f)
                        : new Color(0.68f, 0.95f, 0.74f, 0.48f);
                    for (int i = 0; i < _opticsFrameParts.Count; i++)
                        _opticsFrameParts[i].color = c;
                }
            }

            if (!showOverlay) { _glitchImg.enabled = false; return; }

            if (_noiseImg.enabled)
            {
                float noiseAlpha = Mathf.Clamp01((0.42f + weakBoost * 0.45f) * intensity);
                _noiseImg.color = new Color(1f, 1f, 1f, noiseAlpha);
                _noiseImg.uvRect = new Rect(_noiseOffsetX, _noiseOffsetY, w / 256f, h / 256f);
            }

            if (_scanlineImg.enabled)
            {
                _scanlineImg.color = new Color(1f, 1f, 1f, Mathf.Clamp01(0.55f * intensity));
                _scanlineImg.uvRect = new Rect(0f, 0f, 1f, h / 4f);
            }

            if (_enableGlitches.Value && _glitchAlpha > 0.001f)
            {
                _glitchImg.enabled = true;
                _glitchImg.color = new Color(1f, 1f, 1f, Mathf.Clamp01((_glitchAlpha + weakBoost * 0.14f) * intensity));
                var rt = _glitchImg.rectTransform;
                rt.anchorMin = new Vector2(0f, _glitchY);
                rt.anchorMax = new Vector2(1f, Mathf.Min(1f, _glitchY + Mathf.Max(0.003f, _glitchH)));
                rt.offsetMin = Vector2.zero;
                rt.offsetMax = Vector2.zero;
            }
            else
            {
                _glitchImg.enabled = false;
            }

            if (_vignetteImg.enabled)
                _vignetteImg.color = new Color(1f, 1f, 1f, Mathf.Clamp01(0.85f * intensity));
        }

        private bool IsMenuOrMapOpen()
        {
            if (Time.timeScale <= 0.001f) return true;
            try
            {
                if (GameplayUI.GameIsPaused) return true;
                if (DynamicMap.mapMaximized) return true;

                string state = GameManager.gameState.ToString();
                if (state.IndexOf("Menu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    state.IndexOf("Encyclopedia", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    state.IndexOf("Editor", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                var ui = SceneSingleton<GameplayUI>.i;
                if (ui != null && _aircraftSelectionMenuField != null)
                {
                    var selMenu = _aircraftSelectionMenuField.GetValue(ui) as GameObject;
                    if (selMenu != null && selMenu.activeInHierarchy)
                        return true;
                }

                if (GameManager.controlMapperCanvas != null && GameManager.controlMapperCanvas.activeInHierarchy)
                    return true;
            }
            catch { }
            return false;
        }

        private void UpdateAircraftState()
        {
            bool wasInQ4D = _inQ4D;
            var prevAc = _currentAircraft;

            _inQ4D = false;
            _currentAircraft = null;
            _aircraftTransform = null;

            try
            {
                var hud = SceneSingleton<CombatHUD>.i;
                if (hud == null) return;
                var ac = hud.aircraft;
                if (ac == null) return;

                string acName = ac.name ?? "";
                string defKey = ac.definition != null ? (ac.definition.jsonKey ?? ac.definition.unitName ?? "") : "";
                if (acName.IndexOf("UCAV1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    defKey.IndexOf("UCAV1", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    defKey.IndexOf("Q-4D", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    defKey.IndexOf("Hammerhead", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    _inQ4D = true;
                    _currentAircraft = ac;
                    _aircraftTransform = ac.transform;
                    if (!wasInQ4D || prevAc != ac)
                    {
                        if (_jamHookedAircraft != null)
                            _jamHookedAircraft.onJam -= OnAircraftJammed;
                        _jamHookedAircraft = ac;
                        _jamHookedAircraft.onJam += OnAircraftJammed;

                        _hasOriginRef = false;
                        _signalQuality = 1f;
                        _cachedRelaySignal = 1f;
                        _signalScanTimer = 0f;
                        _jamPenalty = 0f;
                        _signalLostFrozen = false;
                        _renderPass?.ResetHeldFrame();
                    }
                }
            }
            catch { _inQ4D = false; }
        }

        private void UpdateServoSound(float dt)
        {
            if (!_servoSoundEnabled.Value || _servoSource == null) { DeactivateAudio(); return; }

            float sens = _servoSensitivity.Value;
            float norm = Mathf.Clamp01(((_smoothedAngVel * sens) - 2.5f) / 85f);
            float targetVol = norm > 0.01f ? Mathf.Pow(norm, 0.75f) * _servoVolume.Value : 0f;
            float targetPitch = 0.72f + norm * 0.68f;

            if (targetVol > 0.004f)
            {
                if (!_servoSource.isPlaying) { _servoSource.volume = 0f; _servoSource.Play(); }
                _servoSource.volume = Mathf.Lerp(_servoSource.volume, targetVol, Mathf.Clamp01(dt * 12f));
                _servoSource.pitch = Mathf.Lerp(_servoSource.pitch, targetPitch, Mathf.Clamp01(dt * 10f));
            }
            else
            {
                _servoSource.volume = Mathf.Lerp(_servoSource.volume, 0f, Mathf.Clamp01(dt * 16f));
                if (_servoSource.isPlaying && _servoSource.volume < 0.002f) _servoSource.Stop();
            }
        }

        private void DeactivateAudio()
        {
            if (_servoSource != null && _servoSource.isPlaying) { _servoSource.volume = 0f; _servoSource.Stop(); }
        }

        private void UpdateVisualTimers(float dt)
        {
            _noiseTimer += dt;
            if (_noiseTimer >= 0.055f)
            {
                _noiseTimer = 0f;
                _noiseOffsetX = (float)_rng.NextDouble();
                _noiseOffsetY = (float)_rng.NextDouble();
            }

            float weakBoost = _enableDynamicSignal.Value ? (1f - _signalQuality) * _signalDegradationStrength.Value : 0f;
            _glitchTimer -= dt;
            if (_glitchTimer <= 0f)
            {
                double chance = Mathf.Clamp01(0.30f + weakBoost * 0.55f);
                if (_rng.NextDouble() < chance)
                {
                    _glitchY = (float)_rng.NextDouble();
                    _glitchH = 0.003f + (float)_rng.NextDouble() * (0.012f + weakBoost * 0.025f);
                    _glitchAlpha = 0.06f + (float)_rng.NextDouble() * 0.10f;
                    _glitchTimer = 0.04f + (float)_rng.NextDouble() * 0.08f;
                }
                else
                {
                    _glitchAlpha = 0f;
                    float maxWait = Mathf.Max(0.18f, 1.8f - weakBoost * 1.35f);
                    _glitchTimer = 0.15f + (float)_rng.NextDouble() * maxWait;
                }
            }
        }

        // =====================================================================
        // Telemetry + Minimalist Custom F7 Settings Menu (EN / RU)
        // =====================================================================
        private void OnGUI()
        {
            if (_effectActive && _showTelemetry.Value && Event.current.type == EventType.Repaint)
                DrawTelemetry();

            if (_menuOpen)
            {
                EnsureMenuStyles();
                _menuRect.x = Mathf.Clamp(_menuRect.x, 8f, Mathf.Max(8f, Screen.width - _menuRect.width - 8f));
                _menuRect.y = Mathf.Clamp(_menuRect.y, 8f, Mathf.Max(8f, Screen.height - _menuRect.height - 8f));
                _menuRect = GUI.Window(48912, _menuRect, DrawSettingsWindow, "", _winStyle);
            }
        }

        private void DrawTelemetry()
        {
            if (_hudStyle == null)
            {
                int fontSize = Mathf.Max(12, Mathf.RoundToInt(Screen.height * 0.012f));
                _hudStyle = new GUIStyle(GUI.skin.label) { fontSize = fontSize, fontStyle = FontStyle.Bold, alignment = TextAnchor.UpperLeft };
                _hudStyle.normal.textColor = new Color(0.65f, 0.95f, 0.72f, 0.78f);

                _recStyle = new GUIStyle(_hudStyle);
                _recStyle.normal.textColor = new Color(1.0f, 0.25f, 0.22f, 0.88f);
            }

            float x = 18f;
            if (_showRecIndicator.Value)
            {
                bool blinkOn = (Mathf.FloorToInt(Time.unscaledTime * 2f) % 2) == 0;
                GUI.Label(new Rect(x, 14f, 68f, 28f), blinkOn ? "● REC" : "  REC", _recStyle);
                x += 64f;
            }

            string servoTag = _smoothedAngVel > 4f ? " [GIMBAL]" : "";
            string resTag = (_enablePixelation.Value && _renderPass != null && _renderPass.LastWidth > 0)
                ? $" {_renderPass.LastWidth}x{_renderPass.LastHeight}"
                : "";
            string fpsTag = (_enableFpsLimit.Value && _targetFps.Value > 0) ? $"@{_targetFps.Value}FPS" : "";
            int sigPct = Mathf.RoundToInt(_signalQuality * 100f);
            string relayTag = (_enableDynamicSignal.Value && _signalMode.Value == DatalinkSignalMode.DatalinkNetwork) ? $" [{_activeRelayName}]" : "";
            string sigTag = _enableDynamicSignal.Value
                ? (_signalLostFrozen ? "  SIG 0% [LINK LOST]" : (sigPct < 55 ? $"  SIG {sigPct}% [WEAK LINK]" : $"  SIG {sigPct}%"))
                : "";

            string text = $"Q-4D DATALINK // EO-CAM{resTag}{fpsTag}{sigTag}{relayTag}  AZ {_azDeg:+000;-000; 000}°  EL {_elDeg:+00;-00; 00}°{servoTag}";
            GUI.Label(new Rect(x, 14f, 1050f, 28f), text, _hudStyle);

            if (_signalLostFrozen)
            {
                if (_lostTitleStyle == null)
                {
                    _lostTitleStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(22, Mathf.RoundToInt(Screen.height * 0.026f)), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                    _lostTitleStyle.normal.textColor = new Color(1f, 0.25f, 0.22f, 0.92f);

                    _lostSubStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.Max(13, Mathf.RoundToInt(Screen.height * 0.014f)), fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter };
                    _lostSubStyle.normal.textColor = new Color(0.92f, 0.92f, 0.92f, 0.85f);
                }

                float cx = Screen.width * 0.5f, cy = Screen.height * 0.42f;
                GUI.Label(new Rect(cx - 260f, cy - 28f, 520f, 40f), "NO SIGNAL // DATALINK LOST", _lostTitleStyle);
                GUI.Label(new Rect(cx - 260f, cy + 12f, 520f, 28f), "VIDEO FEED FROZEN — EJECT OR AWAIT AIRFRAME LOSS", _lostSubStyle);
            }
        }

        private void EnsureMenuStyles()
        {
            if (_menuStylesInit) return;
            _menuStylesInit = true;

            _winStyle = new GUIStyle(GUI.skin.window) { padding = new RectOffset(14, 14, 12, 12) };
            _winStyle.normal.background = _uiBgTex;
            _winStyle.onNormal.background = _uiBgTex;

            _titleStyle = new GUIStyle(GUI.skin.label) { fontSize = 15, fontStyle = FontStyle.Bold };
            _titleStyle.normal.textColor = new Color(0.90f, 0.96f, 0.93f, 1f);

            _sectionStyle = new GUIStyle(GUI.skin.label) { fontSize = 11, fontStyle = FontStyle.Bold };
            _sectionStyle.normal.textColor = new Color(0.42f, 0.86f, 0.62f, 0.95f);

            _labelStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, alignment = TextAnchor.MiddleLeft };
            _labelStyle.normal.textColor = new Color(0.86f, 0.90f, 0.92f, 1f);

            _valueStyle = new GUIStyle(GUI.skin.label) { fontSize = 12, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleRight };
            _valueStyle.normal.textColor = new Color(0.55f, 0.92f, 0.72f, 1f);

            _inputStyle = new GUIStyle(GUI.skin.textField)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleRight,
                padding = new RectOffset(5, 5, 2, 2)
            };
            _inputStyle.normal.background = _uiInputTex;
            _inputStyle.hover.background = _uiBtnTex;
            _inputStyle.focused.background = _uiBtnHoverTex;
            _inputStyle.normal.textColor = new Color(0.55f, 0.92f, 0.72f, 1f);
            _inputStyle.hover.textColor = Color.white;
            _inputStyle.focused.textColor = Color.white;

            _btnStyle = new GUIStyle(GUI.skin.button) { fontSize = 12, fontStyle = FontStyle.Bold, padding = new RectOffset(8, 8, 5, 5) };
            _btnStyle.normal.background = _uiBtnTex;
            _btnStyle.hover.background = _uiBtnHoverTex;
            _btnStyle.active.background = _uiAccentTex;
            _btnStyle.normal.textColor = new Color(0.88f, 0.92f, 0.94f, 1f);
            _btnStyle.hover.textColor = Color.white;

            _tabStyle = new GUIStyle(_btnStyle) { fontSize = 12 };
            _tabActiveStyle = new GUIStyle(_btnStyle) { fontSize = 12 };
            _tabActiveStyle.normal.background = _uiAccentTex;
            _tabActiveStyle.hover.background = _uiAccentTex;
            _tabActiveStyle.normal.textColor = new Color(0.04f, 0.08f, 0.06f, 1f);

            _presetStyle = new GUIStyle(_btnStyle) { fontSize = 11, padding = new RectOffset(6, 6, 4, 4) };
            _presetActiveStyle = new GUIStyle(_tabActiveStyle) { fontSize = 11, padding = new RectOffset(6, 6, 4, 4) };

            _pillOnStyle = new GUIStyle(_tabActiveStyle) { fontSize = 11, fixedWidth = 54f, fixedHeight = 22f };
            _pillOffStyle = new GUIStyle(_btnStyle) { fontSize = 11, fixedWidth = 54f, fixedHeight = 22f };
            _pillOffStyle.normal.background = _uiOffTex;
            _pillOffStyle.normal.textColor = new Color(0.85f, 0.55f, 0.55f, 1f);
        }

        private string Tr(string en, string ru) => _language.Value == MenuLanguage.Russian ? ru : en;

        private void DrawSettingsWindow(int id)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label("Q-4D DRONE CAMERA", _titleStyle);
            GUILayout.FlexibleSpace();
            string status = _inQ4D ? $"Q-4D  SIG {Mathf.RoundToInt(_signalQuality * 100f)}%" : "STANDBY";
            GUILayout.Label(status, _valueStyle);
            GUILayout.Space(6f);
            if (GUILayout.Button(_language.Value == MenuLanguage.English ? "EN" : "RU", _btnStyle, GUILayout.Width(34f), GUILayout.Height(24f)))
                _language.Value = _language.Value == MenuLanguage.English ? MenuLanguage.Russian : MenuLanguage.English;
            if (GUILayout.Button("×", _btnStyle, GUILayout.Width(26f), GUILayout.Height(24f)))
                _menuOpen = false;
            GUILayout.EndHorizontal();

            GUILayout.Space(6f);

            GUILayout.Label(Tr("PRESETS", "ПРЕСЕТЫ"), _sectionStyle);
            GUILayout.BeginHorizontal();
            PresetBtn("Military EO", DroneCameraPreset.MilitaryEO);
            PresetBtn("Low Bitrate", DroneCameraPreset.LowBitrateDatalink);
            PresetBtn("Analog VHS", DroneCameraPreset.AnalogVHS);
            GUILayout.EndHorizontal();
            GUILayout.BeginHorizontal();
            PresetBtn("FLIR Green", DroneCameraPreset.NightFLIR_Green);
            PresetBtn("Thermal", DroneCameraPreset.Thermal_WHOT);
            PresetBtn("Clean HD", DroneCameraPreset.CleanHD);
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            string[] tabs = {
                Tr("Sensor", "Сенсор"),
                Tr("Color", "Цвет"),
                Tr("Signal", "Сигнал"),
                Tr("Overlay", "Оверлей")
            };
            GUILayout.BeginHorizontal();
            for (int i = 0; i < tabs.Length; i++)
            {
                if (GUILayout.Button(tabs[i], _activeTab == i ? _tabActiveStyle : _tabStyle, GUILayout.Height(26f)))
                    _activeTab = i;
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8f);

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));
            switch (_activeTab)
            {
                case 0: DrawTabSensor(); break;
                case 1: DrawTabColor(); break;
                case 2: DrawTabSignal(); break;
                case 3: DrawTabOverlayAudio(); break;
            }
            GUILayout.EndScrollView();

            GUILayout.Space(6f);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button(Tr("Reset", "Сбросить"), _btnStyle, GUILayout.Width(100f), GUILayout.Height(24f)))
                ResetDefaults();
            GUILayout.FlexibleSpace();
            GUILayout.Label($"v1.0.0  •  {_menuToggleKey.Value} — {Tr("menu", "меню")}", _labelStyle);
            GUILayout.EndHorizontal();

            GUI.DragWindow(new Rect(0f, 0f, _menuRect.width - 70f, 32f));
        }

        private void PresetBtn(string label, DroneCameraPreset p)
        {
            if (GUILayout.Button(label, _preset.Value == p ? _presetActiveStyle : _presetStyle))
                ApplyPreset(p);
        }

        private void DrawToggle(string label, ConfigEntry<bool> entry)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle, GUILayout.Height(24f));
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(entry.Value ? "ON" : "OFF", entry.Value ? _pillOnStyle : _pillOffStyle))
                entry.Value = !entry.Value;
            GUILayout.EndHorizontal();
        }

        private bool TryParseFlexibleFloat(string text, out float value)
        {
            value = 0f;
            if (string.IsNullOrWhiteSpace(text)) return false;
            string clean = text.Trim().Replace(',', '.');
            return float.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
        }

        private void DrawFloatSlider(string label, ConfigEntry<float> entry, float min, float max, string fmt = "F2", bool asPercent = false, string suffix = "")
        {
            string key = entry.Definition.Key;
            float displayVal = asPercent ? entry.Value * 100f : entry.Value;
            float displayMin = asPercent ? min * 100f : min;
            float displayMax = asPercent ? max * 100f : max;

            if (!_editBuffers.ContainsKey(key) ||
                !_lastRenderedFloats.TryGetValue(key, out float prevVal) ||
                Mathf.Abs(prevVal - entry.Value) > 0.0005f)
            {
                _editBuffers[key] = asPercent ? Mathf.RoundToInt(displayVal).ToString(CultureInfo.InvariantCulture) : displayVal.ToString(fmt, CultureInfo.InvariantCulture);
                _lastRenderedFloats[key] = entry.Value;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            string typed = GUILayout.TextField(_editBuffers[key], 8, _inputStyle, GUILayout.Width(58f), GUILayout.Height(21f));
            if (asPercent) GUILayout.Label("%", _labelStyle, GUILayout.Width(16f), GUILayout.Height(22f));
            else if (!string.IsNullOrEmpty(suffix)) GUILayout.Label(suffix, _labelStyle, GUILayout.Width(28f), GUILayout.Height(22f));
            GUILayout.EndHorizontal();

            if (typed != _editBuffers[key])
            {
                _editBuffers[key] = typed;
                if (TryParseFlexibleFloat(typed, out float parsed))
                {
                    float clampedDisplay = Mathf.Clamp(parsed, displayMin, displayMax);
                    float realVal = asPercent ? clampedDisplay / 100f : clampedDisplay;
                    entry.Value = realVal;
                    _lastRenderedFloats[key] = realVal;
                }
            }

            float v = GUILayout.HorizontalSlider(entry.Value, min, max);
            if (Mathf.Abs(v - entry.Value) > 0.0005f)
            {
                entry.Value = v;
                _lastRenderedFloats[key] = v;
                float dv = asPercent ? v * 100f : v;
                _editBuffers[key] = asPercent ? Mathf.RoundToInt(dv).ToString(CultureInfo.InvariantCulture) : dv.ToString(fmt, CultureInfo.InvariantCulture);
            }
        }

        private void DrawIntSlider(string label, ConfigEntry<int> entry, int min, int max, string suffix = "")
        {
            string key = entry.Definition.Key;
            if (!_editBuffers.ContainsKey(key) ||
                !_lastRenderedInts.TryGetValue(key, out int prevVal) ||
                prevVal != entry.Value)
            {
                _editBuffers[key] = entry.Value.ToString(CultureInfo.InvariantCulture);
                _lastRenderedInts[key] = entry.Value;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _labelStyle, GUILayout.Height(22f));
            GUILayout.FlexibleSpace();
            string typed = GUILayout.TextField(_editBuffers[key], 6, _inputStyle, GUILayout.Width(58f), GUILayout.Height(21f));
            if (!string.IsNullOrEmpty(suffix)) GUILayout.Label(suffix, _labelStyle, GUILayout.Width(30f), GUILayout.Height(22f));
            GUILayout.EndHorizontal();

            if (typed != _editBuffers[key])
            {
                _editBuffers[key] = typed;
                if (int.TryParse(typed.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    int clamped = Mathf.Clamp(parsed, min, max);
                    entry.Value = clamped;
                    _lastRenderedInts[key] = clamped;
                }
            }

            int v = Mathf.RoundToInt(GUILayout.HorizontalSlider(entry.Value, min, max));
            if (v != entry.Value)
            {
                entry.Value = v;
                _lastRenderedInts[key] = v;
                _editBuffers[key] = v.ToString(CultureInfo.InvariantCulture);
            }
        }

        private float DrawColorChannelRow(string key, string chLabel, float current)
        {
            if (!_editBuffers.ContainsKey(key) ||
                !_lastRenderedFloats.TryGetValue(key, out float prevVal) ||
                Mathf.Abs(prevVal - current) > 0.002f)
            {
                _editBuffers[key] = current.ToString("F2", CultureInfo.InvariantCulture);
                _lastRenderedFloats[key] = current;
            }

            GUILayout.BeginHorizontal();
            GUILayout.Label(chLabel, _labelStyle, GUILayout.Width(18f), GUILayout.Height(20f));
            float sl = GUILayout.HorizontalSlider(current, 0f, 1.3f);
            string typed = GUILayout.TextField(_editBuffers[key], 6, _inputStyle, GUILayout.Width(50f), GUILayout.Height(20f));
            GUILayout.EndHorizontal();

            if (Mathf.Abs(sl - current) > 0.002f)
            {
                _lastRenderedFloats[key] = sl;
                _editBuffers[key] = sl.ToString("F2", CultureInfo.InvariantCulture);
                return sl;
            }
            if (typed != _editBuffers[key])
            {
                _editBuffers[key] = typed;
                if (TryParseFlexibleFloat(typed, out float parsed))
                {
                    float clamped = Mathf.Clamp(parsed, 0f, 1.3f);
                    _lastRenderedFloats[key] = clamped;
                    return clamped;
                }
            }
            return current;
        }

        private void DrawTabSensor()
        {
            GUILayout.Label(Tr("GENERAL", "ОСНОВНОЕ"), _sectionStyle);
            DrawToggle(Tr("Enable mod", "Включить мод"), _enabled);
            DrawToggle(Tr("360° camera (+-88° pitch)", "Камера 360° (+-88° вертикаль)"), _unlock360Camera);
            DrawToggle(Tr("Cockpit / drone view only", "Только вид из камеры дрона"), _onlyFirstPerson);

            GUILayout.Space(8f);
            GUILayout.Label(Tr("GPU RESOLUTION & PIXELATION", "GPU РАЗРЕШЕНИЕ И ПИКСЕЛИЗАЦИЯ"), _sectionStyle);
            DrawToggle(Tr("Pixelation / Resolution scale", "Пикселизация / Снижение разрешения"), _enablePixelation);
            if (_enablePixelation.Value)
            {
                DrawFloatSlider(Tr("Resolution scale", "Масштаб разрешения"), _resolutionScale, 0.08f, 1.0f, "F0", asPercent: true);
                DrawToggle(Tr("Crisp pixels (Point filter)", "Чёткие пиксели (Point)"), _pointFilterPixelation);
            }

            GUILayout.Space(8f);
            GUILayout.Label(Tr("GPU CAMERA FRAMERATE", "GPU ЧАСТОТА КАДРОВ КАМЕРЫ"), _sectionStyle);
            DrawToggle(Tr("Limit camera FPS", "Ограничение FPS камеры"), _enableFpsLimit);
            if (_enableFpsLimit.Value)
                DrawIntSlider(Tr("Camera FPS (0 = max)", "FPS камеры (0 = макс)"), _targetFps, 0, 60, "fps");
        }

        private void DrawTabColor()
        {
            GUILayout.Label(Tr("GPU COLOR GRADING", "GPU ЦВЕТОКОРРЕКЦИЯ"), _sectionStyle);
            DrawToggle(Tr("Enable color grading", "Включить цветокоррекцию"), _enableColorGrading);
            if (_enableColorGrading.Value)
            {
                DrawFloatSlider(Tr("Saturation", "Насыщенность"), _saturation, 0f, 1.5f);
                DrawFloatSlider(Tr("Contrast", "Контраст"), _contrast, 0.5f, 2.0f);
                DrawFloatSlider(Tr("Brightness", "Яркость"), _brightness, -0.4f, 0.4f);
                DrawToggle(Tr("Invert colors (BHOT)", "Инверсия цветов (BHOT)"), _invertColors);

                GUILayout.Space(6f);
                GUILayout.BeginHorizontal();
                GUILayout.Label(Tr("Color Tint (R / G / B)", "Оттенок (R / G / B)"), _sectionStyle);
                GUILayout.FlexibleSpace();
                Color c = _colorTint.Value;
                _uiSwatchTex.SetPixel(0, 0, c);
                _uiSwatchTex.Apply();
                GUILayout.Box(_uiSwatchTex, GUILayout.Width(42f), GUILayout.Height(16f));
                GUILayout.EndHorizontal();

                float r = DrawColorChannelRow("TintR", "R", c.r);
                float g = DrawColorChannelRow("TintG", "G", c.g);
                float b = DrawColorChannelRow("TintB", "B", c.b);
                if (Mathf.Abs(r - c.r) > 0.002f || Mathf.Abs(g - c.g) > 0.002f || Mathf.Abs(b - c.b) > 0.002f)
                    _colorTint.Value = new Color(r, g, b, 1f);
            }

            GUILayout.Space(8f);
            GUILayout.Label(Tr("GPU COLOR DEPTH (LUT POSTERIZATION)", "GPU ДИАПАЗОН ЦВЕТОВ (LUT)"), _sectionStyle);
            DrawToggle(Tr("Reduce color depth", "Уменьшение диапазона цветов"), _enableColorLevels);
            if (_enableColorLevels.Value)
                DrawIntSlider(Tr("Levels per channel", "Уровней на канал"), _colorLevels, 2, 256);
        }

        private void DrawTabSignal()
        {
            GUILayout.Label(Tr("DATALINK & SIGNAL", "ДАТАЛИНК И СИГНАЛ"), _sectionStyle);
            DrawToggle(Tr("Dynamic signal quality", "Динамический сигнал"), _enableDynamicSignal);
            if (_enableDynamicSignal.Value)
            {
                GUILayout.Space(4f);
                GUILayout.Label(Tr("Signal source:", "Источник сигнала:"), _labelStyle);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("Datalink Network", _signalMode.Value == DatalinkSignalMode.DatalinkNetwork ? _tabActiveStyle : _tabStyle))
                    _signalMode.Value = DatalinkSignalMode.DatalinkNetwork;
                if (GUILayout.Button("Launch Point", _signalMode.Value == DatalinkSignalMode.LaunchPoint ? _tabActiveStyle : _tabStyle))
                    _signalMode.Value = DatalinkSignalMode.LaunchPoint;
                GUILayout.EndHorizontal();

                GUILayout.Space(6f);
                if (_signalMode.Value == DatalinkSignalMode.DatalinkNetwork)
                {
                    DrawFloatSlider(Tr("Max datalink range", "Макс. дальность связи"), _datalinkMaxRangeKm, 15f, 120f, "F0", suffix: "km");
                    DrawToggle(Tr("Freeze feed at 0% signal", "Заморозить кадр при 0% сигнала"), _freezeOnSignalLoss);
                }
                DrawFloatSlider(Tr("Weak signal interference", "Сила помех при слабом сигнале"), _signalDegradationStrength, 0f, 2f);
            }
        }

        private void DrawTabOverlayAudio()
        {
            GUILayout.Label(Tr("OVERLAY & OPTICS", "ОВЕРЛЕЙ И ОПТИКА"), _sectionStyle);
            DrawToggle(Tr("Scanlines", "Сканлайны"), _enableScanlines);
            DrawToggle(Tr("Digital grain / noise", "Цифровое зерно / шум"), _enableNoise);
            DrawToggle(Tr("Interference glitches", "Полосы помех (глитчи)"), _enableGlitches);
            DrawToggle(Tr("Lens vignette", "Виньетка оптики"), _enableVignette);
            DrawToggle(Tr("Viewfinder brackets", "Уголки видоискателя"), _showOpticsFrame);
            DrawToggle(Tr("Corner telemetry", "Телеметрия в углу"), _showTelemetry);
            DrawToggle(Tr("Blinking ● REC indicator", "Индикатор ● REC"), _showRecIndicator);
            DrawFloatSlider(Tr("Overlay intensity", "Интенсивность оверлея"), _effectIntensity, 0f, 2f);

            GUILayout.Space(8f);
            GUILayout.Label(Tr("GIMBAL SERVO AUDIO", "ЗВУК СЕРВОПРИВОДА"), _sectionStyle);
            DrawToggle(Tr("Camera movement sound", "Звук движения камеры"), _servoSoundEnabled);
            if (_servoSoundEnabled.Value)
            {
                DrawFloatSlider(Tr("Servo volume", "Громкость серво"), _servoVolume, 0f, 1f, "F0", asPercent: true);
                DrawFloatSlider(Tr("Sensitivity", "Чувствительность"), _servoSensitivity, 0.2f, 3f);
            }
        }

        private void OnDestroy()
        {
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            if (_jamHookedAircraft != null)
                _jamHookedAircraft.onJam -= OnAircraftJammed;
            _harmony?.UnpatchSelf();
            _renderPass?.Dispose();
            if (_volumeObj != null) Destroy(_volumeObj);
            if (_urpProfile != null) Destroy(_urpProfile);
            if (_lutTex != null) Destroy(_lutTex);
            if (_canvasObj != null) Destroy(_canvasObj);
            if (_scanlineTex != null) Destroy(_scanlineTex);
            if (_noiseTex != null) Destroy(_noiseTex);
            if (_vignetteTex != null) Destroy(_vignetteTex);
            if (_barTex != null) Destroy(_barTex);
            if (_solidWhiteTex != null) Destroy(_solidWhiteTex);
            if (_uiBgTex != null) Destroy(_uiBgTex);
            if (_uiAccentTex != null) Destroy(_uiAccentTex);
            if (_uiBtnTex != null) Destroy(_uiBtnTex);
            if (_uiBtnHoverTex != null) Destroy(_uiBtnHoverTex);
            if (_uiOffTex != null) Destroy(_uiOffTex);
            if (_uiSwatchTex != null) Destroy(_uiSwatchTex);
            if (_uiInputTex != null) Destroy(_uiInputTex);
            if (_servoClip != null) Destroy(_servoClip);
            if (_endStopClip != null) Destroy(_endStopClip);
        }
    }
}
