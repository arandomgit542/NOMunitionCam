[README.txt](https://github.com/user-attachments/files/36770444/README.txt)
NOMunitionCam 1.3.0
Munition camera for Nuclear Option 0.35

WHAT IT DOES
Hold J in the cockpit (or press it, in toggle mode) to watch the last missile, rocket or bomb you fired, full screen.
The HUD is hidden while you watch and a stats panel is shown in the bottom left.
The camera stays on the impact for a few seconds. Release J to return to the cockpit. In toggle mode, press J again,
or it returns by itself after the impact.
Your aircraft keeps flying while you watch, so keep an eye on your height.
Gun rounds are not followed.
ETA is an estimate from the current closing speed. It shows - without a target
or when the munition is not getting closer.

INSTALL
1. Install BepInEx 5 (64-bit) into the Nuclear Option folder and run the game once.
2. Copy this folder into Nuclear Option\BepInEx\plugins.

SETTINGS
Run the game once, then edit BepInEx/config/nomunitioncam.cfg or use ingame settings menu provided by BepInEx
  WatchKey      watch key (default J)
  ToggleMode    true = press to switch on and off, false = hold (default false)
  Opacity       stats panel background, 0 to 1 (default 0.5)
  ShowPanel     false = no stats panel (default true)
  [Stats]       one true/false line for each stat: Name, Status, Seeker, Target,
                To target, ETA, Speed, Altitude, From you, Flight time,
                Warhead, Penetration, Mass (all true by default)
  ImpactSeconds time spent on the impact (default 1)
  FieldOfView   camera field of view (default 60)

UPDATING
Replace the old DLL. Your saved settings are kept, so new defaults do not apply.
To get them, delete BepInEx/config/nomunitioncam.cfg and run the game once.

UNINSTALL
Delete BepInEx/plugins/NOMunitionCam
