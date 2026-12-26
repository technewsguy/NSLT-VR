// NSLT-VR: VR mod for New Super Lucky's Tale (Unity 2017.4, Mono, BepInEx 5).
// Written in C# 5 so it builds with the .NET Framework csc against the game's .NET 3.5 profile.
using System;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.XR;
using GameConfiguration = Playful.SuperLucky.Global.GameConfiguration;
using CameraManager = Playful.SuperLucky.Camera.CameraManager;

namespace NSLTVR
{
    public enum YawFollowMode { Smooth, Snap, Fixed }
    public enum DesktopViewMode { Mirror, Spectator }
    public enum ControlsGuideMode { TitleScreenAndPause, TitleScreen, Always, Never }
    public enum TransitionOverlayMode { None, Transparent, Opaque }

    [BepInPlugin(Guid, "NSLT-VR", Version)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "nsltvr.mod";
        public const string Version = "1.2.0";

        internal static ManualLogSource Log;
        internal static Plugin Instance;

        // General
        internal static ConfigEntry<bool> EnableVR;
        internal static ConfigEntry<bool> ExperimentalNativeVRCamera;
        internal static ConfigEntry<float> EyeResolutionScale;
        internal static ConfigEntry<DesktopViewMode> DesktopView;
        // Camera
        internal static ConfigEntry<float> WorldScale;
        internal static ConfigEntry<float> CameraForwardOffset;
        internal static ConfigEntry<float> OffsetBack;
        internal static ConfigEntry<float> OffsetUp;
        internal static ConfigEntry<bool> KeepGamePitch;
        internal static ConfigEntry<YawFollowMode> YawMode;
        internal static ConfigEntry<float> SnapAngle;
        internal static ConfigEntry<int> EyeMSAA;
        internal static ConfigEntry<string> EyeAntiAliasing;
        internal static ConfigEntry<float> YawSharpness;
        internal static ConfigEntry<float> PositionSharpness;
        // Zoom
        internal static ConfigEntry<float> ZoomSpeed;
        internal static ConfigEntry<float> ZoomMinDistance;
        internal static ConfigEntry<float> ZoomMaxDistance;
		internal static ConfigEntry<float> ZoomDefaultDistance;
        // UI
        internal static ConfigEntry<float> UiDistance;
        internal static ConfigEntry<float> UiWidth;
        internal static ConfigEntry<float> UiHeight;
        internal static ConfigEntry<bool> HeadLockedFade;
        internal static ConfigEntry<float> UiFollowAngle;
        internal static ConfigEntry<float> HeadsetScreenshotMinutes;
        internal static ConfigEntry<bool> TestPattern;
        internal static ConfigEntry<bool> DirectCamera;
        internal static ConfigEntry<int> BaselineStage;
        internal static ConfigEntry<int> BaselineTracking;
        internal static ConfigEntry<bool> OwnFlipV;
        internal static ConfigEntry<bool> SharedReflectionView;
        internal static ConfigEntry<bool> SeeThroughSilhouette;
        internal static ConfigEntry<bool> HideScreenGrabEffects;
        internal static ConfigEntry<float> TitleScreenScale;
        internal static ConfigEntry<float> HubNameSeconds;
        internal static ConfigEntry<bool> RecordUi;
        internal static ConfigEntry<TransitionOverlayMode> TransitionOverlay;
        // Keys
        internal static ConfigEntry<KeyCode> KeyRecenter;
        internal static ConfigEntry<KeyCode> KeyScaleDown;
        internal static ConfigEntry<KeyCode> KeyScaleUp;
        internal static ConfigEntry<KeyCode> KeyCloser;
        internal static ConfigEntry<KeyCode> KeyFarther;
        internal static ConfigEntry<KeyCode> KeyYawMode;
        internal static ConfigEntry<KeyCode> KeySnapshot;
        // Controllers
        internal static ConfigEntry<bool> EnableControllers;
        internal static ConfigEntry<bool> ShowControllers;
        internal static ConfigEntry<float> ControllerVisibility;
        internal static ConfigEntry<ControlsGuideMode> ControlsGuide;
        internal static ConfigEntry<int> StickAxis;
        internal static ConfigEntry<float> HapticStrength;
        internal static ConfigEntry<bool> LogControllerButtons;
        // Debug

        private void Awake()
        {
            Log = Logger;
            Instance = this;

            EnableVR = Config.Bind("General", "EnableVR", true, "Master switch. false = play the game normally on the monitor.");
            ExperimentalNativeVRCamera = Config.Bind("General", "ExperimentalNativeVRCamera", false,
                "EXPERIMENTAL: re-enable the game's leftover original-Lucky's-Tale VR camera code instead of the mod's camera rig. Likely to break in many levels.");
            EyeResolutionScale = Config.Bind("General", "EyeResolutionScale", 1.0f, "Per-eye render resolution multiplier (on top of SteamVR's own supersampling).");
            DesktopView = Config.Bind("General", "DesktopView", DesktopViewMode.Mirror,
                "Mirror = monitor shows the headset view (fastest). Spectator = monitor shows the normal flat game camera + HUD (costs an extra scene render).");

            WorldScale = Config.Bind("Camera", "WorldScale", 12.0f, "Multiplier for virtual IPD and HMD positional movement. Higher values shrink the world into a miniature diorama with stronger 3D depth.");
            CameraForwardOffset = Config.Bind("Camera", "CameraForwardOffset", 0.0f, "Distance in meters to push the VR camera rig closer to Lucky along the game camera's forward vector.");
            OffsetBack = Config.Bind("Camera", "OffsetBack", 0.0f, "Extra distance (game units) to pull the VR viewpoint back from the game camera.");
            OffsetUp = Config.Bind("Camera", "OffsetUp", 0.0f, "Extra height (game units) to raise the VR viewpoint above the game camera.");
            KeepGamePitch = Config.Bind("Camera", "KeepGamePitch", false, "Follow the game camera's up/down tilt. Off (recommended) keeps the horizon level; you look down at Lucky yourself.");
            YawMode = Config.Bind("Camera", "YawMode", YawFollowMode.Snap,
                "Smooth = follow smoothly. Snap = manual right-stick snap turns only (no auto-rotation). Fixed = automatic level snap turns only (no manual rotation).");
            SnapAngle = Config.Bind("Camera", "SnapAngle", 30f, "Degrees per snap step. Applies to both Snap (manual right-stick) and Fixed (automatic) yaw modes.");
            EyeMSAA = Config.Bind("Camera", "EyeMSAA", 1, new ConfigDescription("MSAA sample count for VR eye textures (1 = Off, 2 = 2x, 4 = 4x, 8 = 8x)", new AcceptableValueList<int>(1, 2, 4, 8)));
            EyeAntiAliasing = Config.Bind("Camera", "EyeAntiAliasing", "Off", new ConfigDescription("Post-process anti-aliasing mode on VR eye cameras", new AcceptableValueList<string>("Off", "FXAA1PresetA", "FXAA1PresetB", "FXAA2", "FXAA3Console", "NFAA", "SSAA", "DLAA")));
            YawSharpness = Config.Bind("Camera", "YawSharpness", 6f, "How quickly Smooth yaw catches up (higher = snappier, 0 = instant).");
            PositionSharpness = Config.Bind("Camera", "PositionSharpness", 12f, "How quickly the viewpoint catches up to the game camera (higher = tighter, 0 = instant). Smooths out camera shake.");

            ZoomSpeed = Config.Bind("Camera", "ZoomSpeed", 20f, "Speed of zoom when holding L3 and moving right stick up/down.");
            ZoomMinDistance = Config.Bind("Camera", "ZoomMinDistance", 2f, "Minimum zoom distance (closest to character).");
            ZoomMaxDistance = Config.Bind("Camera", "ZoomMaxDistance", 30f, "Maximum zoom distance (farthest from character).");
            // NOTE: ZoomDefaultDistance was moved from "VR" to "Camera" section for config parity with other zoom settings.
            // Existing config files with [VR] ZoomDefaultDistance will still work; BepInEx will migrate on first load.
            ZoomDefaultDistance = Config.Bind("Camera", "ZoomDefaultDistance", 10f, "Starting camera distance from Lucky when entering a level.");

            UiDistance = Config.Bind("UI", "Distance", 1.4f, "Distance of the floating HUD/menu panel from your head (meters, before world scale).");
            UiWidth = Config.Bind("UI", "Width", 1.6f, "Width of the floating HUD/menu panel (meters, before world scale).");
            UiHeight = Config.Bind("UI", "VerticalOffset", -0.1f, "Vertical offset of the HUD/menu panel relative to eye level.");
            UiFollowAngle = Config.Bind("UI", "FollowAngle", 35f, "When you look more than this many degrees away from the HUD/menu panel, it turns to face you again.");
            TitleScreenScale = Config.Bind("UI", "TitleScreenScale", 1.75f, "Size of the floating screen on the title screen, relative to Width (1 = same as in game).");
            HubNameSeconds = Config.Bind("UI", "HubNameSeconds", 5f, "How long the hub's name (e.g. Veggie Village) stays in the HUD corner after you arrive, in seconds. -1 = always (game default), 0 = never.");
            RecordUi = Config.Bind("Debug", "RecordUi", false, "Troubleshooting: log each new camera/menu and save pictures of the VR panel and desktop window to BepInEx\\nsltvr_uirec.");
            HeadLockedFade = Config.Bind("UI", "HeadLockedFade", true, "Fade the VR view to black during the game's screen fades / level transitions.");
            TransitionOverlay = Config.Bind("UI", "TransitionOverlay", TransitionOverlayMode.None, "Transition loading screen overlay mode in VR: None, Transparent, or Opaque.");

            KeyRecenter = Config.Bind("Keys", "Recenter", KeyCode.F8, "Recenter the headset. (Gamepad: hold Back/View and press Left Bumper.)");
            KeyScaleDown = Config.Bind("Keys", "WorldScaleDown", KeyCode.F9, "Decrease world scale.");
            KeyScaleUp = Config.Bind("Keys", "WorldScaleUp", KeyCode.F10, "Increase world scale.");
            KeyCloser = Config.Bind("Keys", "MoveCloser", KeyCode.F6, "Move the viewpoint closer to the game camera target.");
            KeyFarther = Config.Bind("Keys", "MoveFarther", KeyCode.F7, "Pull the viewpoint farther back.");
            KeyYawMode = Config.Bind("Keys", "CycleYawMode", KeyCode.F11, "Cycle yaw mode Smooth -> Snap -> Fixed.");
            KeySnapshot = Config.Bind("Keys", "DebugSnapshot", KeyCode.F12, "Save PNGs of the VR eye view and the UI panel to BepInEx\\nsltvr_snapshots (for bug reports).");

            EnableControllers = Config.Bind("Controllers", "Enable", true,
                "Play with motion controllers (they act as a gamepad; a real gamepad keeps working too). Layout: left stick move, right stick camera, " +
                "right A = A (jump), right B = B, right trigger = gamepad left trigger, left trigger or left A = X, left B = Y, " +
                "right stick click = Start (pause), left stick click recenter game camera, both stick clicks recenter VR view.");
            ShowControllers = Config.Bind("Controllers", "ShowControllers", true, "Draw faint ghost versions of your motion controllers in VR.");
            ControlsGuide = Config.Bind("Controllers", "ControlsGuide", ControlsGuideMode.TitleScreenAndPause,
                "Labels next to each controller button saying what it does. TitleScreenAndPause = on the title screen and whenever the pause menu is open; TitleScreen; Always; Never.");
            ControllerVisibility = Config.Bind("Controllers", "ControllerVisibility", 0.35f,
                "How visible the ghost controllers are (0.05 = barely there, 1 = bright).");
            StickAxis = Config.Bind("Controllers", "StickAxis", 0,
                "Which OpenVR controller axis (0-4) is used as the thumbstick. 0 works for Index/Touch/Vive under SteamVR's legacy bindings; change only if the stick doesn't move Lucky (see the [L]/[R] lines in the log).");
            HapticStrength = Config.Bind("Controllers", "HapticStrength", 1f, "Controller vibration strength (0 = off, 1 = full).");
            LogControllerButtons = Config.Bind("Controllers", "LogButtons", true, "Log raw controller button/axis state whenever a button changes (for troubleshooting mappings).");

            HeadsetScreenshotMinutes = Config.Bind("Debug", "HeadsetScreenshotMinutes", 0f,
                "For troubleshooting: save a SteamVR screenshot of the real headset view every 15 s for this many minutes after launch (0 = off). Saved to BepInEx\\nsltvr_snapshots.");
            DirectCamera = Config.Bind("General", "DirectCamera", true, "true = one VR camera inside the rig (like VRGIN/VookaRaylee). false = render each eye to a texture and present it at the head pose.");
            TestPattern = Config.Bind("Debug", "TestPattern", false, "For troubleshooting: the VR eye camera shows solid magenta instead of the game.");
            BaselineStage = Config.Bind("Debug", "BaselineStage", 4,
                "Renderer. 4 = normal (the mod renders each eye and hands the frames to SteamVR itself). " +
                "0 = old renderer through Unity's built-in VR (shows black in this game). 1-3 = troubleshooting stages.");
            BaselineTracking = Config.Bind("Debug", "BaselineTracking", 0,
                "Troubleshooting only. 0 = leave tracking space alone. 1 = Unity room-scale. 2 = force SteamVR's compositor to Unity's tracking space every frame.");
            SharedReflectionView = Config.Bind("Camera", "SharedReflectionView", true,
                "Use the original Lucky's Tale VR shader mode: both eyes share one viewpoint for shine and reflections (false = each eye computes its own).");
            SeeThroughSilhouette = Config.Bind("Camera", "SeeThroughSilhouette", false,
                "Show the game's x-ray silhouette of Lucky through walls in VR. The game decides it from the desktop camera's view, so in VR it shows as a faint ghost in the wrong place.");
            HideScreenGrabEffects = Config.Bind("Camera", "HideScreenGrabEffects", true,
                "Hide effects that copy the screen (e.g. in Veggie Village) from the VR view. They reuse the desktop camera's picture, which shows as a faint ghost over everything in VR.");
            OwnFlipV = Config.Bind("Debug", "OwnFlipV", true, "Stage 4: flip the eye images vertically when handing them to SteamVR (set false if the view is upside down).");

            try
            {
                new Harmony(Guid).PatchAll(typeof(Plugin).Assembly);
            }
            catch (Exception e)
            {
                Log.LogError("Harmony patching failed: " + e);
            }

            Log.LogInfo(string.Format("XR supported devices: [{0}], loaded: '{1}', present: {2}, enabled: {3}",
                string.Join(", ", XRSettings.supportedDevices), XRSettings.loadedDeviceName, XRDevice.isPresent, XRSettings.enabled));

            if (!EnableVR.Value)
            {
                if (XRSettings.loadedDeviceName != "None" && XRSettings.loadedDeviceName != "")
                {
                    XRSettings.LoadDeviceByName("None");
                }
                Log.LogInfo("EnableVR=false; running flat.");
                return;
            }

            if (BaselineStage.Value == 4)
            {
                if (XRSettings.loadedDeviceName != "None" && XRSettings.loadedDeviceName != "") XRSettings.LoadDeviceByName("None");
                var o = new GameObject("NSLTVR_OwnVR");
                DontDestroyOnLoad(o);   // not HideAndDontSave: hidden objects don't get OnApplicationQuit
                o.AddComponent<OwnVR>();
                Log.LogInfo("OWNVR: Unity VR off, mod submits frames to SteamVR itself.");
                CheckSteamVRSection();
                return;
            }

            if (Array.IndexOf(XRSettings.supportedDevices, "OpenVR") < 0)
            {
                Log.LogError("OpenVR is not in the build's VR device list. Run the installer (it patches globalgamemanagers) and make sure nslt_Data\\Plugins\\openvr_api.dll exists.");
                return;
            }
            if (XRSettings.loadedDeviceName != "OpenVR")
            {
                Log.LogInfo("Loading OpenVR device...");
                XRSettings.LoadDeviceByName("OpenVR");
            }

            if (BaselineStage.Value > 0)
            {
                var b = new GameObject("NSLTVR_Baseline");
                DontDestroyOnLoad(b);
                b.hideFlags = HideFlags.HideAndDontSave;
                b.AddComponent<BaselineVR>();
                return;
            }

            if (!ExperimentalNativeVRCamera.Value)
            {
                // Before a scene's cameras ever render, make them all non-stereo. If a camera renders even once as a
                // stereo camera, Unity permanently overwrites its field of view with the headset's (broke the pause book).
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) => DemoteAllGameCameras();
                DemoteAllGameCameras();
            }

            var go = new GameObject("NSLTVR_Controller");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<VRController>();
        }

