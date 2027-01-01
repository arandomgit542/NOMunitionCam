using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using NuclearOption.PhysicalHUD.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using System.Reflection;
using TMPro;
using UnityEngine.UI;

namespace NOMunitionCam
{
    [BepInPlugin("nomunitioncam", "NOMunitionCam", "2.0.2")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;

        // Runs after every plugin has loaded, so optional mods can be looked up without depending on them.
        private void Start()
        {
            BetterHudCompat.Apply(new Harmony("nomunitioncam"));
        }

        private void Awake()
        {
            Log = Logger;
            MunitionCam.Key = Config.Bind("Controls", "WatchKey", new KeyboardShortcut(KeyCode.J),
                "Watches the last munition you fired (cockpit and external views).");
            MunitionCam.ToggleMode = Config.Bind("Controls", "ToggleMode", false,
                "false: hold the key to watch. true: press once to watch, press again to return.");
            MunitionCam.SwapKey = Config.Bind("Controls", "SwapKey", KeyboardShortcut.Empty,
                "While watching, swaps between your munitions still in flight. Not set by default.");
            MunitionCam.FollowSubmunitions = Config.Bind("Camera", "FollowSubmunitions", true,
                "When a cluster munition releases, switch to the first submunition.");
            MunitionCam.SmoothZoom = Config.Bind("Camera", "SmoothZoom", true,
                "true: ease out to the impact view. false: jump straight to it.");
            MunitionCam.Blacklist = Config.Bind("Camera", "Blacklist", "drop tank,fuel,fuel tank",
                "Munitions whose name contains one of these (comma separated) are never watched.");
            MunitionCam.ImpactSeconds = Config.Bind("Camera", "ImpactSeconds", 1f,
                new ConfigDescription("How long to stay on the impact while the key is held.",
                    new AcceptableValueRange<float>(0f, 10f)));
            MunitionCam.FieldOfView = Config.Bind("Camera", "FieldOfView", 60f,
                new ConfigDescription("Vertical field of view of the munition camera.",
                    new AcceptableValueRange<float>(20f, 100f)));

            MunitionCam.ShowPanel = Config.Bind("Panel", "ShowPanel", true,
                "Show the list of stats. false hides the list only; the boxes and target distance stay.");
            MunitionCam.ShowTargetBox = Config.Bind("Panel", "ShowTargetBox", true,
                "Show a red box on the munition's target with the distance under it.");
            MunitionCam.ShowMunitionBox = Config.Bind("Panel", "ShowMunitionBox", true,
                "Show a box around the munition. The readings show either way.");
            GunRoundPatch.Interval = Config.Bind("Guns", "MinSecondsBetweenShots", 1f,
                new ConfigDescription("A gun's shells are followed when it takes at least this long between shots.",
                    new AcceptableValueRange<float>(0f, 10f)));
            GunRoundPatch.Names = Config.Bind("Guns", "AlwaysTrack", "railgun,rail gun",
                "Guns whose name contains one of these (comma separated) are followed however fast they fire.");
            MunitionCam.ShowAircraftBox = Config.Bind("Panel", "ShowAircraftBox", true,
                "Show a purple box on your aircraft with the munition's distance from it underneath.");
            foreach (string stat in MunitionCam.StatNames)
                MunitionCam.ShowStat[stat] = Config.Bind("Stats", stat, true, "Show '" + stat + "' on the panel.");

            var harmony = new Harmony("nomunitioncam");
            harmony.PatchAll(typeof(LaunchPatch));
            harmony.PatchAll(typeof(HudGlowPatch));
            harmony.PatchAll(typeof(HeadLookPatch));
            harmony.PatchAll(typeof(ExternalViewPatch));
            harmony.PatchAll(typeof(GunRoundPatch));

            // A separate object, so the camera keeps working whatever happens to the plugin's own object.
            var host = new GameObject("NOMunitionCam");
            DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<MunitionCam>();
            Log.LogInfo("NOMunitionCam 2.0.2 loaded.");
        }
    }

