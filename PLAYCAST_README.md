# Boss Room: Playcast highlight-reel playable

This is Unity's Boss Room sample (v2.5.0, Unity 2022.3.22f1, Unity Companion License) converted into a
~4 minute Playcast Unlimited Playable, following the Playcast Playables connector's Unity and
highlight-reel playbooks.

## What the player gets

| Time | What happens |
|---|---|
| 0:00 | Launch skips every menu: a local single-player session hosts itself on 127.0.0.1. |
| ~0:03 | Hero pick: one tap on Tank, Archer, Mage or Rogue. It auto-picks the Archer after 6 s. |
| ~0:05 | **Beat 1, Ambush.** The hero lands at the dungeon entrance with imps already charging: 3 waves. |
| ~1:00 | **Beat 2, Overcharged.** Double damage, half cooldowns, +50 % speed. Cut through the forced-open gate into a bigger horde: 3 waves. |
| ~2:10 | **Beat 3, the Imp Boss.** Boss HP is raised from 500 to 2600 so it's a real fight, with reinforcements at half health. The killing blow plays in slow motion. |
| ~3:15 | Payoff: BOSS DEFEATED, then an end card showing clear time, imps destroyed, a CTA and Play Again. |

- **Session cap:** 4:00. If time runs out, the end card still shows.
- **Second Wind:** a heal at 30 % HP. Player damage is scaled to 0.6, so the reel never ends in a fail screen.
- **Host events:** REEL_EVENT lines, Android log tag `REEL`:
  - session_start
  - hero_pick
  - first_input
  - beat name=ambush, overcharged, boss
  - wave
  - kill
  - reinforcements
  - second_wind
  - cleared
  - session_end
  - cta_click
  - replay

## What changed in the game

- **New, `Assets/Playcast/`:**
  - `Runtime/PlaycastPlayable.cs`: the connector wrapper, v0.4.
  - `Runtime/BossRoomReel.cs`: the director. It creates itself at startup, so no scene edits.
  - `Runtime/ReelRecorder.cs`: preview-video capture, desktop only.
  - `Editor/PlaycastBuild.cs`: command-line builds.
- **Two small hooks in Boss Room code:**
  - `ServerCharSelectState.EndLobbyDelaySeconds`: the lobby countdown, 3 s → 0.25 s.
  - `ServerCharacter.PlayerDamageScale`.

## Build

The cloud route is `.github/workflows/playcast-reel.yml`, which uses GameCI. It needs the repo secrets
`UNITY_EMAIL`, `UNITY_PASSWORD` and `UNITY_SERIAL` (a Unity Pro seat). After that, either:
- Actions → *Playcast reel build* → Run workflow, or
- push to main.

Outputs are workflow artifacts:
- `BossRoom-HighlightReel-x86_64-apk`
- `BossRoom-HighlightReel-linux-recorder`

To build locally (Unity 2022.3.22f1 with Android Build Support):

```
Unity -batchmode -quit -projectPath . -buildTarget Android -executeMethod Playcast.Editor.PlaycastBuild.BuildAndroid
Unity -batchmode -quit -projectPath . -buildTarget StandaloneLinux64 -executeMethod Playcast.Editor.PlaycastBuild.BuildLinuxRecorder
```

The APK targets x86_64 only, using IL2CPP. Other settings: minSdk 24, landscape, ASTC, a single APK.
- **INTERNET permission:** kept, because Android needs it to open the local loopback socket the game hosts on.
- **No outside server:** no Unity Gaming Services sign-in is needed. The menu that would try it is skipped.

## Preview video

```
xvfb-run -s "-screen 0 1920x1080x24" ./BossRoomReel.x86_64 -screen-width 1920 -screen-height 1080 \
  -screen-fullscreen 0 -force-glcore -playcast-record /tmp/reel
```

This writes 30 fps JPEG frames plus a float WAV, played by the autoplay bot (Archer). Encode the result with ffmpeg.