        // The installer lists the game in Steam's VR section (installer\SteamVRTag.cs, also compiled into this plugin).
        // Steam drops that whenever Valve updates the game's store info; then this starts the installer's helper, which
        // lists it again after Steam closes. Started through WMI so it isn't part of the game's process tree (Steam would
        // otherwise show the game as running until the helper ends). Windows only: under Proton, Steam runs on Linux.
        static void CheckSteamVRSection()
        {
            var t = new System.Threading.Thread(() =>
            {
                try
                {
                    if (Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Wine") != null) return;
                    if (SteamVRTag.IsTagged() != false) return;
                    string gameDir = System.IO.Path.GetDirectoryName(System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName);
                    string helper = System.IO.Path.Combine(gameDir, "NSLT-VR Uninstall.exe");
                    if (!System.IO.File.Exists(helper)) return;
                    SteamVRTag.StartWaiter(helper);
                    Log.LogInfo("Steam dropped the game from its VR section; it's listed again after Steam closes.");
                }
                catch (Exception e) { Log.LogWarning("Steam VR section check failed: " + e.Message); }
            });
            t.IsBackground = true;
            t.Start();
        }

        internal static void DemoteAllGameCameras()
        {
            foreach (var c in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (c == null || c.name.StartsWith("NSLTVR_")) continue;
                if (c.stereoTargetEye != StereoTargetEyeMask.None) c.stereoTargetEye = StereoTargetEyeMask.None;
            }
        }

        internal static bool VRActive
        {
            get { return EnableVR.Value && XRSettings.loadedDeviceName == "OpenVR"; }
        }
    }