    // Remembers every missile, rocket or bomb launched by the local player's aircraft.
    [HarmonyPatch(typeof(Missile), "StartMissile")]
    internal static class LaunchPatch
    {
        private static void Postfix(Missile __instance)
        {
            Aircraft mine;
            if (__instance == null || !GameManager.GetLocalAircraft(out mine) || mine == null) return;
            if (__instance.owner == mine) MunitionCam.Track(__instance, mine);
            // A submunition belongs to the munition that released it, not to the aircraft.
            else if (MunitionCam.FollowSubmunitions.Value && __instance.owner is Missile)
                MunitionCam.TrackSubmunition((Missile)__instance.owner, __instance);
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

    // BetterHUD draws a dark halo behind HUD elements in its own render pass, which hiding the HUD canvases
    // does not affect. If BetterHUD is installed, that pass is not queued while a munition is being watched.
    internal static class BetterHudCompat
    {
        internal static void Apply(Harmony harmony)
        {
            var dimming = AccessTools.TypeByName("BetterHud.HudDimming");
            if (dimming == null) return;

            try
            {
                var begin = AccessTools.Method(dimming, "Begin");
                if (begin == null)
                {
                    Plugin.Log.LogWarning("BetterHUD found, but its background dimming has changed; it will stay visible in munition view.");
                    return;
                }
                harmony.Patch(begin, prefix: new HarmonyMethod(typeof(BetterHudCompat), nameof(SkipWhileWatching)));
                Plugin.Log.LogInfo("BetterHUD found; its background dimming is hidden in munition view.");
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("Could not hook BetterHUD's background dimming: " + e.Message);
            }
        }

        private static bool SkipWhileWatching()
        {
            return !MunitionCam.Watching;
        }
    }

    // Guns do not create munition objects, so heavy shells and rail slugs are picked up from the bullet simulation.
    [HarmonyPatch(typeof(BulletSim), "AddBullet")]
    internal static class GunRoundPatch
    {
        internal static ConfigEntry<float> Interval;
        internal static ConfigEntry<string> Names;

        private static readonly AccessTools.FieldRef<BulletSim, Unit> Owner = AccessTools.FieldRefAccess<BulletSim, Unit>("owner");
        private static readonly AccessTools.FieldRef<BulletSim, Gun> Weapon = AccessTools.FieldRefAccess<BulletSim, Gun>("gun");
        private static readonly AccessTools.FieldRef<BulletSim, WeaponInfo> Info = AccessTools.FieldRefAccess<BulletSim, WeaponInfo>("weaponInfo");
        private static readonly AccessTools.FieldRef<BulletSim, List<BulletSim.Bullet>> Bullets =
            AccessTools.FieldRefAccess<BulletSim, List<BulletSim.Bullet>>("bullets");
        private static readonly AccessTools.FieldRef<Gun, float> FireInterval = AccessTools.FieldRefAccess<Gun, float>("fireInterval");
        private static readonly HashSet<string> logged = new HashSet<string>();

        private static void Prefix(BulletSim __instance, ref bool tracer, ref float tracerSize, out Aircraft __state)
        {
            __state = null;
            Aircraft mine;
            if (!GameManager.GetLocalAircraft(out mine) || mine == null || Owner(__instance) != mine) return;
            if (!Heavy(__instance) || MunitionCam.Blacklisted(Info(__instance))) return;
            __state = mine;
            // Always give a followed round a tracer, or there would be nothing to see.
            tracer = true;
            if (tracerSize <= 0f) tracerSize = 1f;
        }

        private static void Postfix(BulletSim __instance, Aircraft __state)
        {
            if (__state == null) return;
            List<BulletSim.Bullet> bullets = Bullets(__instance);
            if (bullets.Count > 0) MunitionCam.Track(__instance, bullets[bullets.Count - 1], Info(__instance), __state);
        }

        private static bool Heavy(BulletSim sim)
        {
            WeaponInfo info = Info(sim);
            Gun gun = Weapon(sim);
            if (info == null || gun == null) return false;

            string name = (info.weaponName + " " + info.shortName).ToLowerInvariant();
            bool heavy = FireInterval(gun) >= Interval.Value;
            foreach (string part in Names.Value.ToLowerInvariant().Split(','))
                if (part.Trim().Length > 0 && name.Contains(part.Trim())) heavy = true;

            // Listed once in BepInEx/LogOutput.log, to help if a gun is not followed.
            if (logged.Add(info.weaponName ?? ""))
                Plugin.Log.LogInfo("Gun '" + info.weaponName + "', " + FireInterval(gun).ToString("0.00")
                    + " s between shots: " + (heavy ? "followed" : "not followed"));
            return heavy;
        }
    }

    // The mouse moves the orbit while watching, so stop it also turning or zooming the pilot's view.
    [HarmonyPatch(typeof(CameraCockpitState), "UpdateState")]
    internal static class HeadLookPatch
    {
        private static readonly AccessTools.FieldRef<CameraCockpitState, float> Pan =
            AccessTools.FieldRefAccess<CameraCockpitState, float>("panView");
        private static readonly AccessTools.FieldRef<CameraCockpitState, float> Tilt =
            AccessTools.FieldRefAccess<CameraCockpitState, float>("tiltView");
        private static readonly AccessTools.FieldRef<CameraCockpitState, float> Zoom =
            AccessTools.FieldRefAccess<CameraCockpitState, float>("FOVAdjustment");

        private static void Prefix(CameraCockpitState __instance, out Vector3 __state)
        {
            __state = new Vector3(Pan(__instance), Tilt(__instance), Zoom(__instance));
        }

        private static void Postfix(CameraCockpitState __instance, Vector3 __state)
        {
            if (!MunitionCam.Watching) return;
            Pan(__instance) = __state.x;
            Tilt(__instance) = __state.y;
            Zoom(__instance) = __state.z;
        }
    }

    // The same for the external views, so they are as you left them when you return.
    [HarmonyPatch]
    internal static class ExternalViewPatch
    {
        private static readonly Dictionary<Type, FieldInfo[]> Controls = new Dictionary<Type, FieldInfo[]>
        {
            { typeof(CameraOrbitState), Fields(typeof(CameraOrbitState), "panView", "tiltView", "viewDistAdjust", "zoomSpeed", "FOVAdjustment") },
            { typeof(CameraChaseState), Fields(typeof(CameraChaseState), "viewDistAdjust", "zoomSpeed", "FOVAdjustment") },
            { typeof(CameraTVState), Fields(typeof(CameraTVState), "panTiltView", "desiredPanTiltView", "zoomSpeed", "FOVAdjustment") },
            { typeof(CameraFreeState), Fields(typeof(CameraFreeState), "panView", "tiltView", "FOVAdjustment") }
        };

        private static FieldInfo[] Fields(Type type, params string[] names)
        {
            var found = new List<FieldInfo>();
            foreach (string name in names)
            {
                FieldInfo field = AccessTools.Field(type, name);
                if (field != null) found.Add(field);
            }
            return found.ToArray();
        }

        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(CameraOrbitState), "Inputs");
            yield return AccessTools.Method(typeof(CameraChaseState), "UpdateState");
            yield return AccessTools.Method(typeof(CameraTVState), "UpdateState");
            yield return AccessTools.Method(typeof(CameraFreeState), "UpdateState");
        }

