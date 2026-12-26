// Baseline stage 4: bypass Unity's built-in VR completely (it hands SteamVR a black frame in this game).
// The mod talks to SteamVR itself, like the original SteamVR plugin for Unity 5.0-5.3 did:
//   main thread:   read the latest head pose, render each eye with an ordinary camera into its own texture
//   render thread: Submit both eye textures to SteamVR, then WaitGetPoses (paces the game to the headset)
// Submitting from Unity's render thread (via GL.IssuePluginEvent) keeps us off the D3D11 context Unity is using.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using Valve.VR;
using CameraManager = Playful.SuperLucky.Camera.CameraManager;
using FlatscreenHUDCamera = Playful.SuperLucky.Camera.FlatscreenHUDCamera;
using LodSettings = Playful.SuperLucky.Utilities.LodSettings;

namespace NSLTVR
{
    internal class OwnVR : MonoBehaviour
    {
        private delegate void RenderEventFn(int eventId);
        private static readonly RenderEventFn s_fn = OnRenderEvent;
        private static readonly IntPtr s_fnPtr = Marshal.GetFunctionPointerForDelegate(s_fn);
        private static IntPtr[] s_tex = new IntPtr[2];
        private static VRTextureBounds_t s_bounds;
        private static int s_submitErrors, s_submits, s_lateEvents;
        // Render-thread timing of the OpenVR calls (Stopwatch ticks), summed between the 10 s log lines.
        private static long s_tSubmit, s_tHandoff, s_tPoses, s_tGap, s_tLastPoseEnd; private static int s_tN;
        private static volatile int s_phase;   // 0 idle, 1 submit, 2 handoff, 3 WaitGetPoses (render thread)
        private static EVRCompositorError s_lastErr;

        private readonly TrackedDevicePose_t[] _render = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        private readonly TrackedDevicePose_t[] _game = new TrackedDevicePose_t[0];
        private GameObject _root;
        private Camera[] _eyes = new Camera[2];
        private RenderTexture[] _rt = new RenderTexture[2];
        private Vector3[] _rawEyePos = new Vector3[2];  // Raw unscaled eye positions from OpenVR
        private Vector3[] _eyePos = new Vector3[2];     // Scaled eye positions (updated each frame)
        private Quaternion[] _eyeRot = { Quaternion.identity, Quaternion.identity };
        private float[][] _tan = new float[2][];
        private Camera _game3d;
        private int _origCullingMask;
        private CameraClearFlags _origClearFlags;
        private bool _desktopMirrored;
        private float _nextScan, _nextLog = 10f, _nextShot = 20f;
        private int _shot, _frames;
        private bool _ok;
		private float _rigYaw;
        private bool _rigYawInit;
        private bool _snapStickReady = true;
        private float _manualSnapOffset;
		private Transform _lucky;
		private float _lastTargetYaw;
        private bool _hasLastTargetYaw;
		internal static float CurrentRigYaw;
        internal static float CurrentGameYaw;
        public static float CurrentZoomDistance = Plugin.ZoomDefaultDistance.Value;
		public static float CurrentPitchAngle = 30f;
		
		private int _cachedZoomCamId = -1;

        private static bool _camInvertLookedUp;
        private static System.Reflection.FieldInfo _psHorizField;
        private static System.Reflection.FieldInfo _psVertField;
        private static System.Reflection.PropertyInfo _psInstProp;
        private static System.Reflection.FieldInfo _psInstField;
        private static System.Type _framingCamType;
        private static System.Reflection.FieldInfo _fcOrbitField;
        private static System.Reflection.FieldInfo _fcPitchField;

        // Cached Antialiasing reflection fields to avoid per-frame GetComponent/GetFields overhead
        private Component _cachedSrcAa = null;
        private Component _cachedEyeAaL = null;
        private Component _cachedEyeAaR = null;
        private System.Reflection.FieldInfo[] _cachedAaFields = null;
        private System.Reflection.FieldInfo _cachedEnabledField = null;
        private System.Reflection.FieldInfo _cachedModeField = null;
        private bool _aaComponentsCached = false;
        
        // Debounce/cooldown for RenderTexture recreation to prevent rapid changes
        private float _lastRtRecreateTime = -100f;
        private int _lastRtWidth = 0, _lastRtHeight = 0;
        private int _lastRtMsaa = 0;
        private const float RT_RECREATE_COOLDOWN = 0.5f; // 500ms cooldown between recreations

        private static void EnsureCameraInvertReflection()
        {
            if (_camInvertLookedUp) return;
            _camInvertLookedUp = true;
            var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
            var psType = HarmonyLib.AccessTools.TypeByName("PersistentSettings");
            if (psType != null)
            {
                _psHorizField = psType.GetField("HorizontalCameraInputInverted", flags);
                _psVertField = psType.GetField("VerticalCameraInputInverted", flags);
                _psInstProp = psType.GetProperty("Instance", flags) ?? psType.GetProperty("Current", flags);
                if (_psInstProp == null)
                    _psInstField = psType.GetField("Instance", flags) ?? psType.GetField("Current", flags) ?? psType.GetField("_instance", flags);
            }
            _framingCamType = HarmonyLib.AccessTools.TypeByName("Playful.SuperLucky.Camera.FramingCamera");
            if (_framingCamType != null)
            {
                _fcOrbitField = _framingCamType.GetField("IsOrbitInverted", flags);
                _fcPitchField = _framingCamType.GetField("IsPitchInverted", flags);
            }
        }

        private static bool ReadCameraInvertFlag(System.Reflection.FieldInfo psField, System.Reflection.FieldInfo fcField)
        {
            EnsureCameraInvertReflection();
            try
            {
                if (psField != null)
                {
                    if (psField.IsStatic)
                        return (bool)psField.GetValue(null);
                    object inst = _psInstProp != null ? _psInstProp.GetValue(null, null) : (_psInstField != null ? _psInstField.GetValue(null) : null);
                    if (inst != null)
                        return (bool)psField.GetValue(inst);
                }
                if (_framingCamType != null && fcField != null && UnityEngine.Camera.main != null)
                {
                    var fc = UnityEngine.Camera.main.GetComponent(_framingCamType);
                    if (fc != null)
                        return (bool)fcField.GetValue(fc);
                }
            }
            catch { }
            return false;
        }

        public static bool IsGameCameraXInverted() { return ReadCameraInvertFlag(_psHorizField, _fcOrbitField); }
        public static bool IsGameCameraYInverted() { return ReadCameraInvertFlag(_psVertField, _fcPitchField); }

		      // Connecting to SteamVR waits until the game's startup loading is over. Connected but frozen for seconds
        // (the "bootstrapper" scenes stall 3-4 s each), SteamVR treated the game as stalled and opened its
        // "Resume Game" menu over it at every launch.
        private bool _initTried;
        private float _calmSince;
        private int _firstFrames, _depthLogs;
        private float _initAt = -100f;
        private bool _lastDash;
        private int _dashLogs;

        private void TryDeferredInit()
        {
            if (_initTried) return;
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            bool loading = scene.StartsWith("bootstrapper", StringComparison.OrdinalIgnoreCase) || scene == "BlankScene" || Time.unscaledDeltaTime > 0.1f;
            float now = Time.realtimeSinceStartup;
            if (loading) _calmSince = now;
            if (now - _calmSince < 2f && now < 90f) return;   // 2 s without a freeze; give up waiting after 90 s
            _initTried = true;
            Plugin.Log.LogInfo("OWNVR: startup loading done (scene '" + scene + "'), connecting to SteamVR.");
            InitVR();
        }

        private void InitVR()
        {
            var err = EVRInitError.None;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            OpenVR.Init(ref err, EVRApplicationType.VRApplication_Scene);
            long tInit = sw.ElapsedMilliseconds;
            if (err == EVRInitError.None) RemoveOldLibraryEntry();
            if (err == EVRInitError.None)
            {
                _initAt = Time.realtimeSinceStartup;
                var key = new System.Text.StringBuilder(256);
                var aerr = OpenVR.Applications.GetApplicationKeyByProcessId((uint)System.Diagnostics.Process.GetCurrentProcess().Id, key, 256);
                Plugin.Log.LogInfo("DASHTRACE after Init: appKey='" + key + "' (" + aerr + ") dashboard=" + OpenVR.Overlay.IsDashboardVisible() +
                    " sceneFocus=" + OpenVR.Compositor.GetCurrentSceneFocusProcess());
            }
            if (err != EVRInitError.None) { Plugin.Log.LogError("OWNVR: OpenVR.Init failed: " + err); return; }
            OpenVR.Compositor.SetTrackingSpace(ETrackingUniverseOrigin.TrackingUniverseSeated);
            if (Plugin.EnableControllers.Value)
                VRControllers.InitActions(System.IO.Path.Combine(System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location), "input\\actions.json"));
            long tInput = sw.ElapsedMilliseconds;

            uint w = 0, h = 0;
            OpenVR.System.GetRecommendedRenderTargetSize(ref w, ref h);
            // "(Clone)" + LodSettings(IgnoreMe): keeps the game's GlobalLod system from switching our panel off.
            _root = new GameObject("NSLTVR_OwnRoot(Clone)");
            DontDestroyOnLoad(_root);
            _root.AddComponent<LodSettings>().SizeOverride = LodSettings.SizeCategory.IgnoreMe;
            CreateUi();
            Plugin.Log.LogInfo("OWNVR overlay layer " + OverlayLayer + " is named '" + LayerMask.LayerToName(OverlayLayer) + "'");
            _hands = new OwnHands(_root.transform);
            CreateLoadingOverlay();
            for (int i = 0; i < 2; i++)
            {
                var eye = i == 0 ? EVREye.Eye_Left : EVREye.Eye_Right;
                int targetMsaa = Mathf.ClosestPowerOfTwo(Mathf.Clamp(Plugin.EyeMSAA.Value, 1, 8));
                float resScale = Mathf.Clamp(Plugin.EyeResolutionScale.Value, 0.5f, 2.5f);
                int targetW = Mathf.Max(64, Mathf.RoundToInt(w * resScale));
                int targetH = Mathf.Max(64, Mathf.RoundToInt(h * resScale));
                _rt[i] = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                _rt[i].name = "NSLTVR_Own" + eye;
                _rt[i].antiAliasing = targetMsaa;
                _rt[i].Create();
                s_tex[i] = _rt[i].GetNativeTexturePtr();

                var go = new GameObject("NSLTVR_Own" + eye);
                go.transform.SetParent(_root.transform, false);
                Camera c = go.AddComponent<Camera>();
                c.enabled = false;               // rendered manually
                c.stereoTargetEye = StereoTargetEyeMask.None;
                c.targetTexture = _rt[i];
                c.allowMSAA = (targetMsaa > 1);
                c.nearClipPlane = 0.05f;
                go.AddComponent<OwnOpaqueGrab>();   // per-eye scene copy for water/glass refraction
                _eyes[i] = c;

                float l = 0, r = 0, t = 0, b = 0;
                OpenVR.System.GetProjectionRaw(eye, ref l, ref r, ref t, ref b);
                _tan[i] = new[] { l, r, t, b };
                var m = OpenVR.System.GetEyeToHeadTransform(eye);
                ToUnity(m, out _rawEyePos[i], out _eyeRot[i]);
                // Store raw unscaled eye position - we'll multiply by WorldScale dynamically each frame
                float worldScale = Plugin.WorldScale.Value;
                _eyePos[i] = _rawEyePos[i] * worldScale;
                Plugin.Log.LogInfo(string.Format("OWNVR eye {0}: tan l={1:0.000} r={2:0.000} t={3:0.000} b={4:0.000} pos={5} rot={6} raw=[{7:0.000} {8:0.000} {9:0.000} | {10:0.000} {11:0.000} {12:0.000} | {13:0.000} {14:0.000} {15:0.000}]",
                    eye, l, r, t, b, _eyePos[i].ToString("F4"), _eyeRot[i].eulerAngles, m.m0, m.m1, m.m2, m.m4, m.m5, m.m6, m.m8, m.m9, m.m10));
            }
            // Unity renders into textures bottom-up on D3D; SteamVR reads them top-down.
            s_bounds = new VRTextureBounds_t { uMin = 0f, uMax = 1f, vMin = Plugin.OwnFlipV.Value ? 1f : 0f, vMax = Plugin.OwnFlipV.Value ? 0f : 1f };
            _ok = true;
            Plugin.Log.LogInfo("OWNVR init timing ms: OpenVR.Init=" + tInit + " input=" + (tInput - tInit) + " rest=" + (sw.ElapsedMilliseconds - tInput));
            Plugin.Log.LogInfo(string.Format("OWNVR: ready. eye {0}x{1} tanL=({2:0.00},{3:0.00},{4:0.00},{5:0.00}) ipd={6:0.000}",
                w, h, _tan[0][0], _tan[0][1], _tan[0][2], _tan[0][3], _eyePos[1].x - _eyePos[0].x));
        }

