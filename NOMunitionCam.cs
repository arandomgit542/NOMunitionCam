using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.PhysicalHUD.Rendering;
using UnityEngine;
using UnityEngine.Rendering;

namespace NOMunitionCam
{
    [BepInPlugin("nomunitioncam", "NOMunitionCam", "1.3.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        private void Awake()
        {
            Log = Logger;
            MunitionCam.Key = Config.Bind("Controls", "WatchKey", new KeyboardShortcut(KeyCode.J),
                "Watches the last munition you fired (cockpit view only).");
            MunitionCam.ToggleMode = Config.Bind("Controls", "ToggleMode", false,
                "false: hold the key to watch. true: press once to watch, press again to return.");
            MunitionCam.PanelOpacity = Config.Bind("Panel", "Opacity", 0.5f,
                new ConfigDescription("Stats panel background: 0 is invisible, 1 is solid.",
                    new AcceptableValueRange<float>(0f, 1f)));
            MunitionCam.ImpactSeconds = Config.Bind("Camera", "ImpactSeconds", 1f,
                new ConfigDescription("How long to stay on the impact while the key is held.",
                    new AcceptableValueRange<float>(0f, 10f)));
            MunitionCam.FieldOfView = Config.Bind("Camera", "FieldOfView", 60f,
                new ConfigDescription("Vertical field of view of the munition camera.",
                    new AcceptableValueRange<float>(20f, 100f)));

            MunitionCam.ShowPanel = Config.Bind("Panel", "ShowPanel", true,
                "Show the stats panel. false hides the whole panel, whatever the settings under [Stats] say.");
            foreach (string stat in MunitionCam.StatNames)
                MunitionCam.ShowStat[stat] = Config.Bind("Stats", stat, true, "Show '" + stat + "' on the panel.");

            var harmony = new Harmony("nomunitioncam");
            harmony.PatchAll(typeof(LaunchPatch));
            harmony.PatchAll(typeof(HudGlowPatch));

            // A separate object, so the camera keeps working whatever happens to the plugin's own object.
            var host = new GameObject("NOMunitionCam");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<MunitionCam>();
            Log.LogInfo("NOMunitionCam 1.3.0 loaded.");
        }
    }

    // Remembers every missile, rocket or bomb launched by the local player's aircraft.
    [HarmonyPatch(typeof(Missile), "StartMissile")]
    internal static class LaunchPatch
    {
        private static void Postfix(Missile __instance)
        {
            Aircraft mine;
            if (__instance != null && GameManager.GetLocalAircraft(out mine) && mine != null && __instance.owner == mine)
                MunitionCam.Track(__instance, mine);
        }
    }

    // The 3D cockpit HUD is painted over the finished frame by a render feature, so skip it while watching.
    [HarmonyPatch(typeof(HUDUnifiedGlowFeature), "AddRenderPasses")]
    internal static class HudGlowPatch
    {
        private static bool Prefix()
        {
            return !MunitionCam.Watching;
        }
    }

    [DefaultExecutionOrder(32000)]
    internal class MunitionCam : MonoBehaviour
    {
        internal static ConfigEntry<KeyboardShortcut> Key;
        internal static ConfigEntry<float> ImpactSeconds;
        internal static ConfigEntry<float> FieldOfView;
        internal static ConfigEntry<bool> ToggleMode;
        internal static ConfigEntry<float> PanelOpacity;
        internal static ConfigEntry<bool> ShowPanel;
        // "Name" is the heading; the rest must match the row labels made in ReadStats.
        internal static readonly string[] StatNames =
        {
            "Name", "Status", "Seeker", "Target", "To target", "ETA", "Speed", "Altitude",
            "From you", "Flight time", "Warhead", "Penetration", "Mass"
        };
        internal static readonly Dictionary<string, ConfigEntry<bool>> ShowStat = new Dictionary<string, ConfigEntry<bool>>();
        internal static bool Watching;

        private bool toggledOn;

        private static Missile latest;
        private static Aircraft launcher;
        private static int launchNumber;

        private int shownLaunch = -1;
        private bool impacted;
        private float impactTime;
        private float launchTime;
        private GlobalPosition lastPosition;
        private Vector3 heading = Vector3.forward;
        private float size = 3f;

        private string title = "";
        private readonly List<KeyValuePair<string, string>> rows = new List<KeyValuePair<string, string>>();
        private float nextStats;

        private readonly HashSet<Canvas> hidden = new HashSet<Canvas>();
        private float nextCanvasScan;
        private Camera disabledCockpitCamera;
        private Aircraft exteriorShownOn;

        private Camera moved;
        private Vector3 savedPosition;
        private Quaternion savedRotation;
        private float savedFov;
        private int savedMask;

        private Texture2D panelTexture;
        private GUIStyle titleStyle, labelStyle, valueStyle;
        private int styleHeight;

        internal static void Track(Missile missile, Aircraft owner)
        {
            latest = missile;
            launcher = owner;
            launchNumber++;
        }

        private void OnEnable()
        {
            RenderPipelineManager.beginCameraRendering += BeforeRender;
            RenderPipelineManager.endCameraRendering += AfterRender;
        }

        private void OnDisable()
        {
            RenderPipelineManager.beginCameraRendering -= BeforeRender;
            RenderPipelineManager.endCameraRendering -= AfterRender;
            StopWatching();
        }

        // Runs after the game has positioned its camera and HUD for this frame.
        private void LateUpdate()
        {
            try
            {
                Follow();
                if (CanWatch()) KeepHudHidden();
                else StopWatching();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                StopWatching();
                latest = null;
                shownLaunch = launchNumber;
                impacted = false;
            }
        }

        private void Follow()
        {
            if (shownLaunch != launchNumber)
            {
                shownLaunch = launchNumber;
                impacted = false;
                nextStats = 0f;
                if (latest == null) return;
                launchTime = Time.timeSinceLevelLoad;
                heading = latest.transform.forward;
                lastPosition = GlobalPositionExtensions.GlobalPosition(latest.transform);
                size = MeasureSize(latest);
                WeaponInfo info = latest.GetWeaponInfo();
                title = info != null && !string.IsNullOrEmpty(info.weaponName) ? info.weaponName : latest.unitName;
                rows.Clear();
            }

            if (impacted || rows.Count == 0 && latest == null) return;

            if (latest != null)
            {
                lastPosition = GlobalPositionExtensions.GlobalPosition(latest.transform);
                Vector3 velocity = latest.rb != null ? latest.rb.linearVelocity : Vector3.zero;
                if (!latest.disabled)
                {
                    // Fall back to the way it points if there is no usable velocity.
                    Vector3 direction = velocity.sqrMagnitude > 25f ? velocity.normalized : latest.transform.forward;
                    heading = Vector3.Slerp(heading, direction, 1f - Mathf.Exp(-8f * Time.deltaTime));
                }
                if (Time.unscaledTime >= nextStats && !latest.disabled)
                {
                    nextStats = Time.unscaledTime + 0.1f;
                    ReadStats(latest, velocity.magnitude);
                }
            }

            if (latest == null || latest.disabled)
            {
                impacted = true;
                impactTime = Time.time;
                if (rows.Count > 0) rows[0] = Row("Status", "Impact / detonated");
                int eta = rows.FindIndex(row => row.Key == "ETA");
                if (eta >= 0) rows[eta] = Row("ETA", "-");
            }
        }

        private bool CanWatch()
        {
            // False while typing in chat or in menus, so the key does nothing there.
            bool keysLive = GameManager.flightControlsEnabled;
            bool paused = GameplayUI.GameIsPaused;
            bool available = !paused && SomethingToWatch();

            if (!ToggleMode.Value)
            {
                toggledOn = false;
                return available && keysLive && KeyHeld();
            }

            if (keysLive && !paused && KeyPressed()) toggledOn = !toggledOn;
            // Switch off after the impact, or on leaving the cockpit, so it cannot come back by surprise.
            if (!paused && !available) toggledOn = false;
            return available && toggledOn;
        }

        private bool SomethingToWatch()
        {
            if (launchNumber == 0 || rows.Count == 0) return false;
            if (impacted && Time.time - impactTime > ImpactSeconds.Value) return false;
            if (DynamicMap.mapMaximized) return false;

            Aircraft mine;
            if (!GameManager.GetLocalAircraft(out mine) || mine == null || mine != launcher || mine.disabled) return false;

            CameraStateManager cameras = SceneSingleton<CameraStateManager>.i;
            return cameras != null && cameras.mainCamera != null
                && cameras.currentState == cameras.cockpitState && cameras.followingUnit == mine;
        }

        private static bool KeyPressed()
        {
            return Key.Value.MainKey != KeyCode.None && Input.GetKeyDown(Key.Value.MainKey) && KeyHeld();
        }

        // Not KeyboardShortcut.IsPressed(): that fails while other keys, such as flight controls, are held.
        private static bool KeyHeld()
        {
            KeyboardShortcut shortcut = Key.Value;
            if (shortcut.MainKey == KeyCode.None || !Input.GetKey(shortcut.MainKey)) return false;
            foreach (KeyCode modifier in shortcut.Modifiers)
                if (!Input.GetKey(modifier)) return false;
            return true;
        }

        private void KeepHudHidden()
        {
            CameraStateManager cameras = SceneSingleton<CameraStateManager>.i;
            if (!Watching)
            {
                Watching = true;
                nextCanvasScan = 0f;
            }

            if (Time.unscaledTime >= nextCanvasScan)
            {
                nextCanvasScan = Time.unscaledTime + 0.1f;
                foreach (Canvas canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
                    if (canvas.enabled) hidden.Add(canvas);
            }
            foreach (Canvas canvas in hidden)
                if (canvas != null) canvas.enabled = false;

            Camera cockpit = cameras.cockpitCamRender;
            if (cockpit != null && cockpit.enabled)
            {
                cockpit.enabled = false;
                disabledCockpitCamera = cockpit;
            }

            if (exteriorShownOn == null)
            {
                exteriorShownOn = launcher;
                launcher.SetCockpitRenderers(false);
                ShowPilots(launcher, true);
            }
        }

        private void StopWatching()
        {
            RestoreCamera();
            if (!Watching) return;
            Watching = false;

            foreach (Canvas canvas in hidden)
                if (canvas != null) canvas.enabled = true;
            hidden.Clear();

            // Only put cockpit visuals back if the game still shows the cockpit. Otherwise its own
            // view change has already set them, and we must not override that.
            CameraStateManager cameras = SceneSingleton<CameraStateManager>.i;
            if (cameras != null && cameras.currentState == cameras.cockpitState)
            {
                if (disabledCockpitCamera != null) disabledCockpitCamera.enabled = true;
                if (exteriorShownOn != null && cameras.followingUnit == exteriorShownOn)
                {
                    exteriorShownOn.SetCockpitRenderers(true);
                    ShowPilots(exteriorShownOn, false);
                }
            }
            disabledCockpitCamera = null;
            exteriorShownOn = null;
        }

        private static void ShowPilots(Aircraft aircraft, bool visible)
        {
            foreach (Pilot pilot in aircraft.pilots)
                if (pilot != null) pilot.TogglePilotVisibility(visible);
        }

        // The game camera is moved only while it draws, then put straight back,
        // so flying, head movement and the floating origin are not affected.
        private void BeforeRender(ScriptableRenderContext context, Camera camera)
        {
            if (!Watching || moved != null) return;
            CameraStateManager cameras = SceneSingleton<CameraStateManager>.i;
            if (cameras == null || camera != cameras.mainCamera) return;

            Transform view = camera.transform;
            savedPosition = view.position;
            savedRotation = view.rotation;
            savedFov = camera.fieldOfView;
            savedMask = camera.cullingMask;
            moved = camera;

            // While flying, follow the drawn (interpolated) position of the munition.
            Vector3 target = !impacted && latest != null
                ? latest.transform.position
                : GlobalPositionExtensions.ToLocalPosition(lastPosition);

            Vector3 flat = Vector3.ProjectOnPlane(heading, Vector3.up);
            flat = flat.sqrMagnitude > 0.001f ? flat.normalized : Vector3.forward;

            Vector3 position, lookAt;
            if (impacted)
            {
                // Pull back and up so the explosion is in frame; bigger warheads need more room.
                float distance = Mathf.Clamp(size * 25f, 80f, 250f);
                if (latest != null) distance = Mathf.Max(distance, Mathf.Clamp(Mathf.Pow(Mathf.Max(0f, latest.GetYield()), 0.33f) * 12f, 80f, 6000f));
                position = target - flat * distance + Vector3.up * distance * 0.4f;
                lookAt = target;
            }
            else
            {
                position = target - heading * (size * 3f) + Vector3.up * (size * 0.6f);
                lookAt = target + heading * (size * 4f);
            }

            // Stay out of hills and buildings.
            RaycastHit hit;
            if (Physics.Linecast(target + Vector3.up * 1f, position, out hit, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                position = hit.point + hit.normal * 1f;

            view.position = position;
            view.rotation = Quaternion.LookRotation(lookAt - position, Vector3.up);
            camera.fieldOfView = FieldOfView.Value;
            camera.cullingMask = savedMask & ~(1 << PhysicsLayers.HUD);
        }

        private void AfterRender(ScriptableRenderContext context, Camera camera)
        {
            if (camera == moved) RestoreCamera();
        }

        private void RestoreCamera()
        {
            if (moved == null) return;
            moved.transform.position = savedPosition;
            moved.transform.rotation = savedRotation;
            moved.fieldOfView = savedFov;
            moved.cullingMask = savedMask;
            moved = null;
        }

        private static float MeasureSize(Missile missile)
        {
            float longest = 0f;
            foreach (MeshFilter filter in missile.GetComponentsInChildren<MeshFilter>())
            {
                if (filter.sharedMesh == null) continue;
                Vector3 extent = Vector3.Scale(filter.sharedMesh.bounds.size, filter.transform.lossyScale);
                longest = Mathf.Max(longest, Mathf.Abs(extent.x), Mathf.Abs(extent.y), Mathf.Abs(extent.z));
            }
            return Mathf.Clamp(longest, 2f, 12f);
        }

        private static KeyValuePair<string, string> Row(string label, string value)
        {
            return new KeyValuePair<string, string>(label, value);
        }

        private void ReadStats(Missile missile, float speed)
        {
            Vector3 position = missile.transform.position;
            float altitude = GlobalPositionExtensions.GlobalPosition(missile.transform).y;

            rows.Clear();
            rows.Add(Row("Status", missile.EngineOn() ? "Motor burning" : "Coasting"));
            rows.Add(Row("Seeker", Text(missile.GetSeekerType())));

            Unit target;
            if (UnitRegistry.TryGetUnit(missile.targetID, out target) && target != null)
            {
                rows.Add(Row("Target", Text(target.definition != null ? target.definition.unitName : target.unitName)));
                rows.Add(Row("To target", UnitConverter.DistanceReading(Vector3.Distance(position, target.transform.position))));
                rows.Add(Row("ETA", TimeToTarget(missile, target)));
            }
            else
            {
                rows.Add(Row("Target", "None"));
                rows.Add(Row("To target", "-"));
                rows.Add(Row("ETA", "-"));
            }

            rows.Add(Row("Speed", UnitConverter.SpeedReading(speed)));
            rows.Add(Row("Altitude", UnitConverter.AltitudeReading(altitude)));
            if (launcher != null)
                rows.Add(Row("From you", UnitConverter.DistanceReading(Vector3.Distance(position, launcher.transform.position))));
            rows.Add(Row("Flight time", (Time.timeSinceLevelLoad - launchTime).ToString("0.0") + " s"));

            float yield = missile.GetYield();
            if (yield > 0f) rows.Add(Row("Warhead", UnitConverter.YieldReading(yield)));
            float pierce = missile.GetPierce();
            if (pierce > 0f) rows.Add(Row("Penetration", pierce.ToString("0")));
            rows.Add(Row("Mass", UnitConverter.WeightReading(missile.GetMass())));
        }

        // Distance divided by how fast the gap is closing right now, so it is an estimate
        // that changes as the munition speeds up, slows down or turns.
        private static string TimeToTarget(Missile missile, Unit target)
        {
            Vector3 gap = target.transform.position - missile.transform.position;
            Vector3 own = missile.rb != null ? missile.rb.linearVelocity : Vector3.zero;
            Vector3 theirs = target.rb != null ? target.rb.linearVelocity : Vector3.zero;
            float closing = Vector3.Dot(own - theirs, gap.normalized);
            if (closing < 1f) return "-";

            float seconds = gap.magnitude / closing;
            if (seconds > 600f) return "-";
            return seconds.ToString("0.0") + " s";
        }

        private static string Text(string value)
        {
            return string.IsNullOrEmpty(value) ? "-" : value;
        }

        private void BuildStyles()
        {
            if (panelTexture == null)
            {
                panelTexture = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
                panelTexture.SetPixel(0, 0, new Color(0.83f, 0.83f, 0.83f, 1f));
                panelTexture.Apply();
            }
            if (titleStyle != null && styleHeight == Screen.height) return;
            styleHeight = Screen.height;
            float scale = Screen.height / 1080f;
            var ink = new Color(0.08f, 0.08f, 0.08f);
            labelStyle = new GUIStyle(GUI.skin.label) { fontSize = Mathf.RoundToInt(17 * scale), wordWrap = false, clipping = TextClipping.Clip };
            labelStyle.padding = new RectOffset(0, 0, 0, 0);
            labelStyle.normal.textColor = ink;
            valueStyle = new GUIStyle(labelStyle) { alignment = TextAnchor.UpperRight, fontStyle = FontStyle.Bold };
            titleStyle = new GUIStyle(labelStyle) { fontSize = Mathf.RoundToInt(20 * scale), fontStyle = FontStyle.Bold };
        }

        private void OnGUI()
        {
            if (!Watching || !ShowPanel.Value || Event.current.type != EventType.Repaint) return;

            bool showName = ShowStat["Name"].Value;
            List<KeyValuePair<string, string>> visible = rows.FindAll(row => ShowStat[row.Key].Value);
            if (!showName && visible.Count == 0) return;
            BuildStyles();

            float s = Screen.height / 1080f;
            float width = 340f * s, pad = 14f * s, line = 25f * s, head = showName ? 34f * s : 0f;
            float height = pad * 2 + head + line * visible.Count;
            var panel = new Rect(24f * s, Screen.height - height - 24f * s, width, height);
            Color previous = GUI.color;
            GUI.color = new Color(previous.r, previous.g, previous.b, PanelOpacity.Value);
            GUI.DrawTexture(panel, panelTexture);
            GUI.color = previous;

            float x = panel.x + pad, y = panel.y + pad, inner = width - pad * 2;
            if (showName) GUI.Label(new Rect(x, y, inner, head), title, titleStyle);
            y += head;
            foreach (KeyValuePair<string, string> row in visible)
            {
                GUI.Label(new Rect(x, y, inner, line), row.Key, labelStyle);
                GUI.Label(new Rect(x + inner * 0.34f, y, inner * 0.66f, line), row.Value, valueStyle);
                y += line;
            }
        }
    }
}
