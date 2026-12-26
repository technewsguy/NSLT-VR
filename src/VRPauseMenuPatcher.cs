// NSLT-VR: VR Options menu injection into the game's pause menu.
// Adds a "VR Options" button to the pause menu that opens an interactive sub-panel
// for live tuning of VR settings via VR controllers and gamepad.
using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using TMPro;
using BepInEx.Configuration;

namespace NSLTVR
{
    /// <summary>
    /// Manages the VR Options sub-panel and its interactive controls.
    /// </summary>
    internal class VRPauseMenuManager : MonoBehaviour
    {
        private static VRPauseMenuManager _instance;
        internal static VRPauseMenuManager Instance
        {
            get
            {
                if (_instance == null)
                {
                    var go = new GameObject("NSLTVR_VRPauseMenuManager");
                    DontDestroyOnLoad(go);
                    _instance = go.AddComponent<VRPauseMenuManager>();
                }
                return _instance;
            }
        }

        internal UIButton _vrOptionsButton;
        internal bool _panelOpen;
        
        // Native sub-menu buttons (cloned from pause menu template)
        internal List<UIButton> _vrSubmenuButtons = new List<UIButton>();
        private UIButton _worldScaleButton;
        private UIButton _cameraModeButton;
        private UIButton _snapAngleButton;
        private UIButton _desktopViewButton;
        private UIButton _renderScaleButton;
        private UIButton _antiAliasingButton;
        private UIButton _transitionOverlayButton;
        private TextMeshPro _worldScaleLabel;
        private TextMeshPro _cameraModeLabel;
        private TextMeshPro _snapAngleLabel;
        private TextMeshPro _desktopViewLabel;
        private TextMeshPro _renderScaleLabel;
        private TextMeshPro _antiAliasingLabel;
        private TextMeshPro _transitionOverlayLabel;
        
        // World Scale preset values for interactive selector
        private static readonly float[] worldScalePresets = { 1f, 3f, 5f, 8f, 10f, 12f, 15f, 20f, 25f };
        private int _currentWorldScalePresetIndex = 5; // Default to 12x (index 5)
        
        // Camera Mode preset values for interactive selector
        // Includes YawFollowMode enum values: Snap, Smooth (Fixed removed from menu presets)
        private static readonly YawFollowMode[] cameraModePresets = { YawFollowMode.Snap, YawFollowMode.Smooth };
        private int _currentCameraModePresetIndex = 0; // Default to Snap (index 0)

        // Snap Angle preset values for interactive selector
        private static readonly float[] snapAnglePresets = { 5f, 10f, 15f, 20f, 30f, 45f, 60f, 90f };
        private int _currentSnapAnglePresetIndex = 4; // Default to 30° (index 4) to match Plugin.SnapAngle default

        // Desktop View preset values for interactive selector
        private static readonly DesktopViewMode[] desktopViewPresets = { DesktopViewMode.Mirror, DesktopViewMode.Spectator };
        private int _currentDesktopViewPresetIndex = 0; // Default to Mirror (index 0)

        // Render Scale preset values for interactive selector
        private static readonly float[] renderScalePresets = { 0.6f, 0.8f, 1.0f, 1.2f, 1.4f, 1.5f };
        private int _currentRenderScalePresetIndex = 2; // Default to 1.0x (index 2)

        // Anti-Aliasing preset values for interactive selector
        private static readonly string[] antiAliasingPresets = { "Off", "FXAA2", "FXAA3Console", "NFAA", "SSAA" };
        private int _currentAntiAliasingPresetIndex = 2; // Default to FXAA3Console (index 2)

        // Transition Overlay preset values for interactive selector
        private static readonly TransitionOverlayMode[] transitionOverlayPresets = { TransitionOverlayMode.None, TransitionOverlayMode.Transparent, TransitionOverlayMode.Opaque };
        private int _currentTransitionOverlayPresetIndex = 0; // Default to None (index 0)
        
        // Original pause menu buttons to restore when closing sub-menu
        internal List<UIButton> _originalPauseMenuButtons = new List<UIButton>();
        
        // Cached references from the pause menu controller for back-button handling
        private object _pauseMenuController;
        private FieldInfo _actionsField;
        private PropertyInfo _backActionProp;
        private PropertyInfo _closeActionProp;
        
        // Controller input state for B button, A button, and stick navigation
        internal bool _lastBPressed;
        private bool _lastAPressed;

        // CRITICAL FIX: Suppress native back/cancel action for N frames after closing VR panel
        // This prevents UIPauseMenuController's native B/Back handler from also triggering resume/close
        internal int _suppressBackFrames = 0;

        // CRITICAL FIX: Guard flag to prevent VRPauseMenuLifecycleWatcher.OnDisable from clearing
        // _originalPauseMenuButtons while CloseVRPanel() is actively running.
        private static bool _isClosingPanel;

        // CRITICAL FIX: Guard flag to prevent Timeline ActivationMixerPlayable.SettingActive from
        // triggering OnDisable/OnDestroy that clears _panelOpen before B button can be processed.
        // Set to true during Timeline page-flip animations to ignore lifecycle callbacks.
        private static bool _isTimelineFlipping;

        // Multi-header tracking: collect ALL TMP_Text headers matching "main menu" or "pause menu"
        private class HeaderInfo
        {
            public TMPro.TMP_Text tmpText;
            public string originalText;
            public List<Component> iLocComponents = new List<Component>();
        }
        private List<HeaderInfo> _collectedHeaders = new List<HeaderInfo>();
        
        // Cached PlayableDirector components for page flip animations
        private UnityEngine.Playables.PlayableDirector _flutterPagesForward;
        private UnityEngine.Playables.PlayableDirector _flutterPagesBackward;

        // Cached Wwise click sound event names for VR buttons
        internal static string _clickSfxEvent = null;
        internal static string _backSfxEvent = null;
        private static MethodInfo _akPostEventMethod = null;
        private static Type _akSoundEngineType = null;
        private static MethodInfo _akRegisterGameObjMethod = null;
        private static GameObject _lastRegisteredEmitter = null;

        /// <summary>
        /// Ensures AkSoundEngine.PostEvent reflection lookup is completed.
        /// Called once during InjectVRButton() to guarantee first-click sound works immediately.
        /// </summary>
        internal static void EnsureAkSoundEngine()
        {
            // Always try to cache both methods, even if one is already populated
            bool needsPostEvent = (_akPostEventMethod == null);
            bool needsRegisterGameObj = (_akRegisterGameObjMethod == null);
            
            if (!needsPostEvent && !needsRegisterGameObj) return;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                _akSoundEngineType = assembly.GetType("AkSoundEngine");
                if (_akSoundEngineType != null)
                {
                    if (needsPostEvent)
                    {
                        _akPostEventMethod = _akSoundEngineType.GetMethod("PostEvent", new Type[] { typeof(string), typeof(GameObject) });
                    }
                    if (needsRegisterGameObj)
                    {
                        _akRegisterGameObjMethod = _akSoundEngineType.GetMethod("RegisterGameObj", BindingFlags.Public | BindingFlags.Static, null, new Type[] { typeof(GameObject) }, null);
                    }
                    
                    if (_akPostEventMethod != null && _akRegisterGameObjMethod != null)
                    {
                        return;
                    }
                }
            }

            if (needsPostEvent)
            {
                Plugin.Log.LogWarning("[NSLTVR] Could not find AkSoundEngine.PostEvent method");
            }
            if (needsRegisterGameObj)
            {
                Plugin.Log.LogWarning("[NSLTVR] Could not find AkSoundEngine.RegisterGameObj method");
            }
        }

        /// <summary>
        /// Plays a Wwise UI sound event using AkSoundEngine.PostEvent.
        /// </summary>
        internal static void PlayUISound(string eventName, GameObject targetObj)
        {
            if (string.IsNullOrEmpty(eventName))
            {
                Plugin.Log.LogWarning("[NSLTVR] PlayUISound called with null/empty event name");
                return;
            }

            try
            {
                // Ensure AkSoundEngine is cached (safe fallback if InjectVRButton wasn't called)
                if (_akPostEventMethod == null)
                {
                    EnsureAkSoundEngine();
                    if (_akPostEventMethod == null)
                    {
                        return;
                    }
                }

                // Use targetObj or fallback to persistent UI GameObject
                // CRITICAL: Do NOT use freshly cloned VR buttons as emitter - they lack AkGameObj registration on first click
                // Instead, prioritize the pause menu controller (always registered) or AudioListener/Camera.main
                GameObject soundTarget = targetObj;
                
                // Treat destroyed or inactive _lastRegisteredEmitter as stale
                bool isStaleEmitter = (_lastRegisteredEmitter == null || !_lastRegisteredEmitter.activeInHierarchy);
                
                if (soundTarget == null)
                {
                    // Try pause menu controller first (always has registered AkGameObj)
                    if (_instance != null && _instance._pauseMenuController != null)
                    {
                        var controllerType = _instance._pauseMenuController.GetType();
                        var gameObjectField = controllerType.GetField("gameObject", BindingFlags.Instance | BindingFlags.Public);
                        if (gameObjectField != null)
                        {
                            soundTarget = gameObjectField.GetValue(_instance._pauseMenuController) as GameObject;
                        }
                    }
                    // Try AudioListener as second fallback (guaranteed to have AkGameObj when paused)
                    if (soundTarget == null)
                    {
                        var listenerType = Type.GetType("UnityEngine.AudioListener, UnityEngine.AudioModule");
                        if (listenerType != null)
                        {
                            var listener = UnityEngine.Object.FindObjectOfType(listenerType);
                            if (listener != null)
                            {
                                soundTarget = ((Component)listener).gameObject;
                            }
                        }
                    }
                    // Final fallback to Camera.main
                    if (soundTarget == null && Camera.main != null)
                    {
                        soundTarget = Camera.main.gameObject;
                    }
                }
                
                if (soundTarget == null)
                {
                    Plugin.Log.LogWarning("[NSLTVR] No target object for sound playback");
                    return;
                }

                // Register emitter with Wwise if this is a new emitter or if previous emitter is stale
                if (soundTarget != _lastRegisteredEmitter || isStaleEmitter)
                {
                    try
                    {
                        if (_akRegisterGameObjMethod != null)
                        {
                            _akRegisterGameObjMethod.Invoke(null, new object[] { soundTarget });
                            _lastRegisteredEmitter = soundTarget;
                        }
                    }
                    catch (Exception regEx)
                    {
                        Plugin.Log.LogWarning("[NSLTVR] Failed to register emitter with Wwise: " + regEx.Message);
                    }
                }

                _akPostEventMethod.Invoke(null, new object[] { eventName, soundTarget });
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[NSLTVR] Error playing UI sound '" + eventName + "': " + ex.Message);
            }
        }

        // CRITICAL FIX: Saved NavBackAction GameObject from UIList so we can disable it while
        // the VR sub-panel is open, preventing native Back/Cancel from closing the entire pause book.
        private GameObject _savedNavBackActionGO;

        private void Awake()
        {
            if (_instance != null && _instance != this)
            {
                Destroy(gameObject);
                return;
            }
            _instance = this;
        }