        // Up to v1.0.2 the mod played VR only from its own "New Super Lucky's Tale VR" entry in SteamVR's library
        // (app key nsltvr.mod.game). Since v1.1 Steam's normal entry plays in VR, so that entry is removed again.
        private const string OldVRAppKey = "nsltvr.mod.game";

        private static void RemoveOldLibraryEntry()
        {
            try
            {
                string dir = System.IO.Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
                string manifest = System.IO.Path.Combine(dir, "nsltvr.vrmanifest");
                if (OpenVR.Applications.IsApplicationInstalled(OldVRAppKey) && System.IO.File.Exists(manifest))
                    Plugin.Log.LogInfo("OWNVR removed the old 'New Super Lucky's Tale VR' SteamVR library entry: " + OpenVR.Applications.RemoveApplicationManifest(manifest));
                foreach (var f in new[] { "nsltvr.vrmanifest", "nsltvr_header.jpg", "nsltvr_capsule.jpg" })
                {
                    string p = System.IO.Path.Combine(dir, f);
                    if (System.IO.File.Exists(p)) System.IO.File.Delete(p);
                }
            }
            catch (Exception ex) { Plugin.Log.LogWarning("OWNVR removing the old SteamVR library entry failed: " + ex.Message); }
        }

        // Runs on Unity's render thread, after the eye cameras' rendering has been processed.
        private static void OnRenderEvent(int id)
        {
            if (id == 2)
            {
                // Final event: release SteamVR's shared textures on the same thread that created them.
                try
                {
                    if (OpenVR.Compositor != null) OpenVR.Compositor.ClearLastSubmittedFrame();
                    OpenVR.Shutdown();
                    QuitTrace("render thread: OpenVR shut down");
                }
                catch (Exception e) { QuitTrace("render thread shutdown failed: " + e.Message); }
                return;
            }
            if (s_quitting) { if (s_lateEvents++ < 5) QuitTrace("render event after quit"); return; }
            if (id == 3)
            {
                try
                {
                    if (s_overlay != 0 && OpenVR.Overlay != null)
                    {
                        // Match Unity's active color space to prevent color artifacts
                        var ot = new Texture_t { handle = s_uiTexPtr, eType = ETextureType.DirectX, eColorSpace = QualitySettings.activeColorSpace == ColorSpace.Linear ? EColorSpace.Linear : EColorSpace.Gamma };
                        OpenVR.Overlay.SetOverlayTexture(s_overlay, ref ot);
                    }
                }
                catch (Exception) { }
                return;
            }
            try
            {
                var comp = OpenVR.Compositor;
                if (comp == null) return;
                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                if (s_tLastPoseEnd != 0) s_tGap += t0 - s_tLastPoseEnd;
                s_phase = 1;
                for (int i = 0; i < 2; i++)
                {
                    var tex = new Texture_t { handle = s_tex[i], eType = ETextureType.DirectX, eColorSpace = EColorSpace.Auto };
                    var e = comp.Submit(i == 0 ? EVREye.Eye_Left : EVREye.Eye_Right, ref tex, ref s_bounds, EVRSubmitFlags.Submit_Default);
                    if (e != EVRCompositorError.None) { s_submitErrors++; s_lastErr = e; } else s_submits++;
                }
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_phase = 2;
                comp.PostPresentHandoff();
                long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_phase = 3;
                comp.WaitGetPoses(s_poseBuf, s_gameBuf);
                long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
                s_phase = 0;
                s_tSubmit += t1 - t0; s_tHandoff += t2 - t1; s_tPoses += t3 - t2; s_tLastPoseEnd = t3; s_tN++;
            }
            catch (Exception) { s_submitErrors++; }
        }
        private static readonly TrackedDevicePose_t[] s_poseBuf = new TrackedDevicePose_t[OpenVR.k_unMaxTrackedDeviceCount];
        private static readonly TrackedDevicePose_t[] s_gameBuf = new TrackedDevicePose_t[0];