        private static void Prefix(object __instance, out object[] __state)
        {
            __state = null;
            FieldInfo[] fields;
            if (!MunitionCam.Watching || !Controls.TryGetValue(__instance.GetType(), out fields)) return;
            __state = new object[fields.Length];
            for (int i = 0; i < fields.Length; i++) __state[i] = fields[i].GetValue(__instance);
        }

        private static void Postfix(object __instance, object[] __state)
        {
            if (__state == null) return;
            FieldInfo[] fields = Controls[__instance.GetType()];
            for (int i = 0; i < fields.Length; i++) fields[i].SetValue(__instance, __state[i]);
        }
    }

    [DefaultExecutionOrder(32000)]
    internal class MunitionCam : MonoBehaviour
    {
        internal static ConfigEntry<KeyboardShortcut> Key;
        internal static ConfigEntry<KeyboardShortcut> SwapKey;
        internal static ConfigEntry<bool> FollowSubmunitions;
        internal static ConfigEntry<bool> SmoothZoom;
        internal static ConfigEntry<string> Blacklist;
        internal static ConfigEntry<float> ImpactSeconds;
        internal static ConfigEntry<float> FieldOfView;
        internal static ConfigEntry<bool> ToggleMode;
        internal static ConfigEntry<bool> ShowPanel;
        internal static ConfigEntry<bool> ShowTargetBox;
        internal static ConfigEntry<bool> ShowAircraftBox;
        internal static ConfigEntry<bool> ShowMunitionBox;
        // "Name" is the heading; the rest must match the row labels made in ReadStats.
        internal static readonly string[] StatNames =
        {
            "Name", "Status", "Seeker", "Target", "To target", "ETA", "Speed", "Altitude",
            "From you", "Flight time", "Yield", "Penetration", "Mass"
        };
        internal static readonly Dictionary<string, ConfigEntry<bool>> ShowStat = new Dictionary<string, ConfigEntry<bool>>();
        internal static bool Watching;

        private bool toggledOn;

        private static Missile latest;
        private static Aircraft launcher;
        // Set instead of "latest" when the last shot was a gun round.
        private static BulletSim roundSim;
        // Everything fired from the current aircraft that can still be swapped to, oldest first.
        private static readonly List<Shot> shots = new List<Shot>();
        private static Shot selected;
        private static BulletSim.Bullet round;
        private static WeaponInfo roundInfo;
        private static int launchNumber;

        private int shownLaunch = -1;
        private bool impacted;
        private float impactTime;
        private float launchTime;
        private GlobalPosition lastPosition;
        private Vector3 heading = Vector3.forward;
        private Vector3 flatHeading = Vector3.forward;
        private float orbitYaw, orbitPitch, zoom = 1f;
        private float blastYield, easedDistance, easeSpeed;
        private bool distanceSet;
        private bool savedMouseSteering;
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

        private Canvas overlay;
        private RectTransform[] edges, targetEdges, ownEdges;
        private Unit targetUnit;
        private TextMeshProUGUI readingsText, rangeText, ownRangeText;

        // Order and short prefix of the readings beside the box. "To target" goes under the target box instead.
        private static readonly string[,] Readings =
        {
            { "Name", "" }, { "Target", "TGT " }, { "Status", "" }, { "Speed", "SPD " }, { "Altitude", "ALT " },
            { "ETA", "ETA " }, { "Seeker", "SEEK " }, { "From you", "OWN " }, { "Flight time", "T+ " },
            { "Yield", "YLD " }, { "Penetration", "PEN " }, { "Mass", "MASS " }
        };

        private sealed class Shot
        {
            internal Missile Missile;
            internal BulletSim Sim;
            internal BulletSim.Bullet Round;
            internal WeaponInfo Info;
            internal float Launched;

            internal bool Flying()
            {
                return Round != null ? Sim != null && Round.active && !Round.impacted : Missile != null && !Missile.disabled;
            }
        }

        internal static void Track(Missile missile, Aircraft owner)
        {
            if (!Blacklisted(missile)) Add(new Shot { Missile = missile }, owner);
        }