    // Exit menu -> Application.Quit(): stop handing frames to SteamVR before Unity starts tearing down.
    [HarmonyPatch(typeof(Application), "Quit", new Type[0])]
    internal static class Patch_ApplicationQuit
    {
        private static void Prefix()
        {
            OwnVR.BeginQuit("Application.Quit");
        }
    }

    // Re-enables the game's leftover VR camera mode when the experimental option is on.
    [HarmonyPatch(typeof(GameConfiguration), "CalculateShouldBeInVR")]
    internal static class Patch_CalculateShouldBeInVR
    {
        private static void Postfix(ref bool __result)
        {
            if (Plugin.EnableVR.Value && Plugin.ExperimentalNativeVRCamera.Value)
            {
                __result = true;
            }
        }
    }

    // In flat mode the game turns XR off when the camera is created; turn it straight back on.
    [HarmonyPatch(typeof(CameraManager), "EnableCamera")]
    internal static class Patch_EnableCamera
    {
        private static System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> code)
        {
            return XRGuard.Rewrite(code, "CameraManager.EnableCamera");
        }

        private static void Postfix()
        {
            if (Plugin.VRActive && !XRSettings.enabled)
            {
                XRSettings.enabled = true;
            }
        }
    }

    // Changing resolution / fullscreen mode makes Unity 2017 tear down and recreate its VR device; afterwards the
    // frames it hands SteamVR are black. The desktop window doesn't matter in VR, so skip those changes.
    [HarmonyPatch(typeof(Playful.Unity.Utility.GraphicsSettings), "SetResolution")]
    internal static class Patch_GraphicsSetResolution
    {
        private static bool Prefix()
        {
            if (!Plugin.VRActive) return true;
            Plugin.Log.LogInfo("Skipped the game's resolution change (VR active).");
            return false;
        }
    }

    [HarmonyPatch(typeof(Playful.Unity.Utility.GraphicsSettings), "ApplyAllSettings")]
    internal static class Patch_GraphicsApplyAll
    {
        private static readonly System.Reflection.MethodInfo FullScreenSetter = AccessTools.PropertySetter(typeof(Screen), "fullScreen");
        private static readonly System.Reflection.MethodInfo Replacement = AccessTools.Method(typeof(Patch_GraphicsApplyAll), "SetFullScreen");

        public static void SetFullScreen(bool value)
        {
            if (Plugin.VRActive) return;
            Screen.fullScreen = value;
        }

        private static System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> code)
        {
            foreach (var ins in code)
            {
                if ((ins.opcode == System.Reflection.Emit.OpCodes.Call || ins.opcode == System.Reflection.Emit.OpCodes.Callvirt) && Equals(ins.operand, FullScreenSetter))
                {
                    ins.opcode = System.Reflection.Emit.OpCodes.Call;
                    ins.operand = Replacement;
                }
                yield return ins;
            }
        }
    }

    [HarmonyPatch(typeof(StaticCamera), "Awake")]
    internal static class Patch_StaticCameraAwake
    {
        private static System.Collections.Generic.IEnumerable<CodeInstruction> Transpiler(System.Collections.Generic.IEnumerable<CodeInstruction> code)
        {
            return XRGuard.Rewrite(code, "StaticCamera.Awake");
        }
    }

    // The game (flat mode) turns XR off with "XRSettings.enabled = false" when cameras are created. Turning XR off and
    // back on makes Unity 2017 disconnect from SteamVR and reconnect, which SteamVR treats as the game exiting:
    // its dashboard then stays stuck in front of the game ("Resume Game" does nothing). These patches route those
    // calls through SetEnabled below, which ignores "off" while the mod's VR is active.
    internal static class XRGuard
    {
        private static readonly System.Reflection.MethodInfo Setter = AccessTools.PropertySetter(typeof(XRSettings), "enabled");
        private static readonly System.Reflection.MethodInfo Replacement = AccessTools.Method(typeof(XRGuard), "SetEnabled");

        public static void SetEnabled(bool value)
        {
            if (!value && Plugin.VRActive)
            {
                Plugin.Log.LogInfo("Blocked the game from turning XR off.");
                return;
            }
            XRSettings.enabled = value;
        }

        public static System.Collections.Generic.IEnumerable<CodeInstruction> Rewrite(System.Collections.Generic.IEnumerable<CodeInstruction> code, string where)
        {
            int n = 0;
            foreach (var ins in code)
            {
                if ((ins.opcode == System.Reflection.Emit.OpCodes.Call || ins.opcode == System.Reflection.Emit.OpCodes.Callvirt) && Equals(ins.operand, Setter))
                {
                    ins.opcode = System.Reflection.Emit.OpCodes.Call;
                    ins.operand = Replacement;
                    n++;
                }
                yield return ins;
            }
            Plugin.Log.LogInfo("XR guard: patched " + n + " XRSettings.enabled call(s) in " + where);
        }
    }
}