        /// <summary>
        /// Injects the VR Options button into the pause menu by cloning Game Options,
        /// inserting it at the correct position in both the visual hierarchy and UIList.ListObjects.
        /// </summary>
        internal void InjectVRButton(object pauseMenuController)
        {
            if (pauseMenuController == null) return;

            // CRITICAL FIX: Reset stale state from previous pause sessions to prevent
            // _panelOpen from blocking VR Options on re-entry after direct unpause (R3 / menu destroy)
            _panelOpen = false;
            _vrSubmenuButtons.Clear();
            _originalPauseMenuButtons.Clear();

            // Pre-cache AkSoundEngine.PostEvent so first click in VR Options plays sound immediately
            EnsureAkSoundEngine();

            var controllerType = pauseMenuController.GetType();

            // Cache InControl action fields for back-button handling
            _pauseMenuController = pauseMenuController;
            _actionsField = controllerType.GetField("_actions", BindingFlags.Instance | BindingFlags.NonPublic);
            if (_actionsField != null)
            {
                var actionsType = _actionsField.FieldType;
                _backActionProp = actionsType.GetProperty("Back", BindingFlags.Instance | BindingFlags.Public);
                _closeActionProp = actionsType.GetProperty("Close", BindingFlags.Instance | BindingFlags.Public);
            }

            // Find the root menu options array using reflection
            FieldInfo rootMenuOptionsField = controllerType.GetField("_rootMenuOptions", BindingFlags.Instance | BindingFlags.NonPublic);
            if (rootMenuOptionsField == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Could not find _rootMenuOptions field");
                return;
            }

            Array rootMenuOptions = rootMenuOptionsField.GetValue(pauseMenuController) as Array;
            if (rootMenuOptions == null || rootMenuOptions.Length == 0)
            {
                Plugin.Log.LogWarning("VRPauseMenu: _rootMenuOptions is null or empty");
                return;
            }

            // Find the UIList field
            FieldInfo uiListField = controllerType.GetField("_myUIList", BindingFlags.Instance | BindingFlags.NonPublic);
            if (uiListField == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Could not find _myUIList field");
                return;
            }

            UIList uiList = uiListField.GetValue(pauseMenuController) as UIList;
            if (uiList == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: _myUIList is null");
                return;
            }

            // Find the list visual root
            FieldInfo listVisualRootField = controllerType.GetField("_myListVisualRoot", BindingFlags.Instance | BindingFlags.NonPublic);
            if (listVisualRootField == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Could not find _myListVisualRoot field");
                return;
            }

            GameObject listVisualRoot = listVisualRootField.GetValue(pauseMenuController) as GameObject;
            if (listVisualRoot == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: _myListVisualRoot is null");
                return;
            }

            // Find the Game Options button specifically (not World Select which may have conditional visibility)
            // RootMenuOption has: _menuButton (UIButton), _menuToShowGameObject, _menuItemUIList
            // We need to find which index corresponds to "Game Options" by checking button labels
            UIButton templateButton = null;
            int gameOptionsIndex = -1;
            var menuButtonProp = rootMenuOptions.GetValue(0).GetType().GetProperty("MenuButton", BindingFlags.Instance | BindingFlags.Public);

            for (int i = 0; i < rootMenuOptions.Length; i++)
            {
                var option = rootMenuOptions.GetValue(i);
                UIButton btn = menuButtonProp.GetValue(option, null) as UIButton;
                if (btn == null) continue;

                // Check the button label text to identify Game Options
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(btn) as TextMeshPro;
                    if (label != null && label.text != null)
                    {
                        string labelText = label.text.Trim();
                        // Match "Game Options" or localized variants containing "Options"
                        if (labelText.IndexOf("Game Option", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            labelText.IndexOf("Options", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            templateButton = btn;
                            gameOptionsIndex = i;
                            break;
                        }
                    }
                }
            }

            // Fallback: if we couldn't identify Game Options by label, try multiple strategies
            if (templateButton == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Could not find Game Options by label, trying fallback strategies");
                
                // Strategy 1: Try to find by checking button child labels with more flexible matching
                for (int i = 0; i < rootMenuOptions.Length; i++)
                {
                    var option = rootMenuOptions.GetValue(i);
                    UIButton btn = menuButtonProp.GetValue(option, null) as UIButton;
                    if (btn == null) continue;
                    
                    // Check all text components on the button
                    TextMeshPro[] tmpComponents = btn.GetComponentsInChildren<TextMeshPro>(true);
                    foreach (var tmp in tmpComponents)
                    {
                        if (tmp != null && tmp.text != null)
                        {
                            string trimmedText = tmp.text.Trim().ToLowerInvariant();
                            // Match "game options", "options", or "settings" (case-insensitive, trimmed)
                            if (trimmedText.Contains("game option") || trimmedText.Contains("options") || trimmedText.Contains("settings"))
                            {
                                templateButton = btn;
                                gameOptionsIndex = i;
                                break;
                            }
                        }
                    }
                    if (templateButton != null) break;
                }
                
                // Strategy 2: Use the third button (index 2) as Game Options, or last valid one
                if (templateButton == null)
                {
                    Plugin.Log.LogWarning("VRPauseMenu: Child label match failed, falling back to index-based selection (index 2)");
                    for (int i = 0; i < rootMenuOptions.Length; i++)
                    {
                        var option = rootMenuOptions.GetValue(i);
                        UIButton btn = menuButtonProp.GetValue(option, null) as UIButton;
                        if (btn != null && btn.gameObject.activeInHierarchy)
                        {
                            // Use the third button (index 2) as Game Options, or last valid one
                            if (i == Math.Min(2, rootMenuOptions.Length - 1))
                            {
                                templateButton = btn;
                                gameOptionsIndex = i;
                                break;
                            }
                        }
                    }
                }
            }

            if (templateButton == null)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Could not find any template button");
                return;
            }

            // Clone the Game Options button
            _vrOptionsButton = Instantiate(templateButton, listVisualRoot.transform);
            _vrOptionsButton.name = "VROptionsButton";

            // Cache the SFXOnClick field from the template button for Wwise click sound
            try
            {
                FieldInfo sfxField = typeof(UIButton).GetField("SFXOnClick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (sfxField != null)
                {
                    _clickSfxEvent = sfxField.GetValue(_vrOptionsButton) as string;
                }
                else
                {
                    Plugin.Log.LogWarning("[NSLTVR] Could not find SFXOnClick field on UIButton");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[NSLTVR] Error reading SFXOnClick: " + ex.Message);
            }

            // Ensure proper transform settings
            RectTransform btnRect = _vrOptionsButton.GetComponent<RectTransform>();
            if (btnRect != null)
            {
                btnRect.localScale = Vector3.one;
                btnRect.localRotation = Quaternion.identity;
            }
            _vrOptionsButton.gameObject.SetActive(true);

            // CRITICAL FIX: Clear the original button's click action/delegate so it doesn't open Game Options menu
            // We still want native click sound/animation, but not the original action
            Button unityBtn = _vrOptionsButton.GetComponent<Button>();
            if (unityBtn != null)
            {
                // Remove all existing onClick listeners (the original Game Options action)
                unityBtn.onClick.RemoveAllListeners();
                
                // Wire Unity Button.onClick as fallback for mouse/controller input
                unityBtn.onClick.AddListener(() => ToggleVRPanel());
            }

            // CRITICAL FIX: Clear any UIButton-specific click delegates/callbacks that might trigger pause menu actions
            // Check for common delegate fields on UIButton (Action, UnityEvent, OnClick delegates)
            var buttonType = typeof(UIButton);
            string[] potentialDelegateFields = new string[] { "onClick", "OnClick", "clickAction", "ClickAction", "_onClick", "_clickAction" };
            foreach (var fieldName in potentialDelegateFields)
            {
                FieldInfo field = buttonType.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null)
                {
                    field.SetValue(_vrOptionsButton, null);
                }
            }

            // Also check for any UnityEvent fields that might be wired to pause menu actions
            FieldInfo[] allFields = buttonType.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            foreach (var field in allFields)
            {
                if (typeof(UnityEngine.Events.UnityEvent).IsAssignableFrom(field.FieldType))
                {
                    var unityEvent = field.GetValue(_vrOptionsButton) as UnityEngine.Events.UnityEvent;
                    if (unityEvent != null)
                    {
                        unityEvent.RemoveAllListeners();
                    }
                }
            }

            // CRITICAL FIX: Destroy ALL I2.Loc localization components immediately after cloning
            // OnEnable() already fired during Instantiate, so we must Destroy (not just disable)
            var allComponents = _vrOptionsButton.GetComponentsInChildren<Component>(true);
            foreach (var comp in allComponents)
            {
                if (comp != null && comp.GetType().FullName != null && comp.GetType().FullName.StartsWith("I2.Loc"))
                {
                    Destroy(comp);
                }
            }

            // CRITICAL FIX: Remove any click-action components (UIOpenScreenOnClick, UIRResumeOnClick, etc.)
            // while keeping UIButton, VRButtonLabelKeeper, RectTransform, CanvasRenderer, TextMeshPro, Image intact
            // This allows UIButton.OnClick() to execute natively and play SFXOnClick audio on first click
            var clickActionComponents = _vrOptionsButton.GetComponents<MonoBehaviour>();
            foreach (var comp in clickActionComponents)
            {
                if (comp == null) continue;
                
                string typeName = comp.GetType().FullName ?? "";
                
                // Keep these components intact
                if (typeName.Contains("UIButton") ||
                    typeName.Contains("VRButtonLabelKeeper") ||
                    typeName.Contains("RectTransform") ||
                    typeName.Contains("CanvasRenderer") ||
                    typeName.Contains("TextMeshPro") ||
                    typeName.Contains("Image"))
                {
                    continue;
                }
                
                // Remove any click-action components (UIOpenScreenOnClick, UIRResumeOnClick, etc.)
                if (typeName.Contains("OnClick") || typeName.Contains("ClickAction") || typeName.Contains("ButtonAction"))
                {
                    Destroy(comp);
                }
            }

            // Update the button label and guard it in Update()
            FieldInfo buttonLabelField2 = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
            if (buttonLabelField2 != null)
            {
                TextMeshPro label = buttonLabelField2.GetValue(_vrOptionsButton) as TextMeshPro;
                if (label != null)
                {
                    label.text = "VR Options";
                    label.ForceMeshUpdate();
                }
            }
            
            // Also check for any Text components in children and update them
            var textComponents = _vrOptionsButton.GetComponentsInChildren<Text>(true);
            foreach (var txt in textComponents)
            {
                if (txt != null && txt.text.Contains("Game Option"))
                {
                    txt.text = "VR Options";
                }
            }
            
            var vrOptionsTmpComponents = _vrOptionsButton.GetComponentsInChildren<TextMeshPro>(true);
            foreach (var tmp in vrOptionsTmpComponents)
            {
                if (tmp != null && tmp.text.Contains("Game Option"))
                {
                    tmp.text = "VR Options";
                }
            }

            // Set sibling index right after Game Options in the visual hierarchy
            // The template button's transform tells us where to insert
            Transform templateTransform = templateButton.transform;
            int desiredSiblingIndex = templateTransform.GetSiblingIndex() + 1;
            _vrOptionsButton.transform.SetSiblingIndex(desiredSiblingIndex);

            // Insert into UIList.ListObjects at the matching index (after Game Options)
            // This ensures navigation order matches visual order
            List<GameObject> listObjects = uiList.ListObjects;
            int insertIndex = gameOptionsIndex + 1;
            if (insertIndex > listObjects.Count) insertIndex = listObjects.Count;
            listObjects.Insert(insertIndex, _vrOptionsButton.gameObject);

            // Call DoLayout() to reposition all buttons including the new one
            MethodInfo doLayoutMethod = typeof(UIList).GetMethod("DoLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (doLayoutMethod != null)
            {
                doLayoutMethod.Invoke(uiList, null);
            }

            // Also force layout rebuild for any Unity UI components
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(listVisualRoot.transform as RectTransform);

            // Attach VRButtonLabelKeeper to enforce "VR Options" label every frame via LateUpdate()
            // This overrides any localization or UIPauseMenuController resets that happen after our Start() Postfix
            VRButtonLabelKeeper labelKeeper = _vrOptionsButton.gameObject.AddComponent<VRButtonLabelKeeper>();

            // Attach VRPauseMenuLifecycleWatcher to reset state when pause menu is disabled/destroyed
            VRPauseMenuLifecycleWatcher lifecycleWatcher = _vrOptionsButton.gameObject.AddComponent<VRPauseMenuLifecycleWatcher>();
        }

        /// <summary>
        /// Toggles the VR Options panel visibility.
        /// </summary>
        internal void ToggleVRPanel()
        {
            if (_panelOpen)
            {
                CloseVRPanel();
            }
            else
            {
                OpenVRPanel();
            }
        }

        /// <summary>
        /// Opens the VR Options sub-menu by cloning native pause menu buttons inside _myUIList.
        /// </summary>
        internal void OpenVRPanel()
        {
            var pauseMenuController = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
            if (pauseMenuController == null)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: UIPauseMenuController not found, aborting");
                return;
            }

            // Task 3: Collect ALL TMP_Text headers matching "main menu" or "pause menu" (case-insensitive, trimmed)
            try
            {
                var transformProp2 = pauseMenuController.GetType().GetProperty("transform");
                var controllerTransform = transformProp2 != null ? transformProp2.GetValue(pauseMenuController, null) as Transform : null;
                if (controllerTransform != null)
                {
                    // CRITICAL FIX: Search under controllerTransform.root (matching diagnostic dump scope)
                    var root = controllerTransform.root;
                    
                    // Clear previous collection
                    _collectedHeaders.Clear();
                    
                    // Search for ALL TMP_Text components in the entire hierarchy under root
                    var allTMP = root.GetComponentsInChildren<TMPro.TMP_Text>(true);
                    
                    // Collect ALL headers matching "main menu" or "pause menu" (trimmed, case-insensitive)
                    foreach (var tmp in allTMP)
                    {
                        if (tmp != null && tmp.text != null && tmp.text.Length > 0)
                        {
                            string trimmedText = tmp.text.Trim();
                            string lowerText = trimmedText.ToLowerInvariant();
                            
                            // Match "main menu" or "pause menu" exactly (case-insensitive, trimmed)
                            if (lowerText == "main menu" || lowerText == "pause menu")
                            {
                                HeaderInfo header = new HeaderInfo();
                                header.tmpText = tmp;
                                header.originalText = tmp.text;
                                
                                // Cache ALL I2.Loc components on this header's GameObject
                                var components = tmp.gameObject.GetComponentsInChildren<Component>(true);
                                foreach (var comp in components)
                                {
                                    if (comp != null && comp.GetType().FullName != null && comp.GetType().FullName.StartsWith("I2.Loc"))
                                    {
                                        header.iLocComponents.Add(comp);
                                    }
                                }
                                
                                _collectedHeaders.Add(header);
                            }
                        }
                    }
                    

                    
                    // Cache PlayableDirector components for page flip animations
                    // Search under controllerTransform.root (same scope as diagnostic dump)
                    var directors = root.GetComponentsInChildren<UnityEngine.Playables.PlayableDirector>(true);
                    foreach (var dir in directors)
                    {
                        if (dir != null)
                        {
                            string dirName = dir.gameObject.name.ToLowerInvariant();
                            if (dirName.Contains("flutterpagestimeline") || dirName.Contains("flutterpagesforward"))
                            {
                                _flutterPagesForward = dir;
                            }
                            else if (dirName.Contains("flutterpagesbackwardstimeline") || dirName.Contains("flutterpagesbackward"))
                            {
                                _flutterPagesBackward = dir;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Error discovering title: " + ex.Message);
            }

            // Save original title text and override ALL collected headers with "VR Options"
            try
            {
                // Override all collected headers
                foreach (var header in _collectedHeaders)
                {
                    if (header.tmpText != null)
                    {
                        header.tmpText.text = "VR Options";
                        header.tmpText.ForceMeshUpdate();
                    }
                }
                
                // Disable ALL I2.Loc components on all collected headers to prevent localization overrides
                foreach (var header in _collectedHeaders)
                {
                    foreach (var comp in header.iLocComponents)
                    {
                        var behaviour = comp as Behaviour;
                        if (behaviour != null)
                        {
                            behaviour.enabled = false;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Error setting title: " + ex.Message);
            }

            // Play the forward page flip animation when opening VR Options
            try
            {
                if (_flutterPagesForward != null)
                {
                    // CRITICAL FIX: Set guard flag to prevent Timeline ActivationMixerPlayable.SettingActive
                    // from triggering OnDisable/OnDestroy that clears _panelOpen before B button can be processed.
                    _isTimelineFlipping = true;
                    _flutterPagesForward.Play();
                    // CRITICAL FIX: Keep _isTimelineFlipping active for the duration of the Timeline animation
                    // by starting a coroutine that clears the flag after the Timeline completes.
                    StartCoroutine(ClearTimelineFlipFlagAfterDelay(_flutterPagesForward));
                }
                else
                {
                    Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: FlutterPagesForward PlayableDirector not found");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Error playing forward timeline: " + ex.Message);
                _isTimelineFlipping = false;
            }

            // CRITICAL FIX: Schedule post-flip re-scan to collect headers that become visible after page flip animation
            // Search under controllerTransform.root AND UI/UIPawsMenu/Visual/Book (deduplicated)
            StartCoroutine(RescanHeadersAfterFlip(pauseMenuController));

            // Find the UIList field
            FieldInfo uiListField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myUIList", BindingFlags.Instance | BindingFlags.NonPublic);
            if (uiListField == null)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: Could not find _myUIList field");
                return;
            }

            UIList uiList = uiListField.GetValue(pauseMenuController) as UIList;
            if (uiList == null)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: _myUIList is null");
                return;
            }

            // Find the list visual root
            FieldInfo listVisualRootField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myListVisualRoot", BindingFlags.Instance | BindingFlags.NonPublic);
            if (listVisualRootField == null)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: Could not find _myListVisualRoot field");
                return;
            }

            GameObject listVisualRoot = listVisualRootField.GetValue(pauseMenuController) as GameObject;
            if (listVisualRoot == null)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: _myListVisualRoot is null");
                return;
            }

            // CRITICAL FIX: Use _vrOptionsButton.gameObject directly as template (guaranteed to exist since user just clicked it)
            if (_vrOptionsButton == null || !_vrOptionsButton.gameObject.activeInHierarchy)
            {
                Plugin.Log.LogError("[NSLTVR] OpenVRPanel: _vrOptionsButton is null or inactive, cannot use as template");
                return;
            }

            // CRITICAL FIX: Save and disable UIList's NavBackAction GameObject so native Back/Cancel
            // does not close the entire pause book while our VR sub-panel is open.
            try
            {
                FieldInfo navBackActionField = typeof(UIList).GetField("NavBackAction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (navBackActionField != null)
                {
                    _savedNavBackActionGO = navBackActionField.GetValue(uiList) as GameObject;
                    if (_savedNavBackActionGO != null)
                    {
                        _savedNavBackActionGO.SetActive(false);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Could not disable NavBackAction: " + ex.Message);
            }

            // Store original pause menu buttons so we can restore them later
            _originalPauseMenuButtons.Clear();
            List<GameObject> listObjects = uiList.ListObjects;
            
            // Deactivate all current root UIList items (including "VR Options") and save them
            foreach (GameObject go in listObjects)
            {
                UIButton btn = go.GetComponent<UIButton>();
                if (btn != null)
                {
                    _originalPauseMenuButtons.Add(btn);
                    
                    // CRITICAL FIX: Deselect/unhighlight the button before deactivating it
                    // Try common UIButton deselect methods to clear any lingering highlight
                    MethodInfo deselectMethod = typeof(UIButton).GetMethod("OnDeselect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (deselectMethod != null)
                    {
                        deselectMethod.Invoke(btn, null);
                    }
                    
                    // Also try setting Selected property to false if it exists
                    PropertyInfo selectedProp = typeof(UIButton).GetProperty("Selected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (selectedProp != null && selectedProp.CanWrite)
                    {
                        selectedProp.SetValue(btn, false, null);
                    }
                    
                    // Also try Unhighlight method
                    MethodInfo unhighlightMethod = typeof(UIButton).GetMethod("Unhighlight", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (unhighlightMethod != null)
                    {
                        unhighlightMethod.Invoke(btn, null);
                    }
                    
                    btn.gameObject.SetActive(false);
                }
            }
            
            // Clear UIList.ListObjects so only our 1 new button appears
            listObjects.Clear();

            // CRITICAL FIX: Copy _vrSubmenuButtons to a temporary array and clear the list BEFORE
            // destroying/deactivating those GameObjects. Never modify a List<> inside a foreach loop.
            var toDestroy = _vrSubmenuButtons.ToArray();
            _vrSubmenuButtons.Clear();
            foreach (UIButton btn in toDestroy)
            {
                if (btn != null) Destroy(btn.gameObject);
            }

            // Create World Scale button using helper method
            CreateVRSubmenuButton("VRWorldScaleButton", CycleWorldScale, FormatWorldScaleLabel(Plugin.WorldScale.Value),
                ref _worldScaleButton, ref _worldScaleLabel, listObjects, listVisualRoot.transform);
            UpdateWorldScaleLabel(); // Call UpdateWorldScaleLabel to ensure proper formatting

            // Create Camera Mode button using helper method
            CreateVRSubmenuButton("VRCameraModeButton", CycleCameraMode, FormatCameraModeLabel(Plugin.YawMode.Value),
                ref _cameraModeButton, ref _cameraModeLabel, listObjects, listVisualRoot.transform);

            // Create Snap Angle button using helper method
            CreateVRSubmenuButton("VRSnapAngleButton", CycleSnapAngle, FormatSnapAngleLabel(Plugin.SnapAngle.Value),
                ref _snapAngleButton, ref _snapAngleLabel, listObjects, listVisualRoot.transform);

            // Create Desktop View button using helper method
            CreateVRSubmenuButton("VRDesktopViewButton", CycleDesktopView, FormatDesktopViewLabel(Plugin.DesktopView.Value),
                ref _desktopViewButton, ref _desktopViewLabel, listObjects, listVisualRoot.transform);

            // Create Render Scale button using helper method
            CreateVRSubmenuButton("VRRenderScaleButton", CycleRenderScale, FormatRenderScaleLabel(Plugin.EyeResolutionScale.Value),
                ref _renderScaleButton, ref _renderScaleLabel, listObjects, listVisualRoot.transform);

            // Create Anti-Aliasing button using helper method
            CreateVRSubmenuButton("VRAntiAliasingButton", CycleAntiAliasing, FormatAntiAliasingLabel(Plugin.EyeAntiAliasing.Value),
                ref _antiAliasingButton, ref _antiAliasingLabel, listObjects, listVisualRoot.transform);

            // Create Transition Overlay button using helper method
            CreateVRSubmenuButton("VRTransitionOverlayButton", CycleTransitionOverlay, FormatTransitionOverlayLabel(Plugin.TransitionOverlay.Value),
                ref _transitionOverlayButton, ref _transitionOverlayLabel, listObjects, listVisualRoot.transform);

            // Call DoLayout() to reposition all buttons
            MethodInfo doLayoutMethod = typeof(UIList).GetMethod("DoLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (doLayoutMethod != null)
            {
                doLayoutMethod.Invoke(uiList, null);
            }

            // Force layout rebuild
            Canvas.ForceUpdateCanvases();
            LayoutRebuilder.ForceRebuildLayoutImmediate(listVisualRoot.transform as RectTransform);

            _panelOpen = true;

            Type uiListType = uiList.GetType();
            // CRITICAL FIX: Reset UIList's internal selection index to 0 so World Scale is highlighted first
            // Try multiple possible field names for the selection index (including base types)
            string[] selectedIndexFieldNames = new string[] { "SelectedIndex", "CurrentIndex", "_selectedIndex", "_currentIndex", "m_SelectedIndex", "selectedIndex", "currentIndex" };
            bool indexReset = false;
            
            foreach (string fieldName in selectedIndexFieldNames)
            {
                // Check fields on UIList and all base types
                FieldInfo selectedIndexField = uiListType.GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (selectedIndexField != null && selectedIndexField.FieldType == typeof(int))
                {
                    selectedIndexField.SetValue(uiList, 0);
                    indexReset = true;
                    break;
                }
                
                // Check properties on UIList and all base types
                PropertyInfo selectedIndexProp = uiListType.GetProperty(fieldName, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (selectedIndexProp != null && selectedIndexProp.PropertyType == typeof(int) && selectedIndexProp.CanWrite)
                {
                    selectedIndexProp.SetValue(uiList, 0, null);
                    indexReset = true;
                    break;
                }
            }
            
            // If no exact match, try any int field/property with "index", "select", "focus", or "current" in the name
            if (!indexReset)
            {
                FieldInfo[] allFields = uiListType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var field in allFields)
                {
                    string lowerName = field.Name.ToLowerInvariant();
                    if ((lowerName.Contains("index") || lowerName.Contains("select") || lowerName.Contains("focus") || lowerName.Contains("current")) &&
                        field.FieldType == typeof(int))
                    {
                        field.SetValue(uiList, 0);
                        indexReset = true;
                        break;
                    }
                }
                
                if (!indexReset)
                {
                    PropertyInfo[] allProps = uiListType.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    foreach (var prop in allProps)
                    {
                        string lowerName = prop.Name.ToLowerInvariant();
                        if ((lowerName.Contains("index") || lowerName.Contains("select") || lowerName.Contains("focus") || lowerName.Contains("current")) &&
                            prop.PropertyType == typeof(int) && prop.CanWrite)
                        {
                            prop.SetValue(uiList, 0, null);
                            indexReset = true;
                            break;
                        }
                    }
                }
            }
            
            // Try calling any Select/Highlight/Focus method with 0 or the first button
            if (!indexReset && _vrSubmenuButtons.Count > 0)
            {
                MethodInfo[] allMethods = uiListType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (var method in allMethods)
                {
                    string lowerName = method.Name.ToLowerInvariant();
                    if (lowerName.Contains("select") || lowerName.Contains("highlight") || lowerName.Contains("focus"))
                    {
                        ParameterInfo[] parameters = method.GetParameters();
                        try
                        {
                            if (parameters.Length == 0)
                            {
                                method.Invoke(uiList, null);
                                indexReset = true;
                                break;
                            }
                            else if (parameters.Length == 1)
                            {
                                Type paramType = parameters[0].ParameterType;
                                if (paramType == typeof(int))
                                {
                                    method.Invoke(uiList, new object[] { 0 });
                                    indexReset = true;
                                    break;
                                }
                                else if (paramType == typeof(UIButton) || paramType == typeof(GameObject) || paramType == typeof(MonoBehaviour))
                                {
                                    object arg = _vrSubmenuButtons[0] as MonoBehaviour;
                                    if (arg == null) arg = _vrSubmenuButtons[0].gameObject;
                                    method.Invoke(uiList, new object[] { arg });
                                    indexReset = true;
                                    break;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Error calling UIList." + method.Name + ": " + ex.Message);
                        }
                    }
                }
            }
            
            if (!indexReset)
            {
                Plugin.Log.LogWarning("[NSLTVR] OpenVRPanel: Could not find any selection index field/property/method on UIList");
            }

            // CRITICAL FIX: Select and highlight the World Scale button (index 0)
            if (_worldScaleButton != null && EventSystem.current != null)
            {
                // Set EventSystem focus to the World Scale button
                EventSystem.current.SetSelectedGameObject(_worldScaleButton.gameObject);
                
                // Also call UIButton's select/highlight method if available
                MethodInfo selectMethod = typeof(UIButton).GetMethod("OnSelect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (selectMethod != null)
                {
                    selectMethod.Invoke(_worldScaleButton, null);
                }
                
                // Also try setting Selected property to true
                PropertyInfo selectedProp = typeof(UIButton).GetProperty("Selected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (selectedProp != null && selectedProp.CanWrite)
                {
                    selectedProp.SetValue(_worldScaleButton, true, null);
                }
                
                // Also try SetHighlighted method if it exists
                MethodInfo setHighlightedMethod = typeof(UIButton).GetMethod("SetHighlighted", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (setHighlightedMethod != null)
                {
                    setHighlightedMethod.Invoke(_worldScaleButton, new object[] { true });
                }
            }
        }

        /// <summary>
        /// Shared helper to check if a text component matches header patterns and disable I2.Loc components.
        /// Returns true if the component was processed as a header.
        /// </summary>
        private bool ProcessHeaderComponent(Component textComponent, string text, string parentPath, HashSet<GameObject> seenHeaders)
        {
            if (textComponent == null || seenHeaders.Contains(textComponent.gameObject)) return false;

            string lowerText = text != null ? text.Trim().ToLowerInvariant() : "";

            // Check if it matches "main menu" or "pause menu" OR is in a Title/Header path
            bool isMatch = lowerText.Contains("main menu") || lowerText.Contains("pause menu") ||
                           parentPath.IndexOf("/Title", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           parentPath.IndexOf("/Header", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           parentPath.IndexOf("/SubTitle", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!isMatch) return false;

            seenHeaders.Add(textComponent.gameObject);

            // Disable I2.Loc components
            Component[] allComps = textComponent.GetComponents<Component>();
            foreach (Component comp in allComps)
            {
                if (comp == null) continue;
                string compName = comp.GetType().FullName;
                if (compName != null && (compName.Contains("I2.Loc") || compName.Contains("Localization")))
                {
                    Behaviour behaviour = comp as Behaviour;
                    if (behaviour != null)
                    {
                        behaviour.enabled = false;
                    }
                }
            }

            return true;
        }

        /// <summary>
        /// Coroutine that waits 2 frames after FlutterPagesForward.Play() then re-scans for headers
        /// under controllerTransform.root AND UI/UIPawsMenu/Visual/Book (deduplicated).
        /// Collects both TMP_Text and Text headers that match "main menu"/"pause menu" OR sit in visible/sub-menu Title/Header paths.
        /// Re-asserts "VR Options" and disables I2.Loc components on those headers.
        /// </summary>
        private System.Collections.IEnumerator RescanHeadersAfterFlip(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController pauseMenuController)
        {
            // Wait 2 frames for the page flip animation to complete
            yield return null;
            yield return null;

            // Build list of search roots: controllerTransform.root AND UI/UIPawsMenu/Visual/Book
            List<Transform> searchRoots = new List<Transform>();
            
            // Add controllerTransform.root
            if (_vrOptionsButton != null && _vrOptionsButton.transform.root != null)
            {
                searchRoots.Add(_vrOptionsButton.transform.root);
            }

            // Add UI/UIPawsMenu/Visual/Book (resolved from pauseMenuController.transform.root)
            Transform bookTransform = null;
            if (pauseMenuController != null && pauseMenuController.transform != null && pauseMenuController.transform.root != null)
            {
                bookTransform = pauseMenuController.transform.root.Find("UI/UIPawsMenu/Visual/Book");
            }
            
            // Fallback to GameObject.Find if root search fails
            if (bookTransform == null)
            {
                GameObject bookGO = GameObject.Find("UI/UIPawsMenu/Visual/Book");
                if (bookGO != null)
                {
                    bookTransform = bookGO.transform;
                }
            }
            
            if (bookTransform != null)
            {
                searchRoots.Add(bookTransform);
            }

            if (searchRoots.Count == 0)
            {
                yield break;
            }

            // Deduplicate headers by GameObject reference
            HashSet<GameObject> seenHeaders = new HashSet<GameObject>();
            int newHeadersFound = 0;

            foreach (Transform root in searchRoots)
            {
                // Search for TMP_Text components
                TMP_Text[] allTMP = root.GetComponentsInChildren<TMP_Text>(true);
                foreach (TMP_Text tmp in allTMP)
                {
                    if (tmp == null) continue;

                    string text = tmp.text != null ? tmp.text.Trim() : "";
                    string parentPath = GetParentPath(tmp.transform);

                    if (ProcessHeaderComponent(tmp, text, parentPath, seenHeaders))
                    {
                        // Check if already in _collectedHeaders
                        bool alreadyCollected = false;
                        foreach (var header in _collectedHeaders)
                        {
                            if (header.tmpText == tmp)
                            {
                                alreadyCollected = true;
                                break;
                            }
                        }

                        if (!alreadyCollected)
                        {
                            HeaderInfo newHeader = new HeaderInfo();
                            newHeader.tmpText = tmp;
                            newHeader.originalText = text;
                            newHeader.iLocComponents = new List<Component>();
                            
                            // Disable I2.Loc components and collect them
                            Component[] allComps = tmp.GetComponents<Component>();
                            foreach (Component comp in allComps)
                            {
                                if (comp == null) continue;
                                string compName = comp.GetType().FullName;
                                if (compName != null && (compName.Contains("I2.Loc") || compName.Contains("Localization")))
                                {
                                    Behaviour behaviour = comp as Behaviour;
                                    if (behaviour != null)
                                    {
                                        newHeader.iLocComponents.Add(comp);
                                    }
                                }
                            }
                            
                            _collectedHeaders.Add(newHeader);
                            newHeadersFound++;
                        }

                        // Re-assert "VR Options"
                        if (tmp.text != "VR Options")
                        {
                            tmp.text = "VR Options";
                            tmp.ForceMeshUpdate();
                        }
                    }
                }

                // Search for legacy Text components
                Text[] allText = root.GetComponentsInChildren<Text>(true);
                foreach (Text txt in allText)
                {
                    if (txt == null) continue;

                    string text = txt.text != null ? txt.text.Trim() : "";
                    string parentPath = GetParentPath(txt.transform);

                    if (ProcessHeaderComponent(txt, text, parentPath, seenHeaders))
                    {
                        // Re-assert "VR Options"
                        if (txt.text != "VR Options")
                        {
                            txt.text = "VR Options";
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Helper method to create a VR sub-menu button by cloning the VR Options button template.
        /// This deduplicates the common button creation pattern used for all 7 VR settings buttons.
        /// </summary>
        /// <param name="buttonName">The name to assign to the cloned button GameObject</param>
        /// <param name="onClickAction">The action to invoke when the button is clicked</param>
        /// <param name="labelText">The initial label text to display on the button</param>
        /// <param name="buttonFieldRef">Reference to the UIButton field to store the created button</param>
        /// <param name="labelFieldRef">Reference to the TextMeshPro field to store the button's label</param>
        /// <param name="listObjects">The UIList.ListObjects collection to add the button to</param>
        /// <param name="listVisualRoot">The parent transform for the cloned button</param>
        /// <returns>The created UIButton instance</returns>
        private UIButton CreateVRSubmenuButton(string buttonName, Action onClickAction, string labelText,
            ref UIButton buttonFieldRef, ref TextMeshPro labelFieldRef, List<GameObject> listObjects, Transform listVisualRoot)
        {
            // Clone the VR Options button as template
            UIButton btn = Instantiate(_vrOptionsButton, listVisualRoot);
            btn.name = buttonName;
            btn.gameObject.SetActive(true);
            
            // Clear I2.Loc components to prevent localization overrides
            var allComponents = btn.GetComponentsInChildren<Component>(true);
            foreach (var comp in allComponents)
            {
                if (comp != null && comp.GetType().FullName != null && comp.GetType().FullName.StartsWith("I2.Loc"))
                {
                    Destroy(comp);
                }
            }
            
            // Remove existing VRButtonLabelKeeper components to prevent label overwriting
            var labelKeepers = btn.GetComponents<VRButtonLabelKeeper>();
            foreach (var keeper in labelKeepers)
            {
                Destroy(keeper);
            }
            
            // Set up onClick listener
            Button unityBtn = btn.GetComponent<Button>();
            if (unityBtn != null)
            {
                unityBtn.onClick.RemoveAllListeners();
                unityBtn.onClick.AddListener(() => onClickAction());
            }

            // Update label using reflection
            FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
            if (buttonLabelField != null)
            {
                labelFieldRef = buttonLabelField.GetValue(btn) as TextMeshPro;
                if (labelFieldRef != null)
                {
                    labelFieldRef.text = labelText;
                    labelFieldRef.ForceMeshUpdate();
                }
            }

            // Add VRButtonLabelKeeper with custom target label
            VRButtonLabelKeeper newKeeper = btn.gameObject.AddComponent<VRButtonLabelKeeper>();
            newKeeper.TargetLabel = labelText;

            // Insert into UIList and track the button
            listObjects.Add(btn.gameObject);
            _vrSubmenuButtons.Add(btn);
            buttonFieldRef = btn;

            return btn;
        }

        /// <summary>
        /// Closes the VR Options sub-menu and restores original pause menu buttons.
        /// </summary>
        internal void CloseVRPanel()
        {
            if (!_panelOpen) return;

            // CRITICAL FIX: Set guard flag so VRPauseMenuLifecycleWatcher.OnDisable does NOT clear
            // _originalPauseMenuButtons while we are actively restoring them.
            _isClosingPanel = true;

            // Restore pause menu title to original text
            RestorePauseMenuTitle();

            // Play the backward page flip animation when closing VR Options
            try
            {
                if (_flutterPagesBackward != null)
                {
                    // CRITICAL FIX: Set guard flag to prevent Timeline ActivationMixerPlayable.SettingActive
                    // from triggering OnDisable/OnDestroy that clears _panelOpen before B button can be processed.
                    _isTimelineFlipping = true;
                    _flutterPagesBackward.Play();
                    // CRITICAL FIX: Keep _isTimelineFlipping active for the duration of the Timeline animation
                    // by starting a coroutine that clears the flag after the Timeline completes.
                    StartCoroutine(ClearTimelineFlipFlagAfterDelay(_flutterPagesBackward));
                }
                else
                {
                    Plugin.Log.LogWarning("[NSLTVR] CloseVRPanel: FlutterPagesBackward PlayableDirector not found");
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] CloseVRPanel: Error playing backward timeline: " + ex.Message);
                _isTimelineFlipping = false;
            }

            try
            {
                // Cache the back button's SFXOnClick event for Wwise click sound when closing
                if (_backSfxEvent == null)
                {
                    var pauseMenuControllerForBack = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
                    if (pauseMenuControllerForBack != null)
                    {
                        FieldInfo uiListField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myUIList", BindingFlags.Instance | BindingFlags.NonPublic);
                        if (uiListField != null)
                        {
                            UIList uiList = uiListField.GetValue(pauseMenuControllerForBack) as UIList;
                            if (uiList != null)
                            {
                                // Try to find NavBackAction button and cache its SFXOnClick
                                PropertyInfo navBackProp = typeof(UIList).GetProperty("NavBackAction", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (navBackProp != null)
                                {
                                    UIButton backButton = navBackProp.GetValue(uiList, null) as UIButton;
                                    if (backButton != null)
                                    {
                                        FieldInfo sfxField = typeof(UIButton).GetField("SFXOnClick", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                        if (sfxField != null)
                                        {
                                            _backSfxEvent = sfxField.GetValue(backButton) as string;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                // Play the back button click sound when closing VR Options sub-menu
                PlayUISound(_backSfxEvent ?? _clickSfxEvent, null);

                // Save config changes
                Plugin.Instance.Config.Save();

                var pauseMenuController = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
                if (pauseMenuController != null)
                {
                    // Find the UIList field
                    FieldInfo uiListField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myUIList", BindingFlags.Instance | BindingFlags.NonPublic);
                    if (uiListField != null)
                    {
                        UIList uiList = uiListField.GetValue(pauseMenuController) as UIList;
                        if (uiList != null)
                        {
                            // CRITICAL FIX: Copy _vrSubmenuButtons to a temporary array and clear the list BEFORE
                            // destroying/deactivating those GameObjects. Never modify a List<> inside a foreach loop.
                            var toDestroy = _vrSubmenuButtons.ToArray();
                            _vrSubmenuButtons.Clear();
                            foreach (UIButton btn in toDestroy)
                            {
                                if (btn != null)
                                {
                                    btn.gameObject.SetActive(false);
                                    Destroy(btn.gameObject);
                                }
                            }

                            // CRITICAL FIX: Copy _originalPauseMenuButtons to a temporary list so we never
                            // modify the source list while iterating. Then rebuild uiList.ListObjects.
                            var buttonsToRestore = new List<UIButton>(_originalPauseMenuButtons);
                            List<GameObject> listObjects = uiList.ListObjects;
                            listObjects.Clear();
                            
                            foreach (UIButton btn in buttonsToRestore)
                            {
                                if (btn != null)
                                {
                                    btn.gameObject.SetActive(true);
                                    listObjects.Add(btn.gameObject);
                                }
                            }

                            // Call DoLayout() to reposition all buttons
                            MethodInfo doLayoutMethod = typeof(UIList).GetMethod("DoLayout", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                            if (doLayoutMethod != null)
                            {
                                doLayoutMethod.Invoke(uiList, null);
                            }

                            // CRITICAL FIX: Reset UIList selection index to VR Options button and highlight it.
                            // Find the actual index of _vrOptionsButton in the restored list to handle shifted indices.
                            try
                            {
                                int vrOptionsIndex = -1;
                                if (_vrOptionsButton != null)
                                {
                                    List<GameObject> restoredList = uiList.ListObjects;
                                    for (int i = 0; i < restoredList.Count; i++)
                                    {
                                        if (restoredList[i] == _vrOptionsButton.gameObject)
                                        {
                                            vrOptionsIndex = i;
                                            break;
                                        }
                                    }
                                }
                                
                                // Fallback to index 2 if not found (original position)
                                if (vrOptionsIndex < 0) vrOptionsIndex = 2;

                                // Use shared helper for consistent field/property access
                                SetUIListSelectionIndexShared(uiList, vrOptionsIndex);

                                MethodInfo setSelectionMethod = typeof(UIList).GetMethod("SetSelection", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (setSelectionMethod != null)
                                {
                                    ParameterInfo[] sp = setSelectionMethod.GetParameters();
                                    if (sp.Length == 1 && sp[0].ParameterType == typeof(int))
                                    {
                                        setSelectionMethod.Invoke(uiList, new object[] { vrOptionsIndex });
                                    }
                                }

                                MethodInfo refreshHighlightMethod = typeof(UIList).GetMethod("RefreshHighlight", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                                if (refreshHighlightMethod != null)
                                {
                                    refreshHighlightMethod.Invoke(uiList, null);
                                }
                            }
                            catch (Exception ex)
                            {
                                Plugin.Log.LogWarning("[NSLTVR] CloseVRPanel: Error setting selection/highlight: " + ex.Message);
                            }

                            // CRITICAL FIX: Do NOT re-enable NavBackAction here - let DecrementSuppressBackFrames handle it
                            // after _suppressBackFrames expires and B button is released.
                            // This prevents the pause book from closing immediately when pressing B in VR Options.

                            // Force layout rebuild
                            FieldInfo listVisualRootField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myListVisualRoot", BindingFlags.Instance | BindingFlags.NonPublic);
                            if (listVisualRootField != null)
                            {
                                GameObject listVisualRoot = listVisualRootField.GetValue(pauseMenuController) as GameObject;
                                if (listVisualRoot != null)
                                {
                                    Canvas.ForceUpdateCanvases();
                                    LayoutRebuilder.ForceRebuildLayoutImmediate(listVisualRoot.transform as RectTransform);
                                }
                            }
                        }
                    }
                }

                _panelOpen = false;

                // CRITICAL FIX: Set suppress back frames to prevent native B/Back handler from also triggering resume/close
                // Increased to 12 frames to ensure B button release is detected before allowing native close/resume
                _suppressBackFrames = 12;

                // Return focus to VR Options button and re-select it in the UIList
                if (_vrOptionsButton != null && EventSystem.current != null)
                {
                    EventSystem.current.SetSelectedGameObject(_vrOptionsButton.gameObject);
                    
                    // Also call UIButton's select/highlight method if available
                    MethodInfo selectMethod = typeof(UIButton).GetMethod("OnSelect", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (selectMethod != null)
                    {
                        selectMethod.Invoke(_vrOptionsButton, null);
                    }
                    
                    // Also try setting Selected property to true
                    PropertyInfo selectedProp = typeof(UIButton).GetProperty("Selected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (selectedProp != null && selectedProp.CanWrite)
                    {
                        selectedProp.SetValue(_vrOptionsButton, true, null);
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogError("[NSLTVR] CloseVRPanel failed: " + ex);
                // Ensure state is reset even on failure
                _panelOpen = false;
                _suppressBackFrames = 6;
            }
            finally
            {
                // CRITICAL FIX: Always clear the guard flag so future OnDisable calls can clean up normally.
                _isClosingPanel = false;
            }
        }

        /// <summary>
        /// Restores all collected pause menu headers to their original text and re-enables I2.Loc if it was disabled.
        /// </summary>
        internal void RestorePauseMenuTitle()
        {
            try
            {
                // Restore ALL collected headers
                foreach (var header in _collectedHeaders)
                {
                    if (header.tmpText != null && header.originalText != null)
                    {
                        header.tmpText.text = header.originalText;
                        header.tmpText.ForceMeshUpdate();
                    }
                    
                    // Re-enable ALL I2.Loc components on this header
                    foreach (var comp in header.iLocComponents)
                    {
                        var behaviour = comp as Behaviour;
                        if (behaviour != null)
                        {
                            behaviour.enabled = true;
                        }
                    }
                }
                
                // Clear cached references
                _collectedHeaders.Clear();
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] RestorePauseMenuTitle: Error restoring title: " + ex.Message);
            }
        }

        /// <summary>
        /// Decrements the suppress back frames counter. Called from Update().
        /// </summary>
        internal void DecrementSuppressBackFrames()
        {
            if (_suppressBackFrames > 0)
            {
                _suppressBackFrames--;
            }
            
            // CRITICAL FIX: Only re-enable NavBackAction when suppress frames expired AND B button is not held down.
            // This prevents the pause book from closing immediately after pressing B in VR Options.
            if (!_panelOpen && _suppressBackFrames <= 0)
            {
                bool bButtonHeld = VRControllers.Right.B;
                if (!bButtonHeld && _savedNavBackActionGO != null)
                {
                    _savedNavBackActionGO.SetActive(true);
                    _savedNavBackActionGO = null;
                }
            }
        }

        /// <summary>
        /// Cycles the World Scale value forward through presets and updates the label.
        /// </summary>
        internal void CycleWorldScale()
        {
            // Find current preset index or default to nearest
            float current = Plugin.WorldScale.Value;
            int closestIndex = 0;
            float minDiff = float.MaxValue;
            for (int i = 0; i < worldScalePresets.Length; i++)
            {
                float diff = Mathf.Abs(worldScalePresets[i] - current);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    closestIndex = i;
                }
            }
            
            // Move to next preset (wrap around)
            _currentWorldScalePresetIndex = (closestIndex + 1) % worldScalePresets.Length;
            float newValue = worldScalePresets[_currentWorldScalePresetIndex];
            
            Plugin.WorldScale.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatWorldScaleLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_worldScaleButton != null)
            {
                var keeper = _worldScaleButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_worldScaleButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _worldScaleButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("World Scale"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("World Scale", newValue);
        }

        /// <summary>
        /// Cycles the Camera Mode value forward through presets and updates the label.
        /// </summary>
        internal void CycleCameraMode()
        {
            // Find current preset index or default to nearest
            YawFollowMode current = Plugin.YawMode.Value;
            int closestIndex = 0;
            for (int i = 0; i < cameraModePresets.Length; i++)
            {
                if (cameraModePresets[i] == current)
                {
                    closestIndex = i;
                    break;
                }
            }
            
            // Move to next preset (wrap around)
            _currentCameraModePresetIndex = (closestIndex + 1) % cameraModePresets.Length;
            YawFollowMode newValue = cameraModePresets[_currentCameraModePresetIndex];
            
            Plugin.YawMode.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatCameraModeLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_cameraModeButton != null)
            {
                var keeper = _cameraModeButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_cameraModeButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _cameraModeButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Camera Mode"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Camera Mode", newValue.ToString());
        }

        /// <summary>
        /// Cycles the Snap Angle value forward through presets and updates the label.
        /// </summary>
        internal void CycleSnapAngle()
        {
            // Find current preset index or default to nearest
            float current = Plugin.SnapAngle.Value;
            int closestIndex = 0;
            float minDiff = float.MaxValue;
            for (int i = 0; i < snapAnglePresets.Length; i++)
            {
                float diff = Mathf.Abs(snapAnglePresets[i] - current);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    closestIndex = i;
                }
            }
            
            // Move to next preset (wrap around)
            _currentSnapAnglePresetIndex = (closestIndex + 1) % snapAnglePresets.Length;
            float newValue = snapAnglePresets[_currentSnapAnglePresetIndex];
            
            Plugin.SnapAngle.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatSnapAngleLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_snapAngleButton != null)
            {
                var keeper = _snapAngleButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_snapAngleButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _snapAngleButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Snap Angle"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Snap Angle", newValue.ToString());
        }

        /// <summary>
        /// Cycles the Desktop View value forward through presets and updates the label.
        /// </summary>
        internal void CycleDesktopView()
        {
            // Find current preset index or default to nearest
            DesktopViewMode current = Plugin.DesktopView.Value;
            int closestIndex = 0;
            for (int i = 0; i < desktopViewPresets.Length; i++)
            {
                if (desktopViewPresets[i] == current)
                {
                    closestIndex = i;
                    break;
                }
            }
            
            // Move to next preset (wrap around)
            _currentDesktopViewPresetIndex = (closestIndex + 1) % desktopViewPresets.Length;
            DesktopViewMode newValue = desktopViewPresets[_currentDesktopViewPresetIndex];
            
            Plugin.DesktopView.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatDesktopViewLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_desktopViewButton != null)
            {
                var keeper = _desktopViewButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_desktopViewButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _desktopViewButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Desktop View"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Desktop View", newValue.ToString());
        }

        /// <summary>
        /// Cycles the Render Scale value forward through presets and updates the label.
        /// </summary>
        internal void CycleRenderScale()
        {
            // Find current preset index or default to nearest
            float current = Plugin.EyeResolutionScale.Value;
            int closestIndex = 0;
            float minDiff = float.MaxValue;
            for (int i = 0; i < renderScalePresets.Length; i++)
            {
                float diff = Mathf.Abs(renderScalePresets[i] - current);
                if (diff < minDiff)
                {
                    minDiff = diff;
                    closestIndex = i;
                }
            }
            
            // Move to next preset (wrap around)
            _currentRenderScalePresetIndex = (closestIndex + 1) % renderScalePresets.Length;
            float newValue = renderScalePresets[_currentRenderScalePresetIndex];
            
            Plugin.EyeResolutionScale.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatRenderScaleLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_renderScaleButton != null)
            {
                var keeper = _renderScaleButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_renderScaleButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _renderScaleButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Render Scale"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Render Scale", newValue.ToString());
        }

        /// <summary>
        /// Cycles the Anti-Aliasing value forward through presets and updates the label.
        /// </summary>
        internal void CycleAntiAliasing()
        {
            // Find current preset index or default to nearest (case-insensitive match)
            string current = Plugin.EyeAntiAliasing.Value;
            int closestIndex = 2; // Default to FXAA3Console if unrecognized
            for (int i = 0; i < antiAliasingPresets.Length; i++)
            {
                if (string.Equals(antiAliasingPresets[i], current, StringComparison.OrdinalIgnoreCase))
                {
                    closestIndex = i;
                    break;
                }
            }
            
            // Move to next preset (wrap around)
            _currentAntiAliasingPresetIndex = (closestIndex + 1) % antiAliasingPresets.Length;
            string newValue = antiAliasingPresets[_currentAntiAliasingPresetIndex];
            
            Plugin.EyeAntiAliasing.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatAntiAliasingLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_antiAliasingButton != null)
            {
                var keeper = _antiAliasingButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_antiAliasingButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _antiAliasingButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Anti-Aliasing"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Anti-Aliasing", newValue);
        }

        /// <summary>
        /// Cycles the Transition Overlay value forward through presets and updates the label.
        /// </summary>
        internal void CycleTransitionOverlay()
        {
            // Find current preset index or default to nearest
            TransitionOverlayMode current = Plugin.TransitionOverlay.Value;
            int closestIndex = 0;
            for (int i = 0; i < transitionOverlayPresets.Length; i++)
            {
                if (transitionOverlayPresets[i] == current)
                {
                    closestIndex = i;
                    break;
                }
            }
            
            // Move to next preset (wrap around)
            _currentTransitionOverlayPresetIndex = (closestIndex + 1) % transitionOverlayPresets.Length;
            TransitionOverlayMode newValue = transitionOverlayPresets[_currentTransitionOverlayPresetIndex];
            
            Plugin.TransitionOverlay.Value = newValue;
            
            // Update the label immediately - both VRButtonLabelKeeper and TextMeshPro
            string newLabel = FormatTransitionOverlayLabel(newValue);
            
            // Update VRButtonLabelKeeper target
            if (_transitionOverlayButton != null)
            {
                var keeper = _transitionOverlayButton.GetComponent<VRButtonLabelKeeper>();
                if (keeper != null)
                {
                    keeper.TargetLabel = newLabel;
                }
                
                // Also update the TextMeshPro component directly for immediate visual feedback
                FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
                if (buttonLabelField != null)
                {
                    TextMeshPro label = buttonLabelField.GetValue(_transitionOverlayButton) as TextMeshPro;
                    if (label != null)
                    {
                        label.text = newLabel;
                        label.ForceMeshUpdate();
                    }
                }
                
                // Also check for any Text components in children
                var textComponents = _transitionOverlayButton.GetComponentsInChildren<Text>(true);
                foreach (var txt in textComponents)
                {
                    if (txt != null && txt.text.Contains("Transition Overlay"))
                    {
                        txt.text = newLabel;
                    }
                }
            }
            
            OnVRSettingChanged("Transition Overlay", newValue.ToString());
        }

        /// <summary>
        /// Formats the World Scale value.
        /// Example: "World Scale: 1", "World Scale: 1/3", "World Scale: 1/12"
        /// </summary>
        private string FormatWorldScaleLabel(float scale)
        {
            // If scale is 1, show as "1"
            if (scale == 1f)
            {
                return "World Scale: 1";
            }
            
            // For values > 1, show as fraction (1/Nx where N is the scale value)
            int denominator = Mathf.RoundToInt(scale);
            return "World Scale: 1/" + denominator;
        }

        /// <summary>
        /// Formats the Camera Mode label for display on the button.
        /// </summary>
        private string FormatCameraModeLabel(YawFollowMode mode)
        {
            switch (mode)
            {
                case YawFollowMode.Snap:
                    return "Camera Mode: Snap";
                case YawFollowMode.Smooth:
                    return "Camera Mode: Smooth";
                case YawFollowMode.Fixed:
                    return "Camera Mode: Fixed";
                default:
                    return "Camera Mode: Snap";
            }
        }

        /// <summary>
        /// Formats the Snap Angle label for display on the button.
        /// </summary>
        private string FormatSnapAngleLabel(float angle)
        {
            return string.Format("Snap Angle: {0}°", Mathf.RoundToInt(angle));
        }

        /// <summary>
        /// Formats the Desktop View label for display on the button.
        /// </summary>
        private string FormatDesktopViewLabel(DesktopViewMode mode)
        {
            switch (mode)
            {
                case DesktopViewMode.Mirror:
                    return "Desktop View: Mirror";
                case DesktopViewMode.Spectator:
                    return "Desktop View: Spectator";
                default:
                    return "Desktop View: Mirror";
            }
        }

        /// <summary>
        /// Formats the Render Scale label for display on the button.
        /// Example: "Render Scale: < 1x >", "Render Scale: < 1.2x >"
        /// </summary>
        private string FormatRenderScaleLabel(float scale)
        {
            return "Render Scale: " + scale.ToString("0.##") + "x";
        }

        /// <summary>
        /// Formats the Anti-Aliasing label for display on the button.
        /// Example: "Anti-Aliasing: FXAA3Console"
        /// </summary>
        private string FormatAntiAliasingLabel(string mode)
        {
            return "Anti-Aliasing: " + mode;
        }

        /// <summary>
        /// Formats the Transition Overlay label for display on the button.
        /// Example: "Transition Overlay: None", "Transition Overlay: Transparent", "Transition Overlay: Opaque"
        /// </summary>
        private string FormatTransitionOverlayLabel(TransitionOverlayMode mode)
        {
            switch (mode)
            {
                case TransitionOverlayMode.None:
                    return "Transition Overlay: None";
                case TransitionOverlayMode.Transparent:
                    return "Transition Overlay: Transparent";
                case TransitionOverlayMode.Opaque:
                    return "Transition Overlay: Opaque";
                default:
                    return "Transition Overlay: None";
            }
        }

        /// <summary>
        /// Updates the World Scale button label with current value and visual bar.
        /// </summary>
        private void UpdateWorldScaleLabel()
        {
            if (_worldScaleLabel != null)
            {
                _worldScaleLabel.text = FormatWorldScaleLabel(Plugin.WorldScale.Value);
                _worldScaleLabel.ForceMeshUpdate();
                
                // Also update the VRButtonLabelKeeper's target label
                if (_worldScaleButton != null)
                {
                    var keeper = _worldScaleButton.GetComponent<VRButtonLabelKeeper>();
                    if (keeper != null)
                    {
                        keeper.TargetLabel = FormatWorldScaleLabel(Plugin.WorldScale.Value);
                    }
                }
            }
        }

        /// <summary>
        /// Handles controller input for VR Options sub-menu (B button, stick left/right, A button).
        /// Called from Update() postfix on UIPauseMenuController.
        /// </summary>
        internal void HandleVRSubmenuInput()
        {
            if (!_panelOpen) return;

            // Check for B button press (right controller) - close sub-menu
            bool bPressed = VRControllers.Right.B;
            
            if (bPressed && !_lastBPressed)
            {
                _lastBPressed = bPressed; // Set before returning to prevent double-processing
                CloseVRPanel();
                return;
            }
            _lastBPressed = bPressed;

            // Check for A button press - cycle the selected VR sub-menu button
            bool aPressed = VRControllers.Right.A;
            if (aPressed && !_lastAPressed)
            {
                // Determine which button is currently selected in UIList
                int selectedIndex = GetUIListSelectedIndex();
                
                // Handle A-button activation for each VR sub-menu button
                switch (selectedIndex)
                {
                    case 0: // World Scale
                        if (_worldScaleButton != null)
                        {
                            CycleWorldScale();
                            PlayButtonClickSound(_worldScaleButton);
                        }
                        break;
                    case 1: // Camera Mode
                        if (_cameraModeButton != null)
                        {
                            CycleCameraMode();
                            PlayButtonClickSound(_cameraModeButton);
                        }
                        break;
                    case 2: // Snap Angle
                        if (_snapAngleButton != null)
                        {
                            CycleSnapAngle();
                            PlayButtonClickSound(_snapAngleButton);
                        }
                        break;
                    case 3: // Desktop View
                        if (_desktopViewButton != null)
                        {
                            CycleDesktopView();
                            PlayButtonClickSound(_desktopViewButton);
                        }
                        break;
                    case 4: // Render Scale
                        if (_renderScaleButton != null)
                        {
                            CycleRenderScale();
                            PlayButtonClickSound(_renderScaleButton);
                        }
                        break;
                    case 5: // Anti-Aliasing
                        if (_antiAliasingButton != null)
                        {
                            CycleAntiAliasing();
                            PlayButtonClickSound(_antiAliasingButton);
                        }
                        break;
                    case 6: // Transition Overlay
                        if (_transitionOverlayButton != null)
                        {
                            CycleTransitionOverlay();
                            PlayButtonClickSound(_transitionOverlayButton);
                        }
                        break;
                }
            }
            _lastAPressed = aPressed;

            // Right stick Left/Right is intentionally disabled in the sub-menu.
            // Use A button to cycle World Scale presets instead.
        }

        /// <summary>
        /// Gets the currently selected index in UIList via reflection.
        /// </summary>
        private int GetUIListSelectedIndex()
        {
            var pauseMenuController = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
            if (pauseMenuController == null) return -1;

            FieldInfo uiListField = typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController).GetField("_myUIList", BindingFlags.Instance | BindingFlags.NonPublic);
            if (uiListField == null) return -1;

            UIList uiList = uiListField.GetValue(pauseMenuController) as UIList;
            if (uiList == null) return -1;

            // Use shared helper for consistent field/property access
            return GetUIListSelectionIndexShared(uiList);
        }

        /// <summary>
        /// Shared helper to set UIList selection index, trying both field and property access for compatibility.
        /// </summary>
        private void SetUIListSelectionIndexShared(UIList uiList, int index)
        {
            if (uiList == null) return;

            // Try SelectedIndex field first
            FieldInfo selectedIndexField = typeof(UIList).GetField("SelectedIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (selectedIndexField != null && selectedIndexField.FieldType == typeof(int))
            {
                selectedIndexField.SetValue(uiList, index);
                return;
            }

            // Try CurrentIndex field
            FieldInfo currentIndexField = typeof(UIList).GetField("CurrentIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (currentIndexField != null && currentIndexField.FieldType == typeof(int))
            {
                currentIndexField.SetValue(uiList, index);
                return;
            }

            // Try SelectionIndex property
            PropertyInfo selectionIndexProp = typeof(UIList).GetProperty("SelectionIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (selectionIndexProp != null && selectionIndexProp.CanWrite)
            {
                selectionIndexProp.SetValue(uiList, index, null);
                return;
            }
        }

        /// <summary>
        /// Shared helper to get UIList selection index, trying both field and property access for compatibility.
        /// </summary>
        private int GetUIListSelectionIndexShared(UIList uiList)
        {
            if (uiList == null) return -1;

            // Try SelectedIndex field first
            FieldInfo selectedIndexField = typeof(UIList).GetField("SelectedIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (selectedIndexField != null)
            {
                object value = selectedIndexField.GetValue(uiList);
                if (value is int) return (int)value;
            }

            // Try CurrentIndex field
            FieldInfo currentIndexField = typeof(UIList).GetField("CurrentIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (currentIndexField != null)
            {
                object value = currentIndexField.GetValue(uiList);
                if (value is int) return (int)value;
            }

            // Try SelectionIndex property
            PropertyInfo selectionIndexProp = typeof(UIList).GetProperty("SelectionIndex", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (selectionIndexProp != null && selectionIndexProp.CanRead)
            {
                object value = selectionIndexProp.GetValue(uiList, null);
                if (value is int) return (int)value;
            }

            return -1;
        }

        /// <summary>
        /// Plays the native button click sound for a UIButton.
        /// </summary>
        private void PlayButtonClickSound(UIButton button)
        {
            if (button == null) return;

            MethodInfo playSoundMethod = typeof(UIButton).GetMethod("PlayClickSound", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            if (playSoundMethod != null)
            {
                playSoundMethod.Invoke(button, null);
            }
        }

        /// <summary>
        /// Handle VR setting changes that require immediate updates.
        /// </summary>
        private void OnVRSettingChanged(string settingName, object newValue)
        {
        }

        /// <summary>
        /// Guards the VR Options button label to prevent it from being reset to "Game Options".
        /// Called every frame from UIPauseMenuController.Update() postfix.
        /// </summary>
        internal void GuardVRButtonLabel()
        {
            if (_vrOptionsButton == null) return;

            // Check the main button label - unconditionally enforce "VR Options"
            FieldInfo buttonLabelField = typeof(UIButton).GetField("_buttonLabel", BindingFlags.Instance | BindingFlags.NonPublic);
            if (buttonLabelField != null)
            {
                TextMeshPro label = buttonLabelField.GetValue(_vrOptionsButton) as TextMeshPro;
                if (label != null && label.text != "VR Options")
                {
                    label.text = "VR Options";
                    label.ForceMeshUpdate();
                }
            }

            // Also check for any Text components that might have been reset - unconditionally enforce
            var textComponents = _vrOptionsButton.GetComponentsInChildren<Text>(true);
            foreach (var txt in textComponents)
            {
                if (txt != null && txt.text != "VR Options")
                {
                    txt.text = "VR Options";
                }
            }

            var tmpComponents = _vrOptionsButton.GetComponentsInChildren<TextMeshPro>(true);
            foreach (var tmp in tmpComponents)
            {
                if (tmp != null && tmp.text != "VR Options")
                {
                    tmp.text = "VR Options";
                }
            }
        }

        /// <summary>
        /// LateUpdate guard that re-asserts "VR Options" on all collected headers and disables I2.Loc components
        /// while the VR panel is open. This prevents the game's localization system or UIPauseMenuController
        /// from resetting the headers back to "Main Menu" after the page flip animation completes.
        /// </summary>
        private void LateUpdate()
        {
            if (!_panelOpen || _isClosingPanel) return;

            // Guard ALL collected headers
            foreach (var header in _collectedHeaders)
            {
                if (header.tmpText != null)
                {
                    // Re-assert "VR Options" if overwritten
                    if (header.tmpText.text != "VR Options")
                    {
                        string oldText = header.tmpText.text;
                        header.tmpText.text = "VR Options";
                        header.tmpText.ForceMeshUpdate();
                        Plugin.Log.LogWarning("[NSLTVR] LateUpdate: Header '" + oldText + "' was overwritten to 'VR Options' - re-asserting");
                    }

                    // Ensure I2.Loc components remain disabled
                    foreach (var comp in header.iLocComponents)
                    {
                        Behaviour behaviour = comp as Behaviour;
                        if (behaviour != null && behaviour.enabled)
                        {
                            behaviour.enabled = false;
                            Plugin.Log.LogWarning("[NSLTVR] LateUpdate: Re-disabled I2.Loc component on header: " + comp.GetType().FullName);
                        }
                    }
                }
            }
        }

        /// <summary>
        /// MonoBehaviour attached to the cloned VR Options button that enforces the label text
        /// every frame via LateUpdate(), overriding any localization or UIPauseMenuController resets.
        /// Uses reflection to find all text components (TMP_Text, Text, custom Playful classes)
        /// so it works regardless of the exact text component type used by the game.
        /// </summary>
        internal class VRButtonLabelKeeper : MonoBehaviour
        {
            public string TargetLabel = "VR Options";

            private void OnEnable()
            {
                EnforceLabel();
            }

            private void LateUpdate()
            {
                EnforceLabel();
            }

            private void EnforceLabel()
            {
                // Find all components that have a "text" property (TMP_Text, Text, custom classes)
                Component[] allComponents = GetComponentsInChildren<Component>(true);
                foreach (Component comp in allComponents)
                {
                    if (comp == null) continue;

                    // Use reflection to find any component with a settable "text" property
                    PropertyInfo textProp = comp.GetType().GetProperty("text", BindingFlags.Instance | BindingFlags.Public);
                    if (textProp != null && textProp.CanWrite)
                    {
                        object currentValue = textProp.GetValue(comp, null);
                        string currentText = currentValue as string;

                        // Only enforce on components that currently have non-null text
                        // and aren't already set to our target label
                        if (currentText != null && currentText != TargetLabel)
                        {
                            // Check if this looks like a button label (contains "Option" or similar)
                            // to avoid accidentally changing unrelated text fields
                            if (currentText.IndexOf("Option", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Game", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("World Scale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Camera Mode", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Snap Angle", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Desktop View", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Render Scale", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Anti-Aliasing", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Transition Overlay", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                currentText.IndexOf("Back", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                // Only assign if text is actually different to prevent mesh rebuilds/jitter
                                if (textProp.GetValue(comp, null) as string != TargetLabel)
                                {
                                    textProp.SetValue(comp, TargetLabel, null);

                                    // Force mesh update for TextMeshPro components
                                    MethodInfo forceMeshUpdate = comp.GetType().GetMethod("ForceMeshUpdate", BindingFlags.Instance | BindingFlags.Public);
                                    if (forceMeshUpdate != null)
                                    {
                                        forceMeshUpdate.Invoke(comp, null);
                                    }
                                }
                            }
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Lightweight MonoBehaviour helper that resets VRPauseMenuManager state when the pause menu
        /// is disabled or destroyed. This replaces invalid Harmony patches on Unity lifecycle methods.
        /// </summary>
        internal class VRPauseMenuLifecycleWatcher : MonoBehaviour
        {
            private void OnDisable()
            {
                // CRITICAL FIX: Do NOT clear _originalPauseMenuButtons while CloseVRPanel() is actively running.
                if (_isClosingPanel) return;

                // CRITICAL FIX: Ignore OnDisable during Timeline page-flip animations.
                // The Timeline ActivationMixerPlayable calls GameObject.SetActive(false) which triggers OnDisable,
                // but we want to preserve _panelOpen so B button can still be processed by VRPanelInputHandler.
                if (_isTimelineFlipping)
                {
                    return;
                }

                VRPauseMenuManager manager = VRPauseMenuManager.Instance;
                if (manager != null && manager._panelOpen)
                {
                    manager._panelOpen = false;
                    manager._vrSubmenuButtons.Clear();
                    // CRITICAL FIX: Do NOT clear _originalPauseMenuButtons here - only clear in InjectVRButton()
                    
                    // Restore pause menu title to original text
                    manager.RestorePauseMenuTitle();
                }
            }

            private void OnDestroy()
            {
                // CRITICAL FIX: Do NOT clear _originalPauseMenuButtons while CloseVRPanel() is actively running.
                if (_isClosingPanel) return;

                // CRITICAL FIX: Ignore OnDestroy during Timeline page-flip animations.
                // The Timeline ActivationMixerPlayable may destroy GameObjects during transitions,
                // but we want to preserve _panelOpen so B button can still be processed.
                if (_isTimelineFlipping)
                {
                    return;
                }

                VRPauseMenuManager manager = VRPauseMenuManager.Instance;
                if (manager != null && manager._panelOpen)
                {
                    manager._panelOpen = false;
                    manager._vrSubmenuButtons.Clear();
                    // CRITICAL FIX: Do NOT clear _originalPauseMenuButtons here - only clear in InjectVRButton()
                    
                    // Restore pause menu title to original text
                    manager.RestorePauseMenuTitle();
                }
            }
        }

        /// <summary>
        /// Coroutine that clears the _isTimelineFlipping guard flag after a delay.
        /// This keeps the flag active for the entire duration of the page-flip animation, preventing
        /// VRPauseMenuLifecycleWatcher.OnDisable from clearing _panelOpen during the async Timeline playback.
        /// </summary>
        private System.Collections.IEnumerator ClearTimelineFlipFlagAfterDelay(UnityEngine.Playables.PlayableDirector director)
        {
            // Wait for a reasonable duration for the page-flip animation to complete
            // Typical Timeline animations are 0.5-1.5 seconds, so wait 2 seconds as a safety margin
            yield return new WaitForSeconds(2.0f);
            
            // Clear the guard flag now that the Timeline should have completed
            _isTimelineFlipping = false;
        }

        /// <summary>
        /// Helper method to get the full parent path of a Transform for diagnostic logging.
        /// </summary>
        private static string GetParentPath(Transform t)
        {
            if (t == null) return "(null)";
            string path = t.name;
            Transform parent = t.parent;
            while (parent != null)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
            }
            return path;
        }
    }

    /// <summary>
    /// Harmony patch to inject VR Options button into the pause menu.
    /// Patches after UIPauseMenuController.Start so all root menu options are initialized.
    /// </summary>
    [HarmonyPatch(typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController), "Start")]
    internal static class Patch_UIPauseMenuController_Start
    {
        private static void Postfix(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController __instance)
        {
            try
            {
                VRPauseMenuManager.Instance.InjectVRButton(__instance);
            }
            catch (Exception e)
            {
                Plugin.Log.LogError("VRPauseMenu: Failed to inject VR button: " + e.Message + "\n" + e.StackTrace);
            }
        }
    }

    /// <summary>
    /// Harmony prefix patch on UIPauseMenuController.OnRootMenuButtonSelected to intercept clicks
    /// on our cloned VR Options button and open the VR panel instead of UIGameplayOptionsMenu.
    /// We use a prefix so we can return false and prevent the original method from running,
    /// which would otherwise close the pause screen or unpause the game.
    /// CRITICAL: Also blocks when any VR Options sub-menu button is clicked to prevent native Game Options from opening.
    /// </summary>
    [HarmonyPatch(typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController), "OnRootMenuButtonSelected")]
    internal static class Patch_UIPauseMenuController_OnRootMenuButtonSelected
    {
        private static bool Prefix(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController __instance, UIClickEvent e)
        {
            try
            {
                VRPauseMenuManager manager = VRPauseMenuManager.Instance;
                
                // Block OnRootMenuButtonSelected during VR sub-menu / suppress frames (but allow R3 to exit)
                if (manager != null && (manager._panelOpen || manager._suppressBackFrames > 0) && !VRControllers.Right.StickClick)
                {
                    return false;
                }
                
                if (manager == null || manager._vrOptionsButton == null) return true;

                GameObject targetGO = e.Target;
                if (targetGO == null) return true;

                // CRITICAL FIX: Block ALL clicks on our VR Options button AND any sub-menu buttons
                // This prevents the native Game Options sub-menu from opening underneath our VR panel
                UIButton clickedButton = targetGO.GetComponent<UIButton>();
                
                // Check if this is our VR Options button or any of its sub-menu clones
                bool isVRButton = (targetGO == manager._vrOptionsButton.gameObject);
                if (!isVRButton && manager._panelOpen)
                {
                    // Check if this button is one of our VR sub-menu buttons (World Scale or Back)
                    foreach (UIButton subBtn in manager._vrSubmenuButtons)
                    {
                        if (subBtn != null && targetGO == subBtn.gameObject)
                        {
                            isVRButton = true;
                            break;
                        }
                    }
                }

                if (isVRButton)
                {
                    // Play native click sound/feedback if available
                    if (clickedButton != null)
                    {
                        MethodInfo playSoundMethod = typeof(UIButton).GetMethod("PlayClickSound", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                        if (playSoundMethod != null)
                        {
                            playSoundMethod.Invoke(clickedButton, null);
                        }
                    }
                    
                    // Only toggle panel if this is the main VR Options button (not sub-menu buttons)
                    // Sub-menu buttons have their own onClick handlers wired in OpenVRPanel()
                    if (targetGO == manager._vrOptionsButton.gameObject && !manager._panelOpen)
                    {
                        manager.OpenVRPanel();
                    }
                    
                    return false; // Prevent original method from running (which would open native Game Options)
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Error in OnRootMenuButtonSelected prefix: " + ex.Message);
            }
            
            return true; // Allow original method to run for other buttons
        }
    }

    /// <summary>
    /// Harmony prefix patch on UIButton.OnClick to intercept clicks on our cloned VR Options button.
    /// This is necessary because UIPauseMenuController.Start() registers OnRootMenuButtonSelected
    /// only on the original buttons before our Start() Postfix runs, so our cloned button never
    /// gets registered. UIButton.OnClick executes every time (plays shake animation and sound),
    /// so we patch it directly to call ToggleVRPanel() instead.
    /// We use a prefix so we can return false and prevent the original method from running,
    /// which would otherwise trigger the native pause menu action.
    /// CRITICAL: Also blocks sub-menu buttons (World Scale, Back) to prevent native actions.
    /// </summary>
    [HarmonyPatch(typeof(UIButton), "OnClick")]
    internal static class Patch_UIButton_OnClick
    {
        private static bool Prefix(UIButton __instance)
        {
            try
            {
                VRPauseMenuManager manager = VRPauseMenuManager.Instance;
                
                // Guard against null manager before calling Cycle*() methods
                if (manager == null) return true;
                
                // Check if this is the World Scale button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRWorldScaleButton")
                {
                    manager.CycleWorldScale();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Camera Mode button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRCameraModeButton")
                {
                    manager.CycleCameraMode();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Snap Angle button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRSnapAngleButton")
                {
                    manager.CycleSnapAngle();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Desktop View button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRDesktopViewButton")
                {
                    manager.CycleDesktopView();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Render Scale button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRRenderScaleButton")
                {
                    manager.CycleRenderScale();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Anti-Aliasing button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRAntiAliasingButton")
                {
                    manager.CycleAntiAliasing();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Check if this is the Transition Overlay button - handle it specially before generic blocking
                if (__instance.gameObject.name == "VRTransitionOverlayButton")
                {
                    manager.CycleTransitionOverlay();
                    VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                    return false; // Block native UIButton.OnClick() to prevent double-cycling
                }
                
                // Block all button clicks when panel is open or during suppress frames (but allow R3 to exit)
                if (manager != null && (manager._panelOpen || manager._suppressBackFrames > 0) && !VRControllers.Right.StickClick)
                {
                    return false;
                }
                
                if (manager == null || manager._vrOptionsButton == null) return true;

                // Check if this is our VR Options button or any of its sub-menu buttons
                bool isVRButton = (__instance == manager._vrOptionsButton);
                if (!isVRButton && manager._panelOpen)
                {
                    foreach (UIButton subBtn in manager._vrSubmenuButtons)
                    {
                        if (subBtn != null && __instance == subBtn)
                        {
                            isVRButton = true;
                            break;
                        }
                    }
                }

                if (isVRButton)
                {
                    // Only toggle panel if this is the main VR Options button AND panel is closed
                    if (__instance == manager._vrOptionsButton && !manager._panelOpen)
                    {
                        // CRITICAL: Play click sound BEFORE OpenVRPanel() because it calls SetActive(false) on _vrOptionsButton
                        // which prevents native UIButton.OnClick() from playing SFX
                        VRPauseMenuManager.PlayUISound(VRPauseMenuManager._clickSfxEvent, null);
                        manager.OpenVRPanel();
                        return false; // Block native UIButton.OnClick() to prevent double-firing
                    }
                    
                    // Any sub-menu button that wasn't already handled above returns false
                    if (manager._vrSubmenuButtons.Contains(__instance))
                    {
                        return false;
                    }
                    
                    return true; // Allow original UIButton.OnClick() to run for other VR buttons
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("VRPauseMenu: Error in UIButton.OnClick prefix: " + ex.Message);
            }
            
            return true; // Allow original method to run for other buttons
        }
    }

    /// <summary>
    /// Harmony patch to handle back/cancel button in VR Options panel.
    /// Uses a prefix to block the native UIPauseMenuController.Update() from processing B/Cancel as "resume game"
    /// when our VR sub-panel is open, so pressing B only calls CloseVRPanel() and returns to main pause menu.
    /// CRITICAL FIX: Allow R3 (pause toggle) to still close the pause book while inside VR Options.
    /// </summary>
    [HarmonyPatch(typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController), "Update")]
    internal static class Patch_UIPauseMenuController_Update
    {
        private static bool Prefix(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController __instance)
        {
            VRPauseMenuManager manager = VRPauseMenuManager.Instance;
            if (manager == null) return true;

            // Always guard the label text, even when panel is closed
            manager.GuardVRButtonLabel();

            // CRITICAL FIX: Decrement suppress back frames counter every frame
            manager.DecrementSuppressBackFrames();

            // CRITICAL FIX: Block native close/resume when suppress frames are active and R3 is not pressed
            // This prevents the pause book from closing immediately after pressing B in VR Options
            if (manager._suppressBackFrames > 0 && !VRControllers.Right.StickClick)
            {
                return false; // Block native Update() to prevent resume/close
            }

            // CRITICAL FIX: Guarantee HandleVRSubmenuInput() runs when _panelOpen is true (unless R3/StickClick is pressed)
            // If B closes the VR sub-menu, return false from Prefix for that frame to prevent native Update() from acting on the same press
            if (manager._panelOpen && !VRControllers.Right.StickClick)
            {
                bool panelWasOpen = manager._panelOpen;
                manager.HandleVRSubmenuInput();
                
                // If B was pressed and panel is now closed, return false to prevent native Update() from acting on that same press
                // This prevents the pause book from closing/resuming when B is pressed in VR Options sub-menu
                if (panelWasOpen && !manager._panelOpen)
                {
                    return false; // Block native Update() to prevent resume/close on the same B press
                }
                
                return false; // Block native Update() to prevent resume/close while VR panel is open
            }

            // Allow native Update() to run when panel is closed or R3 is pressed (to close the pause book)
            return true;
        }
    }

    /// <summary>
    /// CRITICAL FIX: Harmony prefix patch on UIPauseMenuController's back/cancel/close method to suppress
    /// native B/Back action when VR panel is open or during suppress frames after closing.
    /// This prevents pressing B inside VR Options from also triggering UIPauseMenuController's native back/resume action.
    /// </summary>
    internal class VRPanelInputHandler : MonoBehaviour
    {
        internal VRPauseMenuManager Manager;
        private Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController _pauseMenuController;

        // Cached reflection members for InControl input
        private object _cachedActiveDevice;
        private Type _cachedActiveDeviceType;
        private PropertyInfo _cachedActionsProp;
        private object _cachedActions;
        private PropertyInfo _cachedBProp;
        private PropertyInfo _cachedCancelProp;
        private PropertyInfo _cachedWasPressedProp;
        private MethodInfo _cachedWasPressedMethod;
        private PropertyInfo _cachedCancelWasPressedProp;
        private MethodInfo _cachedCancelWasPressedMethod;

        private void Awake()
        {
            // Cache reference to UIPauseMenuController for auto-close check
            _pauseMenuController = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
            
            // Initialize Manager reference (will be set when VRPanelInputHandler is added to a GameObject)
            if (Manager == null)
            {
                Manager = FindObjectOfType<VRPauseMenuManager>();
            }
        }

        private void OnEnable()
        {
            // Re-cache reference in case it was destroyed and recreated
            if (_pauseMenuController == null)
            {
                _pauseMenuController = FindObjectOfType<Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController>();
            }
        }

        private void InvalidateCache()
        {
            _cachedActiveDevice = null;
            _cachedActiveDeviceType = null;
            _cachedActionsProp = null;
            _cachedActions = null;
            _cachedBProp = null;
            _cachedCancelProp = null;
            _cachedWasPressedProp = null;
            _cachedWasPressedMethod = null;
            _cachedCancelWasPressedProp = null;
            _cachedCancelWasPressedMethod = null;
        }

        private bool EnsureCacheValid()
        {
            try
            {
                var activeDevice = InControl.InputManager.ActiveDevice;
                
                // Check if device changed
                Type currentDeviceType = (activeDevice != null) ? activeDevice.GetType() : null;
                if (_cachedActiveDevice != activeDevice || _cachedActiveDeviceType != currentDeviceType)
                {
                    InvalidateCache();
                    _cachedActiveDevice = activeDevice;
                    _cachedActiveDeviceType = currentDeviceType;
                }

                if (activeDevice == null)
                {
                    return false;
                }

                // Cache Actions property if not already cached
                if (_cachedActionsProp == null)
                {
                    _cachedActionsProp = activeDevice.GetType().GetProperty("Actions", BindingFlags.Instance | BindingFlags.Public);
                    if (_cachedActionsProp == null)
                    {
                        return false;
                    }
                }

                // Cache Actions instance if not already cached
                if (_cachedActions == null)
                {
                    _cachedActions = _cachedActionsProp.GetValue(activeDevice, null);
                    if (_cachedActions == null)
                    {
                        return false;
                    }
                }

                Type actionsType = _cachedActions.GetType();

                // Cache B property if not already cached
                if (_cachedBProp == null)
                {
                    _cachedBProp = actionsType.GetProperty("B", BindingFlags.Instance | BindingFlags.Public);
                }

                // Cache Cancel property if not already cached
                if (_cachedCancelProp == null)
                {
                    _cachedCancelProp = actionsType.GetProperty("Cancel", BindingFlags.Instance | BindingFlags.Public);
                }

                // Cache WasPressed property and method for B action if not already cached
                if (_cachedWasPressedProp == null && _cachedBProp != null)
                {
                    object bAction = _cachedBProp.GetValue(_cachedActions, null);
                    if (bAction != null)
                    {
                        _cachedWasPressedProp = bAction.GetType().GetProperty("WasPressed");
                        _cachedWasPressedMethod = (_cachedWasPressedProp != null) ? _cachedWasPressedProp.GetGetMethod() : null;
                    }
                }

                // Cache WasPressed property and method for Cancel action if not already cached
                if (_cachedCancelWasPressedProp == null && _cachedCancelProp != null)
                {
                    object cancelAction = _cachedCancelProp.GetValue(_cachedActions, null);
                    if (cancelAction != null)
                    {
                        _cachedCancelWasPressedProp = cancelAction.GetType().GetProperty("WasPressed");
                        _cachedCancelWasPressedMethod = (_cachedCancelWasPressedProp != null) ? _cachedCancelWasPressedProp.GetGetMethod() : null;
                    }
                }

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] VRPanelInputHandler: Error initializing cache: " + ex.Message);
                InvalidateCache();
                return false;
            }
        }

        private void Update()
        {
            // CRITICAL FIX: Block/intercept the specific native back/cancel/close/unpause caller (or InControl Cancel/Back consumption)
            // ONLY while _panelOpen || _suppressBackFrames > 0, while still allowing R3 (StickClick) to close the pause book
            if (Manager != null && (Manager._panelOpen || Manager._suppressBackFrames > 0))
            {
                // Only allow R3 (StickClick) to proceed - block all other input including B and Cancel
                if (!VRControllers.Right.StickClick)
                {
                    return; // Block all input while panel is open or suppress frames are active, except R3
                }
            }

            // Check for Escape key (keyboard fallback)
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                if (Manager != null)
                {
                    Manager.CloseVRPanel();
                }
                return;
            }

            // Check for controller B button / Cancel via InControl using cached reflection
            try
            {
                if (!EnsureCacheValid())
                {
                    return;
                }

                // Check B button action using cached members
                if (_cachedBProp != null && _cachedActions != null)
                {
                    object bAction = _cachedBProp.GetValue(_cachedActions, null);
                    if (bAction != null && _cachedWasPressedMethod != null)
                    {
                        bool wasPressed = (bool)_cachedWasPressedMethod.Invoke(bAction, null);
                        if (wasPressed)
                        {
                            // CRITICAL FIX: Only close VR panel if it's open, otherwise let native handler process
                            if (Manager != null && Manager._panelOpen)
                            {
                                Manager.CloseVRPanel();
                            }
                            return;
                        }
                    }
                }

                // Check Cancel action as fallback using cached members
                if (_cachedCancelProp != null && _cachedActions != null)
                {
                    object cancelAction = _cachedCancelProp.GetValue(_cachedActions, null);
                    if (cancelAction != null && _cachedCancelWasPressedMethod != null)
                    {
                        bool wasPressed = (bool)_cachedCancelWasPressedMethod.Invoke(cancelAction, null);
                        if (wasPressed)
                        {
                            // CRITICAL FIX: Only close VR panel if it's open, otherwise let native handler process
                            if (Manager != null && Manager._panelOpen)
                            {
                                Manager.CloseVRPanel();
                            }
                            return;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Plugin.Log.LogWarning("[NSLTVR] VRPanelInputHandler: Error checking controller input: " + ex.Message);
                InvalidateCache();
            }

            // CRITICAL FIX: Auto-close only if UIPauseMenuController is destroyed (null), NOT when disabled
            // We now hide only the UIList, not the entire controller, so checking activeInHierarchy would cause false auto-close
            if (_pauseMenuController == null)
            {
                if (Manager != null)
                {
                    Manager.CloseVRPanel();
                }
            }
        }
    }

    /// <summary>
    /// Harmony prefix patch on UIPauseMenuController.CanProcessInput to block native input processing
    /// when VR panel is open or during suppress frames. This prevents the native pause menu from
    /// processing any input while our VR overlay is active.
    /// </summary>
    [HarmonyPatch(typeof(Playful.SuperLucky.UI.PauseScreen.UIPauseMenuController), "CanProcessInput")]
    internal static class Patch_UIPauseMenuController_CanProcessInput
    {
        private static bool Prefix(ref bool __result)
        {
            VRPauseMenuManager manager = VRPauseMenuManager.Instance;
            
            // Block input processing when panel is open or during suppress frames
            if (manager != null && (manager._panelOpen || manager._suppressBackFrames > 0))
            {
                __result = false;
                return false; // Prevent original method from running
            }
            
            return true; // Allow original method to run normally
        }
    }

    /// <summary>
    /// Harmony prefix patch on PlayableDirector.Play to block animation playback when VR panel is open.
    /// This prevents cutscenes or animations from playing while the VR Options sub-menu is active.
    /// </summary>
    [HarmonyPatch(typeof(UnityEngine.Playables.PlayableDirector), "Play", new System.Type[] { })]
    internal static class Patch_PlayableDirector_Play
    {
        private static bool Prefix(UnityEngine.Playables.PlayableDirector __instance)
        {
            VRPauseMenuManager manager = VRPauseMenuManager.Instance;
            
            // Block PlayableDirector.Play when panel is open, during suppress frames, and B button is not held
            if (manager != null && (manager._panelOpen || manager._suppressBackFrames > 0) && !VRControllers.Right.StickClick)
            {
                // Allow-list: check if this director's GameObject name matches FlutterPages, book/flip/page (case-insensitive)
                string goName = __instance.gameObject.name.ToLowerInvariant();
                bool isAllowed = goName.Contains("flutterpages") || goName.Contains("book") || goName.Contains("flip") || goName.Contains("page");
                
                if (!isAllowed)
                {
                    return false; // Prevent original method from running
                }
            }
            
            return true; // Allow original method to run normally
        }
    }

    /// <summary>
    /// Harmony prefix patch on UIResumeOnClick.OnClick to block the unpause/close chain
    /// when VR panel is open or during suppress frames. This prevents the native resume button
    /// from triggering while our VR overlay is active.
    /// </summary>
    [HarmonyPatch]
    internal static class Patch_UIResumeOnClick_OnClick
    {
        static System.Reflection.MethodBase TargetMethod()
        {
            var t = AccessTools.TypeByName("UIResumeOnClick");
            if (t == null)
            {
                Plugin.Log.LogWarning("[VRPauseMenu] Could not find type 'UIResumeOnClick' for Harmony patch.");
                return null;
            }
            return AccessTools.Method(t, "OnClick");
        }

        private static bool Prefix()
        {
            VRPauseMenuManager manager = VRPauseMenuManager.Instance;
            
            // Block OnClick when panel is open, during suppress frames, and right stick click is not held
            if (manager != null && (manager._panelOpen || manager._suppressBackFrames > 0) && !VRControllers.Right.StickClick)
            {
                return false; // Prevent original method from running
            }
            
            return true; // Allow original method to run normally
        }
    }
}