        internal static void Track(BulletSim sim, BulletSim.Bullet bullet, WeaponInfo info, Aircraft owner)
        {
            Add(new Shot { Sim = sim, Round = bullet, Info = info }, owner);
        }

        // The first submunition takes its parent's place; the rest find no parent and are ignored.
        internal static void TrackSubmunition(Missile parent, Missile first)
        {
            Shot shot = shots.Find(s => ReferenceEquals(s.Missile, parent));
            if (shot == null || Blacklisted(first)) return;
            shot.Missile = first;
            // Only move the camera if it was on that munition.
            if (shot == selected) Select(shot);
        }

        private static bool Blacklisted(Missile missile)
        {
            UnitDefinition definition = missile.definition;
            return Blacklisted(missile.GetWeaponInfo())
                || Listed(missile.unitName) || definition != null && Listed(definition.unitName);
        }

        internal static bool Blacklisted(WeaponInfo info)
        {
            return info != null && (Listed(info.weaponName) || Listed(info.shortName));
        }

        private static bool Listed(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string plain = Plain(name);
            foreach (string term in Blacklist.Value.Split(','))
            {
                string wanted = Plain(term);
                if (wanted.Length > 0 && plain.Contains(wanted)) return true;
            }
            return false;
        }

        // So that "drop tank" also matches "DropTank" and "Drop-Tank".
        private static string Plain(string name)
        {
            return name.ToLowerInvariant().Replace(" ", "").Replace("-", "").Replace("_", "");
        }

        private static void Add(Shot shot, Aircraft owner)
        {
            if (owner != launcher) shots.Clear();
            else shots.RemoveAll(s => !s.Flying() && s != selected);
            launcher = owner;
            shot.Launched = Time.timeSinceLevelLoad;
            shots.Add(shot);
            Select(shot);
        }

        private static void Select(Shot shot)
        {
            selected = shot;
            latest = shot.Missile;
            roundSim = shot.Sim;
            round = shot.Round;
            roundInfo = shot.Info;
            launchNumber++;
        }

        // The next older munition still in flight, going back round to the newest.
        private static Shot Next()
        {
            int from = shots.IndexOf(selected);
            for (int step = 1; step <= shots.Count; step++)
            {
                Shot shot = shots[((from - step) % shots.Count + shots.Count) % shots.Count];
                if (shot != selected && shot.Flying()) return shot;
            }
            return null;
        }

        private static bool RoundFlying()
        {
            return round != null && roundSim != null && round.active && !round.impacted;
        }

        private static bool Flying()
        {
            return round != null ? RoundFlying() : latest != null && !latest.disabled;
        }

        private static Vector3 ShotPosition()
        {
            if (round == null) return latest.transform.position;
            // The tracer moves every frame, the simulated position only every physics step.
            return round.tracer != null ? round.tracer.transform.position
                : GlobalPositionExtensions.ToLocalPosition(round.position);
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
                if (Watching && GameManager.flightControlsEnabled && Pressed(SwapKey.Value))
                {
                    Shot other = Next();
                    if (other != null) Select(other);
                }
                Follow();
                if (CanWatch())
                {
                    KeepHudHidden();
                    Orbit();
                    DrawMarker();
                }
                else StopWatching();
            }
            catch (Exception e)
            {
                Plugin.Log.LogError(e);
                StopWatching();
                latest = null;
                round = null;
                shots.Clear();
                selected = null;
                shownLaunch = launchNumber;
                impacted = false;
            }
        }

        private void Follow()
        {
            // Once the impact has been shown, move on to anything else still flying.
            if (shownLaunch == launchNumber && impacted && Time.time - impactTime > ImpactSeconds.Value)
            {
                Shot other = Next();
                if (other != null) Select(other);
            }

            if (shownLaunch != launchNumber)
            {
                shownLaunch = launchNumber;
                impacted = false;
                nextStats = 0f;
                if (latest == null && round == null) return;
                launchTime = selected.Launched;
                heading = round != null ? round.velocity.normalized : latest.transform.forward;
                flatHeading = Flatten(heading, flatHeading);
                orbitYaw = 0f;
                orbitPitch = 12f;
                zoom = 1f;
                distanceSet = false;
                // Kept here, as the munition may be gone before we have finished showing its impact.
                blastYield = latest != null ? latest.GetYield() : 0f;
                if (round != null)
                {
                    lastPosition = round.position;
                    size = 6f;
                    title = roundInfo != null ? roundInfo.weaponName : "Shell";
                }
                else
                {
                    lastPosition = GlobalPositionExtensions.GlobalPosition(latest.transform);
                    size = MeasureSize(latest);
                    WeaponInfo info = latest.GetWeaponInfo();
                    title = info != null && !string.IsNullOrEmpty(info.weaponName) ? info.weaponName : latest.unitName;
                }
                rows.Clear();
                targetUnit = null;
            }

            if (impacted || rows.Count == 0 && latest == null && round == null) return;

            if (round != null)
            {
                // After a hit the simulated position is the point of impact.
                lastPosition = RoundFlying() ? GlobalPositionExtensions.ToGlobalPosition(ShotPosition()) : round.position;
                if (RoundFlying())
                {
                    if (round.velocity.sqrMagnitude > 25f) heading = round.velocity.normalized;
                    flatHeading = Flatten(heading, flatHeading);
                    if (Time.unscaledTime >= nextStats)
                    {
                        nextStats = Time.unscaledTime + 0.1f;
                        ReadRoundStats();
                    }
                }
            }
            else if (latest != null)
            {
                lastPosition = GlobalPositionExtensions.GlobalPosition(latest.transform);
                Vector3 velocity = latest.rb != null ? latest.rb.linearVelocity : Vector3.zero;
                if (!latest.disabled)
                {
                    // Fall back to the way it points if there is no usable velocity.
                    Vector3 direction = velocity.sqrMagnitude > 25f ? velocity.normalized : latest.transform.forward;
                    heading = Vector3.Slerp(heading, direction, 1f - Mathf.Exp(-8f * Time.deltaTime));
                    flatHeading = Flatten(heading, flatHeading);
                }
                if (Time.unscaledTime >= nextStats && !latest.disabled)
                {
                    nextStats = Time.unscaledTime + 0.1f;
                    ReadStats(latest, velocity.magnitude);
                }
            }

            if (!Flying())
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
                && FlyingView(cameras) && cameras.followingUnit == mine;
        }