        private void Update()
        {
            QualitySettings.vSyncCount = 0;
            Application.targetFrameRate = -1;
            Application.runInBackground = true;
            TryDeferredInit();
            if (!_ok) return;
            System.Threading.Interlocked.Exchange(ref s_beat, System.Diagnostics.Stopwatch.GetTimestamp());
            float t = Time.realtimeSinceStartup;
            if (t - _initAt < 20f && OpenVR.Overlay != null)
            {
                bool dash = OpenVR.Overlay.IsDashboardVisible();
                if (dash != _lastDash || _dashLogs == 0)
                {
                    _dashLogs++;
                    Plugin.Log.LogInfo(string.Format("DASHTRACE t+{0:0.00}s dashboard={1} submits={2} frames={3}", t - _initAt, dash, s_submits, _firstFrames));
                }
                _lastDash = dash;
            }
            if (t >= _nextScan)
            {
                _nextScan = t + 0.5f;
                Camera best = null;
                var cm = CameraManager.Instance;
                if (cm != null && cm.GetCameraGameObject() != null) best = cm.GetCameraGameObject().GetComponent<Camera>();
                if (best == null)
                {
                    foreach (var c in Camera.allCameras)
                    {
                        if (c.name.StartsWith("NSLTVR_") || c.targetTexture != null || (c.cullingMask & 1) == 0) continue;
                        if (best == null || c.depth > best.depth) best = c;
                    }
                }
                if (best != null && best != _game3d)
                {
                    var sb = new System.Text.StringBuilder();
                    foreach (var comp in best.GetComponents<Component>()) sb.Append(comp.GetType().FullName).Append(' ');
                    Plugin.Log.LogInfo("OWNVR game camera: " + best.name + " depthTex=" + best.depthTextureMode + " path=" + best.actualRenderingPath + " components: " + sb);
                }
                if (best != null && best != _game3d)
                {
                    // Restore culling mask from previous camera before switching
                    if (_game3d != null && _desktopMirrored)
                    {
                        _game3d.cullingMask = _origCullingMask;
                        _desktopMirrored = false;
                    }
                    
                    _game3d = best;
                    _origCullingMask = best.cullingMask;
                    _origClearFlags = best.clearFlags;
                    
                    // Reset cached Antialiasing components when game camera changes
                    _aaComponentsCached = false;
                    _cachedSrcAa = null;
                    _cachedEyeAaL = null;
                    _cachedEyeAaR = null;
                }
                ScanUi();
                KeepOverlayOffDesktop();
                RecordUi();
            }
            if (Input.GetKeyDown(Plugin.KeyRecenter.Value)) Recenter();
			if (Input.GetKeyDown(Plugin.KeyYawMode.Value))
            {
                var next = (YawFollowMode)(((int)Plugin.YawMode.Value + 1) % 3);
                Plugin.YawMode.Value = next;
                _rigYawInit = false;
				_hasLastTargetYaw = false;
				_manualSnapOffset = 0f;
            }
            if (Environment.GetEnvironmentVariable("NSLTVR_DIALOGTEST") != null && Input.GetKeyDown(KeyCode.F5))
            {
                Plugin.Log.LogInfo("DIALOGTEST: opening exit confirmation");
                Playful.SuperLucky.Ui.UiDialogueBox.ShowDialogue("dialog_warning", "Menu_Warning", "dialog_yes", "dialog_no", null);
                _dialogTraceUntil = t + 4f;
            }
            if (Environment.GetEnvironmentVariable("NSLTVR_DIALOGTEST") != null && Input.GetKeyDown(KeyCode.F3))
            {
                // Photograph each controller (with its guide labels) from 35 cm above/behind, as a player would see it.
                foreach (var handName in new[] { "NSLTVR_HandLeftHand", "NSLTVR_HandRightHand" })
                {
                    var hand = GameObject.Find(handName);
                    if (hand == null) { Plugin.Log.LogInfo("GUIDETEST " + handName + " not found"); continue; }
                    var go = new GameObject("NSLTVR_GuideShot");
                    var cam = go.AddComponent<Camera>();
                    cam.enabled = false;
                    cam.cullingMask = 1 << OverlayLayer;
                    cam.clearFlags = CameraClearFlags.SolidColor;
                    cam.backgroundColor = new Color(0.35f, 0.3f, 0.25f, 1f);
                    cam.nearClipPlane = 0.01f;
                    cam.fieldOfView = 50f;
                    var rt = new RenderTexture(1024, 768, 24);
                    cam.targetTexture = rt;
                    Vector3 target = hand.transform.TransformPoint(new Vector3(0f, 0.02f, -0.06f));
                    go.transform.position = target + hand.transform.TransformDirection(new Vector3(0f, 0.25f, -0.25f));
                    go.transform.rotation = Quaternion.LookRotation(target - go.transform.position, hand.transform.up);
                    var hands = _hands;
                    if (hands != null) hands.Update(_render, go.transform.position);   // labels face this camera
                    cam.Render();
                    VRController.SaveRT(rt, System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots\\guide_" + handName + ".png"), true);
                    cam.targetTexture = null;
                    Destroy(rt);
                    Destroy(go);
                    Plugin.Log.LogInfo("GUIDETEST saved " + handName);
                }
            }
            if (Environment.GetEnvironmentVariable("NSLTVR_DIALOGTEST") != null && Input.GetKeyDown(KeyCode.F4))
            {
                VRController.SaveRT(_uiTex, System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots\\panel_play.png"), false);
                if (_game3d != null)
                    foreach (var r in _game3d.GetComponentsInChildren<Renderer>(true))
                        Plugin.Log.LogInfo(string.Format("GHOSTTEST camera child '{0}' active={1} enabled={2} layer={3} shader={4} localPos={5}", r.name,
                            r.gameObject.activeInHierarchy, r.enabled, r.gameObject.layer, r.sharedMaterial != null ? r.sharedMaterial.shader.name : "-", r.transform.localPosition));
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    if (r.sharedMaterial == null || r.sharedMaterial.shader.name.IndexOf("Water", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    var sb = new System.Text.StringBuilder("GHOSTTEST water '" + r.name + "' enabled=" + r.enabled + " shader=" + r.sharedMaterial.shader.name + " comps:");
                    foreach (var comp in r.GetComponents<Component>()) sb.Append(' ').Append(comp.GetType().FullName);
                    foreach (var mat in r.sharedMaterials)
                    {
                        if (mat == null) continue;
                        sb.Append(" | mat '" + mat.name + "' kw=" + string.Join(",", mat.shaderKeywords) + " tex:");
                        foreach (var p in new[] { "_MainTex", "_ReflectionTex", "_ReflectionTexture", "_RefractionTex", "_GrabTexture", "_BackgroundTexture", "_CameraOpaqueTexture",
                            "_ScreenTex", "_DistortTex", "_Cube", "_ReflectionCube", "_BumpMap", "_NormalMap", "_DepthTex" })
                            if (mat.HasProperty(p)) sb.Append(' ').Append(p).Append('=').Append(mat.GetTexture(p) != null ? mat.GetTexture(p).name : "null");
                    }
                    Plugin.Log.LogInfo(sb.ToString());
                }
                foreach (var gname in new[] { "_GrabTexture", "_ReflectionTex", "_RefractionTex", "_CameraDepthTexture", "_GrabPassTex", "_WaterGrab", "_BackgroundTexture" })
                {
                    var gt = Shader.GetGlobalTexture(gname);
                    Plugin.Log.LogInfo("GHOSTTEST global " + gname + " = " + (gt != null ? gt.name + " " + gt.width + "x" + gt.height : "null"));
                }
                Vector3 eye = _eyes[0] != null ? _eyes[0].transform.position : Vector3.zero;
                foreach (var r in FindObjectsOfType<Renderer>())
                {
                    if (!r.enabled || r.sharedMaterial == null) continue;
                    float dist = Mathf.Sqrt(r.bounds.SqrDistance(eye));
                    string sh = r.sharedMaterial.shader.name;
                    if (r.sharedMaterial.renderQueue >= 2450 || sh.IndexOf("See", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        sh.IndexOf("Ghost", StringComparison.OrdinalIgnoreCase) >= 0 || sh.IndexOf("Outline", StringComparison.OrdinalIgnoreCase) >= 0)
                        if (dist < 40f)
                            Plugin.Log.LogInfo(string.Format("GHOSTTEST transparent '{0}' (root '{1}') shader={2} queue={3} dist={4:0.0} layer={5} mats={6}",
                                r.name, r.transform.root.name, sh, r.sharedMaterial.renderQueue, dist, r.gameObject.layer, r.sharedMaterials.Length));
                }
                foreach (var cv in FindObjectsOfType<Canvas>())
                    if (cv.isRootCanvas && cv.enabled && cv.gameObject.activeInHierarchy)
                        Plugin.Log.LogInfo("GHOSTTEST canvas '" + cv.name + "' mode=" + cv.renderMode + " cam=" + (cv.worldCamera != null ? cv.worldCamera.name : "-") + " layer=" + cv.gameObject.layer);
            }
            if (t < _dialogTraceUntil && t >= _nextDialogTrace)
            {
                _nextDialogTrace = t + 0.25f;
                if (_dialogTraceUntil - t < 2.6f && _dialogTraceUntil - t > 2.3f)
                    VRController.SaveRT(_uiTex, System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots\\dialog_panel.png"), false);
                foreach (var box in Resources.FindObjectsOfTypeAll<Playful.SuperLucky.Ui.UiDialogueBox>())
                {
                    if (!box.gameObject.scene.IsValid()) continue;
                    var sb = new System.Text.StringBuilder("DIALOGTEST " + box.name + " active=" + box.gameObject.activeInHierarchy + " scale=" + box.transform.localScale.ToString("F2") + " layer=" + box.gameObject.layer);
                    foreach (var cam in box.transform.root.GetComponentsInChildren<Camera>(true))
                        sb.AppendFormat(" | cam '{0}' en={1} act={2} rt={3} mask=0x{4:X} depth={5} clear={6} inUi={7}", cam.name, cam.enabled, cam.gameObject.activeInHierarchy,
                            cam.targetTexture != null ? cam.targetTexture.name : "-", cam.cullingMask, cam.depth, cam.clearFlags, _uiCams.Contains(cam));
                    foreach (var cv in box.transform.root.GetComponentsInChildren<Canvas>(true))
                        sb.AppendFormat(" | canvas '{0}' mode={1} cam={2} root={3}", cv.name, cv.renderMode, cv.worldCamera != null ? cv.worldCamera.name : "-", cv.isRootCanvas);
                    Plugin.Log.LogInfo(sb.ToString());
                }
            }
            _input.Update(Recenter);   // motion controllers -> InControl gamepad; both stick clicks recenter; F12 screenshot
            UpdateHubName();
            KeepUiCamerasOnPanel();
            if (t >= _nextShot && t < Plugin.HeadsetScreenshotMinutes.Value * 60f) { _nextShot = t + 10f; Shot("auto"); }
            if (t >= _nextLog)
            {
                _nextLog = t + 10f;
                Plugin.Log.LogInfo(string.Format("OWNVR fps={0:0} frames/10s={1} submits={2} submitErrors={3} lastErr={4} game={5}",
                    1f / Mathf.Max(0.0001f, Time.smoothDeltaTime), _frames, s_submits, s_submitErrors, s_lastErr,
                    _game3d != null ? _game3d.name : "none"));
                _frames = 0;
                if (s_tN > 0)
                {
                    double ms = 1000.0 / System.Diagnostics.Stopwatch.Frequency / s_tN;
                    Plugin.Log.LogInfo(string.Format("OWNVR timing ms/frame (render thread, {0} frames): submit={1:0.00} handoff={2:0.00} waitGetPoses={3:0.00} poses->submit={4:0.00}",
                        s_tN, s_tSubmit * ms, s_tHandoff * ms, s_tPoses * ms, s_tGap * ms));
                    s_tSubmit = s_tHandoff = s_tPoses = s_tGap = 0; s_tN = 0;
                }
            }
        }

        // Render at the very end of the frame so the game's camera has its final pose.
        private void LateUpdate()
        {
            if (!_ok) return;
            StartCoroutineOnce();
        }

        private readonly VRInputManager _input = new VRInputManager();
        private OwnHands _hands;
        private float _dialogTraceUntil, _nextDialogTrace;

        private void Recenter()
        {
            if (OpenVR.Chaperone != null) OpenVR.Chaperone.ResetZeroPose(ETrackingUniverseOrigin.TrackingUniverseSeated);
            _panelInit = false;
            
            // Align camera yaw with Lucky's facing direction (or game camera forward if Lucky not available)
            Transform lucky = GetLuckyTransform();
            float targetYaw;
            if (lucky != null)
            {
                // Use Lucky's horizontal forward direction
                Vector3 luckyForward = lucky.forward;
                luckyForward.y = 0f;
                targetYaw = Quaternion.LookRotation(luckyForward).eulerAngles.y;
            }
            else if (_game3d != null)
            {
                // Fallback to game camera's horizontal forward direction
                Vector3 camForward = _game3d.transform.forward;
                camForward.y = 0f;
                targetYaw = Quaternion.LookRotation(camForward).eulerAngles.y;
            }
            else
            {
                targetYaw = 0f;
            }
            
            _rigYaw = targetYaw;
            _lastTargetYaw = targetYaw;
            _rigYawInit = true;
            _hasLastTargetYaw = true;
            _manualSnapOffset = 0f;
            Plugin.Log.LogInfo("OWNVR recentered to facing direction: " + targetYaw + " degrees.");
        }

        private bool _loop;
        private void StartCoroutineOnce()
        {
            if (_loop) return;
            _loop = true;
            StartCoroutine(RenderLoop());
        }

        private System.Collections.IEnumerator RenderLoop()
        {
            var eof = new WaitForEndOfFrame();
            while (true)
            {
                yield return eof;
                RenderFrame();
            }
        }
		
        private Transform GetLuckyTransform()
        {
            if (_lucky != null && _lucky.gameObject.activeInHierarchy) return _lucky;

            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;

            if (_game3d != null)
            {
                Vector3 camPos = _game3d.transform.position;

                // 1. Check CinemachineBrain.ActiveVirtualCamera -> Follow / LookAt
                foreach (var comp in _game3d.GetComponents<Component>())
                {
                    if (comp == null || comp is Transform) continue;

                    if (comp.GetType().Name == "CinemachineBrain")
                    {
                        var prop = comp.GetType().GetProperty("ActiveVirtualCamera", flags);
                        var vcam = prop != null ? prop.GetValue(comp, null) : null;
                        if (vcam != null)
                        {
                            foreach (var targetName in new[] { "Follow", "LookAt" })
                            {
                                var tp = vcam.GetType().GetProperty(targetName, flags);
                                var tr = tp != null ? tp.GetValue(vcam, null) as Transform : null;
                                if (tr != null && Vector3.Distance(tr.position, camPos) > 1.5f)
                                {
                                    _lucky = tr;
                                    return _lucky;
                                }
                            }
                        }
                    }

                    // 2. Check FramingCamera or other camera scripts for a Transform target > 1.5 units away
                    foreach (var f in comp.GetType().GetFields(flags))
                    {
                        if (typeof(Transform).IsAssignableFrom(f.FieldType))
                        {
                            var tr = f.GetValue(comp) as Transform;
                            if (tr != null && tr.root != _game3d.transform.root && Vector3.Distance(tr.position, camPos) > 1.5f)
                            {
                                _lucky = tr;
                                return _lucky;
                            }
                        }
                    }
                }
            }

            // 3. Fallback: search scene objects named Lucky / Player (> 1.5 units from camera)
            foreach (var tr in FindObjectsOfType<Transform>())
            {
                if (tr.parent == null && (tr.name.IndexOf("Lucky", StringComparison.OrdinalIgnoreCase) >= 0 || tr.name.IndexOf("Player", StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    if (_game3d == null || Vector3.Distance(tr.position, _game3d.transform.position) > 1.5f)
                    {
                        _lucky = tr;
                        return _lucky;
                    }
                }
            }

            return null;
        }

        private void RenderFrame()
        {
            if (!_ok || s_quitting) return;
            
            // Check if MSAA or resolution scale setting changed and recreate textures if needed
            int targetMsaa = Mathf.ClosestPowerOfTwo(Mathf.Clamp(Plugin.EyeMSAA.Value, 1, 8));
            float resScale = Mathf.Clamp(Plugin.EyeResolutionScale.Value, 0.5f, 2.5f);
            uint w = 0, h = 0;
            OpenVR.System.GetRecommendedRenderTargetSize(ref w, ref h);
            int targetW = Mathf.Max(64, Mathf.RoundToInt(w * resScale));
            int targetH = Mathf.Max(64, Mathf.RoundToInt(h * resScale));
            
            // Debounce: only recreate if settings changed AND cooldown has passed
            // Check both eyes for null, dimension mismatch, or MSAA mismatch
            bool needsRecreate = (_rt[0] == null || _rt[1] == null ||
                                  _rt[0].width != targetW || _rt[1].width != targetW ||
                                  _rt[0].height != targetH || _rt[1].height != targetH ||
                                  _rt[0].antiAliasing != targetMsaa || _rt[1].antiAliasing != targetMsaa ||
                                  _lastRtWidth != targetW || _lastRtHeight != targetH || _lastRtMsaa != targetMsaa);
            float now = Time.realtimeSinceStartup;
            bool cooldownPassed = (now - _lastRtRecreateTime) >= RT_RECREATE_COOLDOWN;
            
            if (needsRecreate && cooldownPassed)
            {
                // Update tracking fields before recreation
                _lastRtWidth = targetW;
                _lastRtHeight = targetH;
                _lastRtMsaa = targetMsaa;
                _lastRtRecreateTime = now;
                
                for (int i = 0; i < 2; i++)
                {
                    // Detach eye camera targetTexture before releasing/destroying old render texture
                    if (_eyes[i] != null && _rt[i] != null)
                    {
                        _eyes[i].targetTexture = null;
                    }
                    
                    if (_rt[i] != null)
                    {
                        _rt[i].Release();
                        Destroy(_rt[i]);
                        _rt[i] = null;
                    }
                    
                    var eye = i == 0 ? EVREye.Eye_Left : EVREye.Eye_Right;
                    _rt[i] = new RenderTexture(targetW, targetH, 24, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Default);
                    _rt[i].name = "NSLTVR_Own" + eye;
                    _rt[i].antiAliasing = targetMsaa;
                    _rt[i].Create();
                    s_tex[i] = _rt[i].GetNativeTexturePtr();
                    
                    if (_eyes[i] != null)
                    {
                        _eyes[i].targetTexture = _rt[i];
                        _eyes[i].allowMSAA = (targetMsaa > 1);
                    }
                }
                
                Plugin.Log.LogInfo(string.Format("OWNVR: recreated eye textures at {0}x{1} MSAA={2} (cooldown={3}s)", targetW, targetH, targetMsaa, RT_RECREATE_COOLDOWN));
            }
            
            OpenVR.Compositor.GetLastPoses(_render, _game);
            Vector3 headPos = Vector3.zero;
            Quaternion headRot = Quaternion.identity;
            if (_render[0].bPoseIsValid)
            {
                ToUnity(_render[0].mDeviceToAbsoluteTracking, out headPos, out headRot);
                // Scale HMD positional tracking by WorldScale for diorama effect (don't scale rotation)
                float worldScale = Plugin.WorldScale.Value;
                headPos *= worldScale;
            }

            if (_game3d != null)
            {
                Vector3 gamePos = _game3d.transform.position;
                float targetYaw = _game3d.transform.eulerAngles.y;
                Transform lucky = GetLuckyTransform();

                // Both stick clicks recenter VR view (handled in VRInputManager.Update)
                // Keyboard Recenter key is handled in Update() to avoid duplication

                if (!_rigYawInit || !_hasLastTargetYaw)
                {
                    _rigYaw = targetYaw;
                    _lastTargetYaw = targetYaw;
                    _rigYawInit = true;
                    _hasLastTargetYaw = true;
                }
                else
                {
                    float gameYawStep = Mathf.DeltaAngle(_lastTargetYaw, targetYaw);
                    _lastTargetYaw = targetYaw;

                    switch (Plugin.YawMode.Value)
                    {
                        case YawFollowMode.Snap:
                            // Manual right-stick snap ONLY (never automatically moves the camera)
                            float stickX = VRControllers.Right.Stick.x;
                            if (Mathf.Abs(stickX) < 0.05f && InControl.InputManager.ActiveDevice != null && !(InControl.InputManager.ActiveDevice is VRControllerDevice))
                                stickX = InControl.InputManager.ActiveDevice.RightStickX.Value;

                            if (IsGameCameraXInverted()) stickX = -stickX;

                            if (Mathf.Abs(stickX) > 0.55f)
                            {
                                if (_snapStickReady)
                                {
                                    float manualStep = Mathf.Clamp(Plugin.SnapAngle.Value, 1f, 180f);
                                    _rigYaw = Mathf.Repeat(_rigYaw - Mathf.Sign(stickX) * manualStep, 360f);
                                    _snapStickReady = false;
                                }
                            }
                            else if (Mathf.Abs(stickX) < 0.25f)
                            {
                                _snapStickReady = true;
                            }
                            break;

                        case YawFollowMode.Fixed:
                            // Automatic level snap ONLY (player cannot manually rotate the camera)
                            _manualSnapOffset += gameYawStep;
                            float autoStep = Mathf.Max(5f, Plugin.SnapAngle.Value);
                            if (Mathf.Abs(_manualSnapOffset) >= autoStep)
                            {
                                float snapDelta = autoStep * Mathf.Round(_manualSnapOffset / autoStep);
                                _rigYaw = Mathf.Repeat(_rigYaw + snapDelta, 360f);
                                _manualSnapOffset -= snapDelta;
                            }
                            break;

                        case YawFollowMode.Smooth:
                        default:
                            _manualSnapOffset = 0f;
                            float sharp = Plugin.YawSharpness.Value;
                            if (sharp <= 0f)
                                _rigYaw = targetYaw;
                            else
                                _rigYaw = Mathf.LerpAngle(_rigYaw, targetYaw, 1f - Mathf.Exp(-sharp * Time.unscaledDeltaTime));
                            break;
                    }
                }

                CurrentRigYaw = _rigYaw;
                CurrentGameYaw = targetYaw;

                float yawDiff = Mathf.DeltaAngle(targetYaw, _rigYaw);
				Vector3 finalRigPos = gamePos;

                if (lucky != null)
                {
                    Vector3 pivot3D = new Vector3(lucky.position.x, lucky.position.y + 1.0f, lucky.position.z);
                    Vector3 offset3D = gamePos - pivot3D;
                    float rawDist = offset3D.magnitude;

                    if (rawDist > 0.25f)
                    {
                        // Seed zoom distance and initial pitch angle once per scene
                        int sceneHash = UnityEngine.SceneManagement.SceneManager.GetActiveScene().buildIndex;
                        if (_cachedZoomCamId != sceneHash)
                        {
                            _cachedZoomCamId = sceneHash;
                            CurrentZoomDistance = Mathf.Clamp(Plugin.ZoomDefaultDistance.Value, Plugin.ZoomMinDistance.Value, Plugin.ZoomMaxDistance.Value);
                            float horizDist = new Vector2(offset3D.x, offset3D.z).magnitude;
                            CurrentPitchAngle = Mathf.Clamp(Mathf.Atan2(offset3D.y, Mathf.Max(0.1f, horizDist)) * Mathf.Rad2Deg, -15f, 75f);
                        }

                        // Compute horizontal forward direction from _rigYaw (which already handles Smooth, Snap, and Fixed modes)
                        Vector3 backDir = Quaternion.Euler(0f, _rigYaw, 0f) * Vector3.back;
                        float pitchRad = CurrentPitchAngle * Mathf.Deg2Rad;
                        Vector3 sphereDir = backDir * Mathf.Cos(pitchRad) + Vector3.up * Mathf.Sin(pitchRad);

                        finalRigPos = pivot3D + sphereDir * CurrentZoomDistance;
                    }
                }
                // Apply CameraForwardOffset to push VR rig closer to Lucky along game camera's forward direction
                if (_game3d != null)
                {
                    Vector3 forwardDir = _game3d.transform.forward;
                    finalRigPos += forwardDir * Plugin.CameraForwardOffset.Value;
                }
                
                _root.transform.position = finalRigPos;
                _root.transform.rotation = Quaternion.Euler(0f, _rigYaw, 0f);
            }

            HideGrabPassEffects(true);
            try { RenderEyes(headPos, headRot); }
            finally { HideGrabPassEffects(false); RestoreDesktopOpaqueTextures(); }
            UpdateLoadingOverlay(headPos, headRot);
        }

        // ---- Loading overlay. The tip screen between worlds appears just as the game freezes to load, so no frame
        // carrying it ever reached the headset. A SteamVR overlay keeps showing the panel image on its own while the
        // game is frozen. Shown only while the game's loading screen is up.
        private static ulong s_overlay;
        private static IntPtr s_uiTexPtr;
        private bool _overlayShown;

        private void CreateLoadingOverlay()
        {
            try
            {
                var e = OpenVR.Overlay.CreateOverlay("nsltvr.loading", "NSLT-VR loading screen", ref s_overlay);
                if (e != EVROverlayError.None) { Plugin.Log.LogWarning("OWNVR loading overlay: " + e); s_overlay = 0; return; }
                OpenVR.Overlay.SetOverlayWidthInMeters(s_overlay, Mathf.Max(0.1f, Plugin.UiWidth.Value) * Mathf.Clamp(Plugin.TitleScreenScale.Value, 0.5f, 4f));
                var b = new VRTextureBounds_t { uMin = 0f, uMax = 1f, vMin = 1f, vMax = 0f };   // Unity textures are bottom-up
                OpenVR.Overlay.SetOverlayTextureBounds(s_overlay, ref b);
                s_uiTexPtr = _uiTex.GetNativeTexturePtr();
                if (IsWine)
                {
                    Plugin.Log.LogInfo("OWNVR running under Wine/Proton: loading overlay uses SetOverlayRaw, shown only while the game is frozen.");
                    var th = new System.Threading.Thread(FreezeWatchdog) { IsBackground = true, Name = "NSLTVR freeze watchdog" };
                    th.Start();
                }
            }
            catch (Exception ex) { Plugin.Log.LogWarning("OWNVR loading overlay failed: " + ex.Message); s_overlay = 0; }
        }

        private static bool LoadingScreenUp()
        {
            var ls = Playful.SuperLucky.Ui.UiLoadingScreen.Instance;
            return ls != null && ls.gameObject.activeInHierarchy;
        }

        private static Dictionary<UnityEngine.UI.Graphic, bool> _loadingScreenGraphicCache = new Dictionary<UnityEngine.UI.Graphic, bool>();
        private static Canvas _overlayCanvas;

        private static void UpdateLoadingScreenBackground(TransitionOverlayMode mode)
        {
            // Prune destroyed/null entries from cache to prevent memory leaks
            var keysToRemove = new List<UnityEngine.UI.Graphic>();
            foreach (var kvp in _loadingScreenGraphicCache)
            {
                if (kvp.Key == null)
                {
                    keysToRemove.Add(kvp.Key);
                }
            }
            foreach (var key in keysToRemove)
            {
                _loadingScreenGraphicCache.Remove(key);
            }

            // Process UiLoadingScreen
            var ls = Playful.SuperLucky.Ui.UiLoadingScreen.Instance;
            if (ls != null)
            {
                var graphics = ls.GetComponentsInChildren<UnityEngine.UI.Graphic>(true);
                foreach (var g in graphics)
                {
                    // Cache initial enabled state for ALL graphics
                    if (!_loadingScreenGraphicCache.ContainsKey(g))
                        _loadingScreenGraphicCache[g] = g.enabled;

                    bool initialEnabled = _loadingScreenGraphicCache[g];
                    
                    // Determine if this graphic is text
                    bool isText = g is UnityEngine.UI.Text || g.GetType().Name.IndexOf("Text", StringComparison.OrdinalIgnoreCase) >= 0;

                    if (mode == TransitionOverlayMode.None)
                    {
                        g.enabled = false;
                        g.canvasRenderer.SetAlpha(0f);
                    }
                    else if (mode == TransitionOverlayMode.Transparent)
                    {
                        g.enabled = isText ? initialEnabled : false;
                        g.canvasRenderer.SetAlpha(isText ? 1f : 0f);
                    }
                    else // Opaque
                    {
                        // Only set alpha if it's not already 1 to avoid clobbering unexpectedly
                        if (g.canvasRenderer.GetAlpha() != 1f)
                        {
                            g.canvasRenderer.SetAlpha(1f);
                        }
                        g.enabled = initialEnabled;
                    }
                }
            }

            // Process OverlayCanvas (hub level-transition canvas)
            if (_overlayCanvas == null)
            {
                var canvases = UnityEngine.Object.FindObjectsOfType<Canvas>();
                foreach (var cv in canvases)
                {
                    if (cv.name == "OverlayCanvas")
                    {
                        _overlayCanvas = cv;
                        break;
                    }
                }
            }

            if (_overlayCanvas != null)
            {
                var overlayGraphics = _overlayCanvas.GetComponentsInChildren<UnityEngine.UI.Graphic>(true);
                foreach (var g in overlayGraphics)
                {
                    // Cache initial enabled state for ALL graphics
                    if (!_loadingScreenGraphicCache.ContainsKey(g))
                        _loadingScreenGraphicCache[g] = g.enabled;

                    bool initialEnabled = _loadingScreenGraphicCache[g];

                    if (mode == TransitionOverlayMode.Opaque)
                    {
                        // Only set alpha if it's not already 1 to avoid clobbering unexpectedly
                        if (g.canvasRenderer.GetAlpha() != 1f)
                        {
                            g.canvasRenderer.SetAlpha(1f);
                        }
                        g.enabled = initialEnabled;
                    }
                    else if (mode == TransitionOverlayMode.Transparent)
                    {
                        // Transparent mode: hide OverlayCanvas graphics (same as None for hub transitions)
                        g.enabled = false;
                        g.canvasRenderer.SetAlpha(0f);
                    }
                    else // None
                    {
                        g.enabled = false;
                        g.canvasRenderer.SetAlpha(0f);
                    }
                }
            }
        }

        private void UpdateLoadingOverlay(Vector3 headPos, Quaternion headRot)
        {
            var mode = Plugin.TransitionOverlay.Value;
            UpdateLoadingScreenBackground(mode);
            
            if (s_overlay == 0) return;
            
            if (mode == TransitionOverlayMode.None)
            {
                if (_overlayShown)
                {
                    OpenVR.Overlay.HideOverlay(s_overlay);
                    _overlayShown = false;
                }
                return;
            }
            
            // Refresh texture pointer before showing/updating overlay to prevent color artifacts
            if (_uiTex != null)
            {
                s_uiTexPtr = _uiTex.GetNativeTexturePtr();
            }
            
            bool want = LoadingScreenUp();
            if (IsWine) { UpdateLoadingOverlayWine(want, headPos, headRot); return; }
            if (want && !_overlayShown)
            {
                PlaceOverlay(headPos, headRot);   // in front of you, level, a bit beyond the panel (seated space)
                var se = OpenVR.Overlay.ShowOverlay(s_overlay);
                _overlayShown = true;
                Plugin.Log.LogInfo("OWNVR loading overlay shown: " + se);
            }
            else if (!want && _overlayShown)
            {
                OpenVR.Overlay.HideOverlay(s_overlay);
                _overlayShown = false;
                Plugin.Log.LogInfo("OWNVR loading overlay hidden");
            }
            if (_overlayShown) GL.IssuePluginEvent(s_fnPtr, 3);   // refresh the overlay image (render thread)
        }

        private static void PlaceOverlay(Vector3 headPos, Quaternion headRot)
        {
            Quaternion yaw = Quaternion.Euler(0f, headRot.eulerAngles.y, 0f);
            SetOverlayPose(headPos + yaw * new Vector3(0f, Plugin.UiHeight.Value, Mathf.Max(0.5f, Plugin.UiDistance.Value) * 1.2f), yaw);
        }

        // Pose in seated tracking space (the space our eyes and the panel use, under _root).
        private static void SetOverlayPose(Vector3 p, Quaternion rot)
        {
            var m = Matrix4x4.TRS(p, rot, Vector3.one);
            var hm = new HmdMatrix34_t
            {
                m0 = m.m00, m1 = m.m01, m2 = -m.m02, m3 = m.m03,
                m4 = m.m10, m5 = m.m11, m6 = -m.m12, m7 = m.m13,
                m8 = -m.m20, m9 = -m.m21, m10 = m.m22, m11 = -m.m23,
            };
            OpenVR.Overlay.SetOverlayTransformAbsolute(s_overlay, ETrackingUniverseOrigin.TrackingUniverseSeated, ref hm);
        }

        // Proton: the overlay can only get CPU copies of the panel (below), a few times a second. Shown for the whole
        // loading screen that looked like stutter, so the in-world panel (drawn every frame) stays up, and the overlay
        // is only shown while the game is actually frozen: a watchdog thread notices missing frames and shows it,
        // and the main thread hides it again once the game has run smoothly for half a second.
        private static long s_beat;                    // main thread heartbeat (Stopwatch ticks), set every Update
        private static volatile bool s_rawArmed;       // loading screen up and its picture uploaded
        private static volatile bool s_rawVisible;     // shown by the watchdog
        private static volatile int s_freezeShows;
        private bool _rawPlaced;
        private float _rawWidth;
        private float _smoothSince;

        private static void FreezeWatchdog()
        {
            long limit = System.Diagnostics.Stopwatch.Frequency * 150 / 1000;   // 150 ms without a frame
            while (!s_quitting)
            {
                System.Threading.Thread.Sleep(15);
                if (!s_rawArmed || s_rawVisible) continue;
                if (System.Diagnostics.Stopwatch.GetTimestamp() - System.Threading.Interlocked.Read(ref s_beat) < limit) continue;
                try { OpenVR.Overlay.ShowOverlay(s_overlay); s_rawVisible = true; s_freezeShows++; } catch (Exception) { }
            }
        }

        private void UpdateLoadingOverlayWine(bool want, Vector3 headPos, Quaternion headRot)
        {
            float now = Time.realtimeSinceStartup;
            if (!want)
            {
                s_rawArmed = false;
                if (_rawPlaced) { _rawPlaced = false; Plugin.Log.LogInfo("OWNVR loading screen gone (overlay covered " + s_freezeShows + " freeze(s))"); s_freezeShows = 0; }
                if (s_rawVisible) { OpenVR.Overlay.HideOverlay(s_overlay); s_rawVisible = false; }
                _nextRawAt = 0f;
                return;
            }
            if (!_rawPlaced)
            {
                _rawPlaced = true;
                Plugin.Log.LogInfo("OWNVR loading screen up (overlay ready for freezes)");
            }
            // Exactly over the in-world panel: during a freeze SteamVR keeps showing the last frame, panel included,
            // and the overlay must cover it rather than float beside it.
            if (_panel != null && !s_rawVisible)
            {
                SetOverlayPose(_panel.transform.localPosition, _panel.transform.localRotation);
                float w = _panel.transform.localScale.x;
                if (Mathf.Abs(w - _rawWidth) > 0.001f) { _rawWidth = w; OpenVR.Overlay.SetOverlayWidthInMeters(s_overlay, w); }
            }
            if (RefreshOverlayRaw(0.5f)) s_rawArmed = true;
            if (Time.unscaledDeltaTime > 0.1f) _smoothSince = now;   // just came out of a freeze
            if (s_rawVisible && now - _smoothSince > 0.5f)
            {
                OpenVR.Overlay.HideOverlay(s_overlay);
                s_rawVisible = false;
            }
        }

        // ---- Linux (Proton). Proton's vrclient turns a D3D11 overlay texture into a Vulkan image through DXVK,
        // using the game's own D3D11 device. During a scene load Unity is busy on that device from its loading
        // threads, and SetOverlayTexture crashed in vrclient_x64 there. Under Wine the overlay gets a CPU copy of
        // the panel via SetOverlayRaw instead (main thread, a few times a second, only while a loading screen shows).
        internal static readonly bool IsWine = DetectWine();

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi)] private static extern IntPtr GetProcAddress(IntPtr module, string proc);

        private static bool DetectWine()
        {
            try { IntPtr nt = GetModuleHandle("ntdll.dll"); return nt != IntPtr.Zero && GetProcAddress(nt, "wine_get_version") != IntPtr.Zero; }
            catch (Exception) { return false; }
        }

        private Texture2D _rawTex;
        private float _nextRawAt;
        private bool _rawErrLogged;

        // Returns true when a picture was uploaded.
        private bool RefreshOverlayRaw(float interval)
        {
            if (Time.realtimeSinceStartup < _nextRawAt || _uiTex == null) return false;
            _nextRawAt = Time.realtimeSinceStartup + interval;
            try
            {
                if (_rawTex == null) _rawTex = new Texture2D(UiW, UiH, TextureFormat.RGBA32, false);
                var prev = RenderTexture.active;
                RenderTexture.active = _uiTex;
                _rawTex.ReadPixels(new Rect(0, 0, UiW, UiH), 0, 0, false);
                RenderTexture.active = prev;
                byte[] data = _rawTex.GetRawTextureData();
                var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
                try
                {
                    var e = OpenVR.Overlay.SetOverlayRaw(s_overlay, pin.AddrOfPinnedObject(), (uint)UiW, (uint)UiH, 4);
                    if (e != EVROverlayError.None && !_rawErrLogged) { _rawErrLogged = true; Plugin.Log.LogWarning("OWNVR loading overlay (raw): " + e); }
                    return e == EVROverlayError.None;
                }
                finally { pin.Free(); }
            }
            catch (Exception ex)
            {
                if (!_rawErrLogged) { _rawErrLogged = true; Plugin.Log.LogWarning("OWNVR loading overlay (raw) failed: " + ex.Message); }
                return false;
            }
        }

        // Put the desktop camera's scene copies back (our eyes replaced the globals while they rendered).
        private static readonly string[] OpaqueGlobals = { "_PlayfulGrabTexture", "_DownsampleScene", "_BlurredScene", "_PlayfulDepthTexture" };
        private static readonly string[] OpaqueFields = { "_playfulGrabTexture", "sceneTexture", "sceneTextureBlur", "_playfulDepthTexture" };
        private static System.Reflection.FieldInfo[] s_opaqueFields;

        private void RestoreDesktopOpaqueTextures()
        {
            if (_game3d == null) return;
            var pp = _game3d.GetComponent("PostProcessOpaque");
            if (pp == null) return;
            if (s_opaqueFields == null)
            {
                s_opaqueFields = new System.Reflection.FieldInfo[OpaqueFields.Length];
                for (int i = 0; i < OpaqueFields.Length; i++)
                    s_opaqueFields[i] = pp.GetType().GetField(OpaqueFields[i], System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            }
            for (int i = 0; i < OpaqueGlobals.Length; i++)
            {
                var tex = s_opaqueFields[i] != null ? s_opaqueFields[i].GetValue(pp) as Texture : null;
                if (tex != null) Shader.SetGlobalTexture(OpaqueGlobals[i], tex);
            }
        }

        // Effects whose shaders "grab" the screen (e.g. Veggie Village's ProjectedTexture_Grabpass, which surrounds
        // the camera) reuse the copy Unity grabbed for the *desktop* camera, so the VR view showed a faint ghost of
        // the desktop picture over everything. They are hidden while the eyes render; the desktop keeps them.
        private readonly List<Renderer> _grabPass = new List<Renderer>();
        private readonly List<Renderer> _grabPassHidden = new List<Renderer>();
        private float _nextGrabScan;

        private void HideGrabPassEffects(bool hide)
        {
            if (!Plugin.HideScreenGrabEffects.Value) return;
            if (hide)
            {
                if (Time.realtimeSinceStartup >= _nextGrabScan)
                {
                    _nextGrabScan = Time.realtimeSinceStartup + 2f;
                    _grabPass.Clear();
                    foreach (var r in FindObjectsOfType<Renderer>())
                    {
                        var m = r.sharedMaterial;
                        if (m != null && m.shader != null && m.shader.name.IndexOf("grabpass", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            _grabPass.Add(r);
                            Note(r, "hiding screen-grab effect '" + r.name + "' (" + m.shader.name + ") in VR");
                        }
                    }
                }
                _grabPassHidden.Clear();
                foreach (var r in _grabPass)
                    if (r != null && r.enabled) { r.enabled = false; _grabPassHidden.Add(r); }
            }
            else
            {
                foreach (var r in _grabPassHidden) if (r != null) r.enabled = true;
                _grabPassHidden.Clear();
            }
        }

        private void RenderEyes(Vector3 headPos, Quaternion headRot)
        {
            PlacePanel(headPos, headRot);
            if (_hands != null) _hands.Update(_render, _root.transform.TransformPoint(headPos));
            // The game's shaders have a VR path (from the original Lucky's Tale VR): with _VRCamPos.w = 1 they use
            // one shared viewpoint for shine/reflections instead of each eye's own, so both eyes agree. The game's
            // VRCameraPos script zeroes it every LateUpdate in flat mode; we render after that, so this wins for our eyes.
            if (Plugin.SharedReflectionView.Value)
            {
                Vector3 c = _root.transform.TransformPoint(headPos);
                Shader.SetGlobalVector("_VRCamPos", new Vector4(c.x, c.y, c.z, 1f));
            }
            // The game draws an x-ray silhouette of Lucky through walls when the *desktop* camera can't see him
            // (GlobalSeeThroughValue). From the VR viewpoint that showed as a faint ghost through everything, in a
            // different place in each eye. Off for the VR eyes only; the game sets it again every Update.
            if (!Plugin.SeeThroughSilhouette.Value) Shader.SetGlobalFloat("_GlobalSeeThroughValue", 0f);
            
            // Cache Antialiasing components and reflection fields once to avoid per-frame overhead
            if (!_aaComponentsCached && _game3d != null)
            {
                _cachedSrcAa = _game3d.GetComponent("Antialiasing");
                if (_cachedSrcAa != null)
                {
                    var srcType = _cachedSrcAa.GetType();
                    _cachedAaFields = srcType.GetFields(System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                    _cachedEnabledField = srcType.GetField("enabled");
                    _cachedModeField = srcType.GetField("mode");
                    
                    // Cache and initialize left eye component
                    _cachedEyeAaL = _eyes[0].GetComponent("Antialiasing");
                    if (_cachedEyeAaL == null)
                    {
                        _cachedEyeAaL = _eyes[0].gameObject.AddComponent(srcType);
                        foreach (var field in _cachedAaFields)
                        {
                            try { field.SetValue(_cachedEyeAaL, field.GetValue(_cachedSrcAa)); }
                            catch { }
                        }
                    }
                    
                    // Cache and initialize right eye component
                    _cachedEyeAaR = _eyes[1].GetComponent("Antialiasing");
                    if (_cachedEyeAaR == null)
                    {
                        _cachedEyeAaR = _eyes[1].gameObject.AddComponent(srcType);
                        foreach (var field in _cachedAaFields)
                        {
                            try { field.SetValue(_cachedEyeAaR, field.GetValue(_cachedSrcAa)); }
                            catch { }
                        }
                    }
                    
                    _aaComponentsCached = true;
                }
            }
            
            for (int i = 0; i < 2; i++)
            {
                Camera c = _eyes[i];
                // Dynamically apply WorldScale to eye positions each frame so changes take effect immediately
                float worldScale = Plugin.WorldScale.Value;
                _eyePos[i] = _rawEyePos[i] * worldScale;
                c.transform.localPosition = headPos + headRot * _eyePos[i];
                c.transform.localRotation = headRot * _eyeRot[i];   // some headsets angle each eye's view outward
                if (_game3d != null)
                {
                    c.cullingMask = _game3d.cullingMask | (1 << OverlayLayer);
                    c.clearFlags = _game3d.clearFlags == CameraClearFlags.Skybox ? CameraClearFlags.Skybox : CameraClearFlags.SolidColor;
                    Color bg = _game3d.backgroundColor; bg.a = 1f; c.backgroundColor = bg;
                    c.farClipPlane = _game3d.farClipPlane;
                    c.depthTextureMode = _game3d.depthTextureMode;   // water/shiny shaders read the depth texture
                    
                    // Apply cached Antialiasing settings
                    if (_cachedSrcAa != null && _aaComponentsCached)
                    {
                        Component eyeAa = (i == 0) ? _cachedEyeAaL : _cachedEyeAaR;
                        if (eyeAa != null)
                        {
                            string aaMode = Plugin.EyeAntiAliasing.Value;
                            if (string.Equals(aaMode, "Off", StringComparison.OrdinalIgnoreCase))
                            {
                                if (_cachedEnabledField != null) _cachedEnabledField.SetValue(eyeAa, false);
                            }
                            else
                            {
                                if (_cachedEnabledField != null) _cachedEnabledField.SetValue(eyeAa, true);
                                if (_cachedModeField != null)
                                {
                                    try
                                    {
                                        var modeValue = Enum.Parse(_cachedModeField.FieldType, aaMode, true);
                                        _cachedModeField.SetValue(eyeAa, modeValue);
                                    }
                                    catch { }
                                }
                            }
                        }
                    }
                }
                else
                {
                    c.cullingMask = 1 << OverlayLayer;   // just the panel and controllers
                    c.clearFlags = CameraClearFlags.SolidColor;
                    c.backgroundColor = new Color(0.1f, 0.12f, 0.2f, 1f);
                }
                if (Plugin.TestPattern.Value)
                {
                    c.cullingMask = 0;
                    c.clearFlags = CameraClearFlags.SolidColor;
                    c.backgroundColor = i == 0 ? Color.magenta : Color.cyan;
                }
                c.projectionMatrix = Projection(_tan[i], c.nearClipPlane, c.farClipPlane);
                c.Render();
                if (_depthLogs < 4 && _game3d != null && _game3d.name == "Flat Screen Camera")
                {
                    _depthLogs++;
                    var dt = Shader.GetGlobalTexture("_CameraDepthTexture");
                    Plugin.Log.LogInfo("DEPTHTEST eye " + i + " depthTextureMode=" + c.depthTextureMode + " game=" + _game3d.depthTextureMode +
                        " after render _CameraDepthTexture=" + (dt != null ? dt.name + " " + dt.width + "x" + dt.height : "null"));
                }
            }
            _frames++;
            
            // Mirror left eye to desktop monitor if enabled
            if (Plugin.DesktopView.Value == DesktopViewMode.Mirror && _game3d != null && _rt[0] != null)
            {
                // Blit left eye texture to screen with aspect-correct scaling (center-crop, no stretching)
                float eyeAspect = (float)_rt[0].width / _rt[0].height;
                float screenAspect = Screen.width / (float)Screen.height;
                Vector2 scale = Vector2.one;
                Vector2 offset = Vector2.zero;
                
                if (screenAspect > eyeAspect)
                {
                    // Monitor is wider than VR eye texture (standard 16:9 case): keep full width, crop top/bottom
                    scale.x = 1.0f;
                    offset.x = 0.0f;
                    scale.y = eyeAspect / screenAspect;  // < 1.0f, e.g., 1.0 / 1.777 = 0.5625
                    offset.y = (1.0f - scale.y) * 0.5f;  // Center vertically
                }
                else
                {
                    // Monitor is narrower or equal (portrait/ultrawide edge case): keep full height, crop left/right
                    scale.y = 1.0f;
                    offset.y = 0.0f;
                    scale.x = screenAspect / eyeAspect;
                    offset.x = (1.0f - scale.x) * 0.5f;  // Center horizontally
                }
                
                Graphics.Blit(_rt[0], null, scale, offset);
            }
            
            GL.IssuePluginEvent(s_fnPtr, 1);
            if (_firstFrames < 5)
            {
                _firstFrames++;
                Plugin.Log.LogInfo(string.Format("OWNVR frame {0}: dt={1:0}ms", _firstFrames, Time.unscaledDeltaTime * 1000f));
            }
        }

        // ------------------------------------------------------------------ menus / HUD panel
        private const int UiW = 1920, UiH = 1080;
        // Layer for the panel, ghost controllers and labels: one the game doesn't use (layer 29 "OffCameraFX" turned
        // out to feed the water-ripple camera). The desktop camera has it removed from its mask (KeepOverlayOffDesktop).
        private static int s_overlayLayer = -1;
        internal static int OverlayLayer
        {
            get
            {
                if (s_overlayLayer < 0)
                {
                    s_overlayLayer = 29;
                    for (int i = 31; i >= 3; i--)   // includes Unity's unnamed spare layers 3, 6 and 7
                        if (string.IsNullOrEmpty(LayerMask.LayerToName(i))) { s_overlayLayer = i; break; }
                    Plugin.Log.LogInfo("OWNVR overlay layer: " + s_overlayLayer + " ('" + LayerMask.LayerToName(s_overlayLayer) + "')");
                }
                return s_overlayLayer;
            }
        }

        private void KeepOverlayOffDesktop()
        {
            int bit = 1 << OverlayLayer;
            foreach (var c in Camera.allCameras)
                if (!c.name.StartsWith("NSLTVR_") && (c.cullingMask & bit) != 0) c.cullingMask &= ~bit;
        }
        private RenderTexture _uiTex;
        private Camera _uiClear, _uiCanvasCam;
        private readonly List<Camera> _uiCams = new List<Camera>();
        private readonly HashSet<int> _logged = new HashSet<int>();
        private GameObject _panel;
        private bool _panelInit;
        private Vector3 _panelAnchor;
        private float _panelYaw, _panelTargetYaw;

        private void CreateUi()
        {
            _uiTex = new RenderTexture(UiW, UiH, 24, RenderTextureFormat.ARGB32);
            _uiTex.name = "NSLTVR_UI";
            _uiTex.Create();
            _uiClear = UiCamera("NSLTVR_UIClearCam", -100f, CameraClearFlags.SolidColor, 0);
            _uiClear.backgroundColor = new Color(0f, 0f, 0f, 0f);
            _uiClear.gameObject.AddComponent<OwnVideoLayer>().Owner = this;   // cutscene video under the menus
            // Screen-space canvases are re-pointed at this camera. Parked far below the world so it sees nothing else.
            _uiCanvasCam = UiCamera("NSLTVR_UICanvasCam", -98f, CameraClearFlags.Depth, ~0);
            _uiCanvasCam.nearClipPlane = 0.05f;
            _uiCanvasCam.farClipPlane = 50f;

            Shader ui = Shader.Find("UI/Default");
            var mat = VRController.OverlayMaterial(ui, _uiTex, 4001);   // drawn on top of the world
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) };
            mesh.uv = new[] { new Vector2(0f, 0f), new Vector2(0f, 1f), new Vector2(1f, 1f), new Vector2(1f, 0f) };
            mesh.colors = new[] { Color.white, Color.white, Color.white, Color.white };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateBounds();
            _panel = new GameObject("NSLTVR_Panel");
            _panel.layer = OverlayLayer;
            _panel.transform.SetParent(_root.transform, false);
            _panel.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = _panel.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;
            r.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            r.receiveShadows = false;
        }

        // ---- Cutscenes (intro, finale, credits, logos). The game decodes its Bink videos into BinkUnity._movieTexture
        // and copies that onto the desktop screen at the end of the frame, which the headset never sees. While one
        // plays, it becomes the panel's bottom layer (the panel is cleared, then this, then the game's UI cameras, so
        // subtitles still draw on top). The game frees the texture when the video stops.
        private static System.Reflection.FieldInfo s_movieField;
        private static bool s_movieFieldTried;
        private bool _videoUp;
        private Material _alphaOne;
        private int _videoShots;

        private static RenderTexture MovieTexture()
        {
            if (!s_movieFieldTried)
            {
                s_movieFieldTried = true;
                s_movieField = typeof(Playful.Unity.Bink.BinkUnity).GetField("_movieTexture",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
                if (s_movieField == null) Plugin.Log.LogWarning("OWNVR: BinkUnity._movieTexture not found; cutscenes won't show in VR.");
            }
            if (s_movieField == null) return null;
            var rt = s_movieField.GetValue(null) as RenderTexture;
            return rt != null && rt.IsCreated() ? rt : null;
        }

        // Called from the panel's clear camera after it cleared the panel (render of _uiTex, main thread).
        internal void DrawVideoLayer()
        {
            RenderTexture mv = null;
            try { mv = MovieTexture(); } catch (Exception) { }
            bool up = mv != null;
            if (up != _videoUp)
            {
                _videoUp = up;
                Plugin.Log.LogInfo(up ? "OWNVR cutscene video on the panel (" + mv.width + "x" + mv.height + ")" : "OWNVR cutscene video ended");
                if (up && Plugin.RecordUi.Value && _videoShots < 6) StartCoroutine(VideoShotSoon(_videoShots++));
            }
            if (!up) return;
            var prev = RenderTexture.active;
            Graphics.Blit(mv, _uiTex);
            // The video's alpha isn't meant to be seen (the desktop has nothing behind it); the panel blends by alpha.
            if (_alphaOne == null)
            {
                _alphaOne = new Material(Shader.Find("UI/Default"));
                _alphaOne.SetInt("_ColorMask", (int)UnityEngine.Rendering.ColorWriteMask.Alpha);
            }
            Graphics.Blit(Texture2D.whiteTexture, _uiTex, _alphaOne);
            RenderTexture.active = prev;
        }

        private System.Collections.IEnumerator VideoShotSoon(int n)
        {
            yield return new WaitForSecondsRealtime(3f);
            if (!_videoUp) yield break;
            VRController.SaveRT(_uiTex, System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots\\video_panel_" + n + ".png"), true);
            Plugin.Log.LogInfo("OWNVR saved video_panel_" + n + ".png");
        }

        private Camera UiCamera(string name, float depth, CameraClearFlags clear, int mask)
        {
            var go = new GameObject(name);
            DontDestroyOnLoad(go);
            go.transform.position = new Vector3(0f, -5000f, 0f);
            var c = go.AddComponent<Camera>();
            c.stereoTargetEye = StereoTargetEyeMask.None;
            c.targetTexture = _uiTex;
            c.clearFlags = clear;
            c.cullingMask = mask;
            c.depth = depth;
            c.allowHDR = false;
            c.allowMSAA = false;
            c.useOcclusionCulling = false;
            return c;
        }

        private void Note(UnityEngine.Object o, string msg)
        {
            if (_logged.Add(o.GetInstanceID())) Plugin.Log.LogInfo("OWNVR " + msg);
        }

        // ---- UI recorder (Debug.RecordUi): logs each new camera/canvas and saves the panel and desktop images,
        // to find screens that don't reach the VR panel.
        private readonly HashSet<int> _seenCams = new HashSet<int>(), _seenCanvases = new HashSet<int>();
        private float _nextUiShot;
        private int _uiShots;

        private static string PathOf(Transform t)
        {
            string p = t.name;
            for (var x = t.parent; x != null && p.Length < 160; x = x.parent) p = x.name + "/" + p;
            return p;
        }

        private void RecordUi()
        {
            if (!Plugin.RecordUi.Value) return;
            bool changed = false;
            foreach (var c in Camera.allCameras)
            {
                if (c.name.StartsWith("NSLTVR_") || !_seenCams.Add(c.GetInstanceID())) continue;
                changed = true;
                Plugin.Log.LogInfo(string.Format("UIREC camera '{0}' depth={1} mask=0x{2:X} rt={3} clear={4} handled={5} scene={6}", PathOf(c.transform), c.depth, c.cullingMask,
                    c.targetTexture != null ? c.targetTexture.name : "-", c.clearFlags, c == _game3d ? "game view" : _uiCams.Contains(c) ? "panel" : "NOT SHOWN IN VR",
                    UnityEngine.SceneManagement.SceneManager.GetActiveScene().name));
            }
            foreach (var cv in FindObjectsOfType<Canvas>())
            {
                if (!cv.isRootCanvas || !_seenCanvases.Add(cv.GetInstanceID())) continue;
                changed = true;
                Plugin.Log.LogInfo(string.Format("UIREC canvas '{0}' mode={1} cam={2} layer={3}", PathOf(cv.transform), cv.renderMode,
                    cv.worldCamera != null ? cv.worldCamera.name : "-", LayerMask.LayerToName(cv.gameObject.layer)));
            }
            if (changed && Time.realtimeSinceStartup >= _nextUiShot && _uiShots < 150)
            {
                _nextUiShot = Time.realtimeSinceStartup + 1.5f;
                StartCoroutine(UiShotsSoon(_uiShots++));
            }
        }

        private System.Collections.IEnumerator UiShotsSoon(int n)
        {
            yield return new WaitForSecondsRealtime(1f);   // let the screen finish appearing
            string dir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_uirec");
            System.IO.Directory.CreateDirectory(dir);
            string stamp = n.ToString("00") + "_" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            VRController.SaveRT(_uiTex, System.IO.Path.Combine(dir, stamp + "_panel.png"), true);
            ScreenCapture.CaptureScreenshot(System.IO.Path.Combine(dir, stamp + "_desktop.png"));
            Plugin.Log.LogInfo("UIREC pictures " + stamp);
        }

        // ---- Hub name ("Veggie Village" in the HUD corner): shown for a few seconds after arriving, then hidden.
        private Component _hubTitle;
        private System.Reflection.FieldInfo _hubTitleImage;
        private string _hubScene;
        private float _hubArrived;

        private void UpdateHubName()
        {
            float secs = Plugin.HubNameSeconds.Value;
            if (secs < 0f) return;   // -1 = always show (game default)
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            if (scene != _hubScene) { _hubScene = scene; _hubArrived = Time.realtimeSinceStartup; _hubTitle = null; }
            if (_hubTitle == null)
            {
                _hubTitle = FindObjectOfType<Playful.SuperLucky.Ui.UIHubTitleCard>();
                if (_hubTitle == null) return;
                if (_hubTitleImage == null)
                    _hubTitleImage = _hubTitle.GetType().GetField("_targetImage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            }
            var img = _hubTitleImage != null ? _hubTitleImage.GetValue(_hubTitle) as UnityEngine.UI.Image : null;
            if (img == null || img.sprite == null) return;
            bool inHub = scene.Contains("_Hub_");
            float a = 1f;
            if (inHub)
            {
                float t = Time.realtimeSinceStartup - _hubArrived;
                a = Mathf.Clamp01(1f - (t - secs));   // full for `secs`, then a 1 s fade
            }
            if (!Mathf.Approximately(img.canvasRenderer.GetAlpha(), a))
            {
                img.canvasRenderer.SetAlpha(a);
                if (a == 0f) Plugin.Log.LogInfo("OWNVR hub name hidden after " + secs + " s");
            }
        }

        // Menus/HUD end up in _uiTex: dedicated UI cameras (no Default layer) are pointed at it, and
        // screen-space canvases are moved onto our canvas camera.
        private void ScanUi()
        {
            if (_uiTex == null) return;
            Camera death = VRController.DeathCamera();
            var hud = FlatscreenHUDCamera.Instance;
            if (hud != null && hud.Camera != null && !_uiCams.Contains(hud.Camera)) _uiCams.Add(hud.Camera);
            foreach (var c in Camera.allCameras)
            {
                if (c.name.StartsWith("NSLTVR_") || c == _game3d || c == death || _uiCams.Contains(c) || c.targetTexture != null) continue;
                if (c.cullingMask != 0 && (c.cullingMask & 1) == 0) _uiCams.Add(c);
            }
            KeepUiCamerasOnPanel();
            foreach (var cv in FindObjectsOfType<Canvas>())
            {
                if (cv == null || !cv.isRootCanvas || cv.renderMode == RenderMode.WorldSpace) continue;
                if (cv.renderMode == RenderMode.ScreenSpaceOverlay)
                {
                    cv.renderMode = RenderMode.ScreenSpaceCamera;
                    cv.worldCamera = _uiCanvasCam;
                    cv.planeDistance = 1f;
                    Note(cv, "canvas '" + cv.name + "' (overlay) -> panel");
                    continue;
                }
                Camera wc = cv.worldCamera;
                if (wc != null && (wc.name.StartsWith("NSLTVR_") || _uiCams.Contains(wc))) continue;
                if (wc != null && wc.targetTexture != null && wc.targetTexture != _uiTex) continue;
                // Keep the game's drawing order: a canvas drawn by a game camera goes onto a canvas camera at that
                // camera's squeezed depth, not on top of everything (the title card covered the New Game
                // confirmation dialog, whose camera has depth 15). A canvas with no camera draws like an overlay.
                float orig = wc != null ? wc.depth : float.NaN;
                cv.worldCamera = wc == null ? _uiCanvasCam : CanvasCameraFor(wc);
                cv.planeDistance = Mathf.Clamp(cv.planeDistance, 0.1f, 40f);
                Note(cv, "canvas '" + cv.name + "' (camera '" + (wc != null ? wc.name : "none") + "' depth " + orig + ") -> panel");
            }
        }

        // Runs every frame: the game re-points some UI cameras at the screen whenever their menu opens (the exit
        // confirmation does). Their drawing order is kept as the game set it (dialog 15 over pause book over HUD 3),
        // squeezed between our UI clear camera (-100) and our canvas camera (-98); giving them all one depth let the
        // pause book draw over the confirmation dialog.
        private readonly Dictionary<int, float> _uiOrigDepth = new Dictionary<int, float>();
        private readonly Dictionary<string, Camera> _canvasCams = new Dictionary<string, Camera>();

        // Squeezed depth of a game camera (see KeepUiCamerasOnPanel); its canvas camera draws just after it.
        private static float SqueezedDepth(float orig) { return -99f + Mathf.Clamp(orig, -40f, 40f) * 0.02f; }

        // Same draw order as the game's camera, and the same kind of view (orthographic or its field of view): parts of
        // a canvas that sit in front of its plane, like the 3D subtitle text in cutscenes, land where the game put them.
        private Camera CanvasCameraFor(Camera orig)
        {
            string key = Mathf.RoundToInt(orig.depth * 10f) + (orig.orthographic ? "_ortho" : "_fov" + Mathf.RoundToInt(orig.fieldOfView * 10f));
            Camera c;
            if (_canvasCams.TryGetValue(key, out c) && c != null) return c;
            c = UiCamera("NSLTVR_UICanvasCam_" + key, SqueezedDepth(orig.depth) + 0.005f, CameraClearFlags.Depth, ~0);
            // Each canvas camera gets its own spot: 3D parts of a canvas (the title screen's book, cutscene subtitle text)
            // are ordinary objects that every camera nearby would draw again, in its own projection.
            c.transform.position = new Vector3(1000f * (_canvasCams.Count + 1), -5000f, 0f);
            c.nearClipPlane = _uiCanvasCam.nearClipPlane;
            c.farClipPlane = _uiCanvasCam.farClipPlane;
            c.orthographic = orig.orthographic;
            c.fieldOfView = orig.fieldOfView;
            _canvasCams[key] = c;
            Plugin.Log.LogInfo("OWNVR canvas camera " + c.name + " (like '" + orig.name + "': " + (orig.orthographic ? "orthographic" : "fov " + orig.fieldOfView) + ")");
            return c;
        }

        private void KeepUiCamerasOnPanel()
        {
            for (int i = _uiCams.Count - 1; i >= 0; i--)
            {
                Camera c = _uiCams[i];
                if (c == null) { _uiCams.RemoveAt(i); continue; }
                float orig;
                if (!_uiOrigDepth.TryGetValue(c.GetInstanceID(), out orig)) { orig = c.depth; _uiOrigDepth[c.GetInstanceID()] = orig; }
                if (c.targetTexture != _uiTex) c.targetTexture = _uiTex;
                if (c.clearFlags != CameraClearFlags.Depth && c.clearFlags != CameraClearFlags.Nothing) c.clearFlags = CameraClearFlags.Depth;
                float d = SqueezedDepth(orig);   // -99.8 .. -98.2, order preserved
                if (c.depth != d) c.depth = d;
                Note(c, "UI camera '" + c.name + "' (depth " + orig + ") -> panel");
            }
        }

        // The panel floats in front of you at eye level and turns to face you again when you look well away from it.
        private void PlacePanel(Vector3 headPos, Quaternion headRot)
        {
            if (_panel == null) return;
            float headYaw = headRot.eulerAngles.y;
            float dt = Time.unscaledDeltaTime;
            if (!_panelInit)
            {
                _panelAnchor = headPos;
                _panelYaw = _panelTargetYaw = headYaw;
                _panelInit = true;
            }
            if (Mathf.Abs(Mathf.DeltaAngle(_panelTargetYaw, headYaw)) > Plugin.UiFollowAngle.Value) _panelTargetYaw = headYaw;
            _panelYaw = Mathf.LerpAngle(_panelYaw, _panelTargetYaw, 1f - Mathf.Exp(-4f * dt));
            _panelAnchor = Vector3.Lerp(_panelAnchor, headPos, 1f - Mathf.Exp(-2f * dt));
            // Scale UI dimensions by WorldScale so they remain in real-world meters regardless of world scale
            float worldScale = Plugin.WorldScale.Value;
            float w = Mathf.Max(0.1f, Plugin.UiWidth.Value) * worldScale;
            if (_videoUp || UnityEngine.SceneManagement.SceneManager.GetActiveScene().name == "TitleScreen")
                w *= Mathf.Clamp(Plugin.TitleScreenScale.Value, 0.5f, 4f);   // the title menu and cutscenes have no 3D world around them
            Quaternion yaw = Quaternion.Euler(0f, _panelYaw, 0f);
            float distance = Mathf.Max(0.2f, Plugin.UiDistance.Value) * worldScale;
            float verticalOffset = Plugin.UiHeight.Value * worldScale;
            _panel.transform.localPosition = _panelAnchor + yaw * new Vector3(0f, verticalOffset, distance);
            _panel.transform.localRotation = yaw;
            _panel.transform.localScale = new Vector3(w, w * UiH / UiW, 1f);
            var rend = _panel.GetComponent<Renderer>();
            bool hideForTransition = Plugin.TransitionOverlay.Value == TransitionOverlayMode.None && LoadingScreenUp();
            bool panelOn = !_overlayShown && !hideForTransition;   // while the loading overlay shows the same image, hide the in-world panel
            if (_panel.activeSelf != panelOn) _panel.SetActive(panelOn);
            if (panelOn && !rend.enabled) rend.enabled = true;   // the game's LOD system likes to switch renderers off
        }

        // OpenVR's raw tangents, used the way Valve's own samples do (ComposeProjection in hellovr):
        // in Unity's y-up projection the "bottom" value is the upper edge and "top" the lower edge.
        private static Matrix4x4 Projection(float[] tan, float n, float f)
        {
            float l = tan[0], r = tan[1], top = tan[3], bottom = tan[2];
            var m = new Matrix4x4();
            m[0, 0] = 2f / (r - l);
            m[0, 2] = (r + l) / (r - l);
            m[1, 1] = 2f / (top - bottom);
            m[1, 2] = (top + bottom) / (top - bottom);
            m[2, 2] = -(f + n) / (f - n);
            m[2, 3] = -2f * f * n / (f - n);
            m[3, 2] = -1f;
            return m;
        }

        // OpenVR is right-handed (-z forward); Unity is left-handed (+z forward).
        internal static void ToUnity(HmdMatrix34_t p, out Vector3 pos, out Quaternion rot)
        {
            var m = Matrix4x4.identity;
            m[0, 0] = p.m0; m[0, 1] = p.m1; m[0, 2] = -p.m2; m[0, 3] = p.m3;
            m[1, 0] = p.m4; m[1, 1] = p.m5; m[1, 2] = -p.m6; m[1, 3] = p.m7;
            m[2, 0] = -p.m8; m[2, 1] = -p.m9; m[2, 2] = p.m10; m[2, 3] = -p.m11;
            pos = new Vector3(m[0, 3], m[1, 3], m[2, 3]);
            rot = Quaternion.LookRotation(m.GetColumn(2), m.GetColumn(1));
        }

        // Under Proton, SteamVR's screenshot and mirror-texture calls go through DXVK interop and crashed the game (F12
        // during the intro). There the screenshot is the left eye as we submit it, plus the panel: Unity only.
        internal static bool SaveOwnImages(string reason)
        {
            var me = s_instance;
            if (!IsWine || me == null || !me._ok || me._rt[0] == null) return false;
            try
            {
                string dir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots");
                System.IO.Directory.CreateDirectory(dir);
                string b = System.IO.Path.Combine(dir, "headset_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"));
                VRController.SaveRT(me._rt[0], b + "_lefteye.png", true);
                if (me._uiTex != null) VRController.SaveRT(me._uiTex, b + "_panel.png", false);
                Plugin.Log.LogInfo("OWNVR screenshot (" + reason + "): " + b + "_lefteye.png");
            }
            catch (Exception ex) { Plugin.Log.LogError("OWNVR screenshot failed: " + ex.Message); }
            return true;
        }

        private void Shot(string reason)
        {
            if (SaveOwnImages(reason)) return;
            try
            {
                string dir = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_snapshots");
                System.IO.Directory.CreateDirectory(dir);
                string b = System.IO.Path.Combine(dir, "own_" + (_shot++).ToString("000"));
                uint handle = 0;
                var e = OpenVR.Screenshots != null ? OpenVR.Screenshots.TakeStereoScreenshot(ref handle, b + "_submitted_preview", b + "_submitted_vr") : EVRScreenshotError.RequestFailed;
                VRInputManager.SaveMirrorTexture(OpenVR.Compositor, b + "_mirror.png");
                Plugin.Log.LogInfo("OWNVR shot (" + reason + "): " + e + " scene=" + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name +
                    " lastRenderer=" + OpenVR.Compositor.GetLastFrameRenderer() + " ourPid=" + System.Diagnostics.Process.GetCurrentProcess().Id);
            }
            catch (Exception ex) { Plugin.Log.LogError("OWNVR shot failed: " + ex.Message); }
        }

        // Quitting: stop rendering and submitting first. Shutting OpenVR down here raced with the render thread
        // (still in Submit/WaitGetPoses) and hung or crashed the game on exit; the connection closes with the process.
        private static volatile bool s_quitting;
        private static OwnVR s_instance;

        internal static void BeginQuit(string why)
        {
            if (s_quitting) return;
            s_quitting = true;
            QuitTrace("BeginQuit " + why);
            if (s_instance == null || !s_instance._ok) return;   // never connected to SteamVR: normal exit, no safety net
            StartExitSafetyNet();
            Plugin.Log.LogInfo("OWNVR: quitting (" + why + "), stopped submitting frames.");
            s_instance._ok = false;
            s_instance.StopAllCoroutines();
            try { if (s_overlay != 0) OpenVR.Overlay.HideOverlay(s_overlay); } catch (Exception) { }
            for (int i = 0; i < 2; i++)
                if (s_instance._eyes[i] != null) s_instance._eyes[i].targetTexture = null;
            // Queue the shutdown on the render thread, then wait for it (GetNativeTexturePtr syncs with that thread).
            GL.IssuePluginEvent(s_fnPtr, 2);
            if (s_instance._rt[0] != null) s_instance._rt[0].GetNativeTexturePtr();
            QuitTrace("render thread synced");
            for (int i = 0; i < 2; i++)
                if (s_instance._rt[i] != null) { s_instance._rt[i].Release(); s_instance._rt[i] = null; }
            QuitTrace("eye textures released");
            if (s_instance._alphaOne != null) { UnityEngine.Object.Destroy(s_instance._alphaOne); s_instance._alphaOne = null; }
        }

        private void Awake() { s_instance = this; }

        // Written straight to disk (BepInEx's log is buffered and lost if the process hangs and gets killed).
        internal static void QuitTrace(string msg)
        {
            try
            {
                System.IO.File.AppendAllText(System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "nsltvr_quit.txt"),
                    DateTime.Now.ToString("HH:mm:ss.fff") + " [" + System.Threading.Thread.CurrentThread.ManagedThreadId + "] " + msg + "\r\n");
            }
            catch (Exception) { }
        }

        // By now no frames have been queued for a while, so the render thread is no longer inside OpenVR.
        private void OnDestroy()
        {
            QuitTrace("OwnVR.OnDestroy, render thread phase=" + s_phase);
        }

        // Once the render thread has run our (managed) submit callback, Unity's final engine shutdown deadlocks
        // (flat mode exits in ~1.5 s; without submitting, VR mode does too). Managed threads are frozen by then, so
        // the safety net is a tiny external command: 6 s after quitting starts (the game's save, an 11 KB write
        // through Steam, is long done), force-close this exact nslt.exe process if it is still running.
        private static void StartExitSafetyNet()
        {
            try
            {
                int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
                // Wine's taskkill has no /FI filters (it rejects the whole command), only /PID or /IM.
                string kill = IsWine ? "taskkill /F /PID " + pid
                                     : "taskkill /F /FI \"PID eq " + pid + "\" /FI \"IMAGENAME eq nslt.exe\"";
                var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c ping -n 7 127.0.0.1 >nul & " + kill);
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
                System.Diagnostics.Process.Start(psi);
                QuitTrace("exit safety net armed for pid " + pid);
            }
            catch (Exception e) { QuitTrace("exit safety net failed: " + e.Message); }
        }

        private void OnApplicationQuit() { BeginQuit("OnApplicationQuit"); }

        // Temporarily disable desktop camera rendering while keeping its transform and cullingMask intact for VR cameras
        private void OnPreCull()
        {
            // Only suppress desktop 3D rendering when in Mirror mode (not Spectator)
            // NEVER permanently zero _game3d.cullingMask - VR eye cameras copy it every frame
            bool shouldBeMirrored = Plugin.DesktopView.Value == DesktopViewMode.Mirror;
            if (shouldBeMirrored && _game3d != null)
            {
                // Save current mask before temporary suppression
                _origCullingMask = _game3d.cullingMask;
                // Temporarily suppress desktop 3D rendering (will be restored in OnPostRender)
                _game3d.cullingMask = 0;
                _desktopMirrored = true;
            }
        }

        private void OnPostRender()
        {
            // Always restore culling mask after VR rendering, regardless of mode
            // This ensures _game3d.cullingMask is never permanently zeroed
            if (_desktopMirrored && _game3d != null)
            {
                _game3d.cullingMask = _origCullingMask;
                _desktopMirrored = false;
            }
        }
    }

    // On the panel's clear camera: puts a playing cutscene video under the menus (see OwnVR.DrawVideoLayer).
    internal class OwnVideoLayer : MonoBehaviour
    {
        internal OwnVR Owner;
        private void OnPostRender() { if (Owner != null) Owner.DrawVideoLayer(); }
    }
}