        // The cockpit and the views that look at your own aircraft from outside.
        private static bool FlyingView(CameraStateManager cameras)
        {
            CameraBaseState view = cameras.currentState;
            return view == cameras.cockpitState || view == cameras.orbitState || view == cameras.chaseState
                || view == cameras.TVState || view == cameras.relativeState || view == cameras.freeState;
        }

        private static bool KeyPressed()
        {
            return Pressed(Key.Value);
        }

        private static bool Pressed(KeyboardShortcut shortcut)
        {
            return shortcut.MainKey != KeyCode.None && Input.GetKeyDown(shortcut.MainKey) && Held(shortcut);
        }

        // Not KeyboardShortcut.IsPressed(): that fails while other keys, such as flight controls, are held.
        private static bool KeyHeld()
        {
            return Held(Key.Value);
        }

        private static bool Held(KeyboardShortcut shortcut)
        {
            if (shortcut.MainKey == KeyCode.None || !Input.GetKey(shortcut.MainKey)) return false;
            foreach (KeyCode modifier in shortcut.Modifiers)
                if (!Input.GetKey(modifier)) return false;
            return true;
        }

        private CameraBaseState watchedView;

        private void KeepHudHidden()
        {
            CameraStateManager cameras = SceneSingleton<CameraStateManager>.i;
            if (!Watching)
            {
                Watching = true;
                nextCanvasScan = 0f;
                // Mouse steering is paused so the mouse can move the camera without flying the aircraft.
                savedMouseSteering = PlayerSettings.virtualJoystickEnabled;
                PlayerSettings.virtualJoystickEnabled = false;
            }

            if (Time.unscaledTime >= nextCanvasScan)
            {
                nextCanvasScan = Time.unscaledTime + 0.1f;
                foreach (Canvas canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
                    if (canvas.enabled && canvas != overlay) hidden.Add(canvas);
            }
            foreach (Canvas canvas in hidden)
                if (canvas != null) canvas.enabled = false;

            Camera cockpit = cameras.cockpitCamRender;
            if (cockpit != null && cockpit.enabled)
            {
                cockpit.enabled = false;
                disabledCockpitCamera = cockpit;
            }

            // Changing view resets what the game shows of your aircraft, so apply it again.
            if (cameras.currentState != watchedView)
            {
                watchedView = cameras.currentState;
                exteriorShownOn = null;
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
            if (overlay != null) overlay.enabled = false;
            distanceSet = false;
            if (!Watching) return;
            Watching = false;
            PlayerSettings.virtualJoystickEnabled = savedMouseSteering;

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
            watchedView = null;
        }

        // Same view controls and sensitivity as the game's own external camera; the wheel zooms.
        private void Orbit()
        {
            EaseDistance();
            if (!Cursor.visible && GameManager.playerInput != null)
            {
                float turn = 90f * PlayerSettings.viewSensitivity * Time.unscaledDeltaTime;
                orbitYaw = Mathf.Repeat(orbitYaw + GameManager.playerInput.GetAxis("Pan View") * turn, 360f);
                float tilt = GameManager.playerInput.GetAxis("Tilt View") * turn;
                orbitPitch = Mathf.Clamp(orbitPitch + (PlayerSettings.viewInvertPitch ? -tilt : tilt), -85f, 85f);
            }
            float wheel = Input.GetAxis("Mouse ScrollWheel");
            if (wheel != 0f) zoom = Mathf.Clamp(zoom * Mathf.Exp(-2f * wheel), 0.4f, 25f);
        }

        private static Vector3 Flatten(Vector3 direction, Vector3 fallback)
        {
            Vector3 flat = Vector3.ProjectOnPlane(direction, Vector3.up);
            // Keep the previous one when diving or climbing almost vertically, so the camera does not spin.
            return flat.sqrMagnitude > 0.04f ? flat.normalized : fallback;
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

            Vector3 target, position;
            CameraPose(out target, out position);

            view.position = position;
            view.rotation = Quaternion.LookRotation(target - position, Vector3.up);
            camera.fieldOfView = FieldOfView.Value;
            camera.cullingMask = savedMask & ~(1 << PhysicsLayers.HUD);
        }

        private void CameraPose(out Vector3 target, out Vector3 position)
        {
            // While flying, follow the drawn (interpolated) position of the munition.
            target = !impacted && Flying()
                ? ShotPosition()
                : GlobalPositionExtensions.ToLocalPosition(lastPosition);

            float distance = CameraDistance();
            Quaternion orbit = Quaternion.LookRotation(flatHeading, Vector3.up) * Quaternion.Euler(orbitPitch, orbitYaw, 0f);
            position = target - orbit * Vector3.forward * distance;

            // Stay out of hills and buildings.
            RaycastHit hit;
            if (Physics.Linecast(target + Vector3.up * 1f, position, out hit, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                position = hit.point + hit.normal * 1f;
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

        // Where the camera wants to be, before the player's own zoom.
        private float WantedDistance()
        {
            if (!impacted) return size * 3.5f;
            // Further back so the explosion is in frame; bigger warheads need more room.
            return Mathf.Max(Mathf.Clamp(size * 25f, 80f, 250f),
                Mathf.Clamp(Mathf.Pow(Mathf.Max(0f, blastYield), 0.33f) * 12f, 80f, 6000f));
        }

        // Eases towards the wanted distance. Worked on a logarithmic scale, so going from metres to
        // kilometres looks even all the way.
        private void EaseDistance()
        {
            float wanted = Mathf.Log(WantedDistance());
            if (!distanceSet || !SmoothZoom.Value)
            {
                distanceSet = true;
                easedDistance = wanted;
                easeSpeed = 0f;
            }
            else easedDistance = Mathf.SmoothDamp(easedDistance, wanted, ref easeSpeed, 0.25f, Mathf.Infinity, Time.unscaledDeltaTime);
        }

        private float CameraDistance()
        {
            return Mathf.Exp(easedDistance) * zoom;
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
            targetUnit = null;
            if (UnitRegistry.TryGetUnit(missile.targetID, out target) && target != null)
            {
                targetUnit = target;
                rows.Add(Row("Target", Text(target.definition != null ? target.definition.unitName : target.unitName)));
                rows.Add(Row("To target", UnitConverter.DistanceReading(Vector3.Distance(position, target.transform.position))));
                rows.Add(Row("ETA", TimeToTarget(position, missile.rb != null ? missile.rb.linearVelocity : Vector3.zero, target)));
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
            blastYield = yield;
            if (yield > 0f) rows.Add(Row("Yield", Yield(ListedYield(title, yield))));
            float pierce = missile.GetPierce();
            if (pierce > 0f) rows.Add(Row("Penetration", pierce.ToString("0")));
            rows.Add(Row("Mass", UnitConverter.WeightReading(missile.GetMass())));
        }

        private void ReadRoundStats()
        {
            Vector3 position = ShotPosition();

            rows.Clear();
            rows.Add(Row("Status", "In flight"));

            targetUnit = round.target;
            if (targetUnit != null)
            {
                Unit target = targetUnit;
                rows.Add(Row("Target", Text(target.definition != null ? target.definition.unitName : target.unitName)));
                rows.Add(Row("To target", UnitConverter.DistanceReading(Vector3.Distance(position, target.transform.position))));
                rows.Add(Row("ETA", TimeToTarget(position, round.velocity, target)));
            }
            else
            {
                rows.Add(Row("Target", "None"));
                rows.Add(Row("To target", "-"));
                rows.Add(Row("ETA", "-"));
            }

            rows.Add(Row("Speed", UnitConverter.SpeedReading(round.velocity.magnitude)));
            rows.Add(Row("Altitude", UnitConverter.AltitudeReading(GlobalPositionExtensions.ToGlobalPosition(position).y)));
            if (launcher != null)
                rows.Add(Row("From you", UnitConverter.DistanceReading(Vector3.Distance(position, launcher.transform.position))));
            rows.Add(Row("Flight time", (Time.timeSinceLevelLoad - launchTime).ToString("0.0") + " s"));
            if (roundInfo != null)
            {
                if (roundInfo.pierceDamage > 0f) rows.Add(Row("Penetration", roundInfo.pierceDamage.ToString("0")));
                if (roundInfo.massPerRound > 0f) rows.Add(Row("Mass", UnitConverter.WeightReading(roundInfo.massPerRound)));
            }
        }

        // Distance divided by how fast the gap is closing right now, so it is an estimate
        // that changes as the munition speeds up, slows down or turns.
        private static string TimeToTarget(Vector3 position, Vector3 own, Unit target)
        {
            Vector3 gap = target.transform.position - position;
            Vector3 theirs = target.rb != null ? target.rb.linearVelocity : Vector3.zero;
            float closing = Vector3.Dot(own - theirs, gap.normalized);
            if (closing < 1f) return "-";

            float seconds = gap.magnitude / closing;
            if (seconds > 600f) return "-";
            return seconds.ToString("0.0") + " s";
        }

        // Modded weapons whose reported yield differs from the one their author lists, in kilograms.
        private static float ListedYield(string weapon, float reported)
        {
            // Aryx's Weaponry Pack: GSB-N Repentance is listed as 3 Mt but reports 300 kt.
            if (weapon != null && weapon.IndexOf("Repentance", StringComparison.OrdinalIgnoreCase) >= 0) return 3e9f;
            return reported;
        }

        // The yield is in kilograms. The game's own reading only switches to kt from 10 kt upwards.
        private static string Yield(float kilograms)
        {
            if (kilograms >= 1e9f) return (kilograms / 1e9f).ToString("0.#") + "Mt";
            if (kilograms >= 1e6f) return (kilograms / 1e6f).ToString("0.#") + "kt";
            return UnitConverter.YieldReading(kilograms);
        }

        private static string Text(string value)
        {
            return string.IsNullOrEmpty(value) ? "-" : value;
        }

        // Same green as the flight HUD symbols.
        private static Color HudColour()
        {
            FlightHud hud = SceneSingleton<FlightHud>.i;
            Color colour = hud != null && hud.waterline != null
                ? hud.waterline.color
                : new Color(PlayerSettings.hudColorR / 255f, PlayerSettings.hudColorG / 255f, PlayerSettings.hudColorB / 255f);
            colour.a = 1f;
            return colour;
        }

        private void BuildMarker()
        {
            var root = new GameObject("NOMunitionCam HUD", typeof(RectTransform));
            root.transform.SetParent(transform, false);
            overlay = root.AddComponent<Canvas>();
            overlay.renderMode = RenderMode.ScreenSpaceOverlay;
            overlay.sortingOrder = 30000;

            edges = NewBox();
            targetEdges = NewBox();
            ownEdges = NewBox();
            readingsText = NewText(TextAlignmentOptions.Left, new Vector2(0f, 0.5f));
            rangeText = NewText(TextAlignmentOptions.Top, new Vector2(0.5f, 1f));
            ownRangeText = NewText(TextAlignmentOptions.Top, new Vector2(0.5f, 1f));
        }

        private RectTransform[] NewBox()
        {
            var box = new RectTransform[4];
            for (int i = 0; i < box.Length; i++)
            {
                var edge = new GameObject("Edge", typeof(RectTransform)).AddComponent<Image>();
                edge.raycastTarget = false;
                box[i] = Centred(edge.rectTransform, new Vector2(0.5f, 0.5f));
            }
            return box;
        }

        private static void DrawBox(RectTransform[] edges, Vector2 centre, float size, float thick, Color colour)
        {
            float half = size * 0.5f;
            Place(edges[0], centre.x, centre.y + half, size + thick, thick);
            Place(edges[1], centre.x, centre.y - half, size + thick, thick);
            Place(edges[2], centre.x - half, centre.y, thick, size);
            Place(edges[3], centre.x + half, centre.y, thick, size);
            foreach (RectTransform edge in edges)
                edge.GetComponent<Image>().color = colour;
        }

        // Red box on the target (blue if friendly, grey if neutral), pinned to the edge of the screen when it is out of view.
        private void DrawTarget(float s, float thick)
        {
            GlobalPosition known = default(GlobalPosition);
            bool show = ShowTargetBox.Value && targetUnit != null && launcher != null && launcher.NetworkHQ != null;
            bool neutral = show && targetUnit.NetworkHQ == null;
            // Neutral units are not tracked, so use where they are. For others, only where your side
            // believes they are, the same as the game's own markers.
            if (neutral) known = GlobalPositionExtensions.GlobalPosition(targetUnit.transform);
            else if (show) show = launcher.NetworkHQ.TryGetKnownPosition(targetUnit, out known);
            foreach (RectTransform edge in targetEdges)
                edge.gameObject.SetActive(show);
            rangeText.gameObject.SetActive(show);
            if (!show) return;

            float box = 44f * s;
            Vector2 at = ScreenPlace(GlobalPositionExtensions.ToLocalPosition(known), box);

            bool friendly = targetUnit.NetworkHQ == launcher.NetworkHQ;
            Color mark = neutral ? new Color(0.65f, 0.65f, 0.65f, 1f)
                : friendly ? new Color(0.2f, 0.55f, 1f, 1f) : new Color(1f, 0.15f, 0.1f, 1f);
            DrawBox(targetEdges, at, box, thick, mark);
            SetText(rangeText, Value("To target") ?? "", 20f * s, mark, at.x, at.y - box * 0.5f - 4f * s, 400f * s, 28f * s);
        }

        // Where a point in the world falls on screen, measured from the centre and kept on screen.
        private Vector2 ScreenPlace(Vector3 point, float box)
        {
            Vector3 centre, position;
            CameraPose(out centre, out position);
            Vector3 local = Quaternion.Inverse(Quaternion.LookRotation(centre - position, Vector3.up)) * (point - position);

            float angle = Mathf.Tan(FieldOfView.Value * 0.5f * Mathf.Deg2Rad);
            float focal = Screen.height * 0.5f / angle;
            var limit = new Vector2(Screen.width * 0.5f - box, Screen.height * 0.5f - box * 1.5f);
            var at = new Vector2(local.x, local.y) * (focal / Mathf.Max(Mathf.Abs(local.z), 0.01f));
            bool behind = local.z <= 0f;
            if (behind && at.sqrMagnitude < 1f) at = Vector2.down;
            float over = Mathf.Max(Mathf.Abs(at.x) / limit.x, Mathf.Abs(at.y) / limit.y);
            if (behind || over > 1f) at /= Mathf.Max(over, 0.0001f);
            return at;
        }

        // Purple box on your own aircraft, with how far the munition is from it.
        private void DrawAircraft(float s, float thick)
        {
            bool show = ShowAircraftBox.Value && launcher != null;
            foreach (RectTransform edge in ownEdges)
                edge.gameObject.SetActive(show);
            ownRangeText.gameObject.SetActive(show);
            if (!show) return;

            Vector3 centre, position;
            CameraPose(out centre, out position);
            float box = 44f * s;
            Vector2 at = ScreenPlace(launcher.transform.position, box);
            var purple = new Color(0.72f, 0.35f, 1f, 1f);
            DrawBox(ownEdges, at, box, thick, purple);
            // Follows the "From you" stat setting, as the target's distance follows "To target".
            string distance = ShowStat["From you"].Value
                ? UnitConverter.DistanceReading(Vector3.Distance(centre, launcher.transform.position)) : "";
            SetText(ownRangeText, distance, 20f * s, purple, at.x, at.y - box * 0.5f - 4f * s, 400f * s, 28f * s);
        }

        private RectTransform Centred(RectTransform rect, Vector2 pivot)
        {
            rect.SetParent(overlay.transform, false);
            rect.anchorMin = rect.anchorMax = new Vector2(0.5f, 0.5f);
            rect.pivot = pivot;
            return rect;
        }

        private TextMeshProUGUI NewText(TextAlignmentOptions alignment, Vector2 pivot)
        {
            var text = new GameObject("Text", typeof(RectTransform)).AddComponent<TextMeshProUGUI>();
            Centred(text.rectTransform, pivot);
            text.alignment = alignment;
            text.textWrappingMode = TextWrappingModes.NoWrap;
            text.overflowMode = TextOverflowModes.Overflow;
            text.richText = false;
            text.raycastTarget = false;
            return text;
        }

        // Use the font and text material of the game's own target readout.
        private void CopyHudFont(TextMeshProUGUI text)
        {
            CombatHUD hud = SceneSingleton<CombatHUD>.i;
            if (hud == null) return;
            TextMeshProUGUI source = HudTargetInfo(hud);
            if (source == null || source.font == null || text.font == source.font) return;
            text.font = source.font;
            text.fontSharedMaterial = source.fontSharedMaterial;
            text.fontStyle = source.fontStyle;
        }

        private static readonly AccessTools.FieldRef<CombatHUD, TextMeshProUGUI> HudTargetInfo =
            AccessTools.FieldRefAccess<CombatHUD, TextMeshProUGUI>("targetInfo");

        private string Value(string stat)
        {
            if (!ShowStat[stat].Value) return null;
            if (stat == "Name") return title;
            foreach (KeyValuePair<string, string> row in rows)
                // ETA stays on the list as "-"; other readings with nothing to show are left out.
                if (row.Key == stat) return row.Value == "-" && stat != "ETA" ? null : row.Value;
            return null;
        }

        // A HUD marker around the munition with readings to the right, and a red one on its target.
        private void DrawMarker()
        {
            if (overlay == null) BuildMarker();
            overlay.enabled = true;

            float s = Screen.height / 1080f;
            Color colour = HudColour();

            // The camera looks straight at the munition, so the box sits in the middle and grows as you zoom in.
            float angle = Mathf.Tan(FieldOfView.Value * 0.5f * Mathf.Deg2Rad);
            float box = Mathf.Clamp(size * 1.1f / (CameraDistance() * angle) * Screen.height * 0.5f, 48f * s, 360f * s);
            float half = box * 0.5f, thick = Mathf.Max(1f, Mathf.Round(2f * s)), gap = 8f * s;
            DrawBox(edges, Vector2.zero, box, thick, colour);
            foreach (RectTransform edge in edges)
                edge.gameObject.SetActive(ShowMunitionBox.Value);

            var lines = new List<string>();
            for (int i = 0; i < Readings.GetLength(0); i++)
            {
                string value = Value(Readings[i, 0]);
                if (value == null) continue;
                lines.Add(Readings[i, 1] + value);
            }

            SetText(readingsText, ShowPanel.Value ? string.Join("\n", lines.ToArray()) : "", 18f * s, colour, half + gap * 1.5f, 0f, 400f * s, 300f * s);
            DrawAircraft(s, thick);
            DrawTarget(s, thick);
        }

        private static void Place(RectTransform rect, float x, float y, float width, float height)
        {
            rect.anchoredPosition = new Vector2(x, y);
            rect.sizeDelta = new Vector2(width, height);
        }

        private void SetText(TextMeshProUGUI text, string value, float fontSize, Color colour, float x, float y, float width, float height)
        {
            CopyHudFont(text);
            text.fontSize = fontSize;
            text.color = colour;
            text.text = value;
            Place(text.rectTransform, x, y, width, height);
        }
    }
}
