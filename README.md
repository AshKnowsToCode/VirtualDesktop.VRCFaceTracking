# VirtualDesktop.VRCFaceTracking
VRCFaceTracking module for Virtual Desktop

## Fusion fork (nov-ash)

Branch `fusion`: the stock module plus what nov-ash's VRCFaceTracking fork needs for its audio + tracking fusion test
build (plan in that repo, `docs/fusion/FOUNDATION.md`). MIT licensed, like upstream.

- Copies the whole `FaceState` out of shared memory right after `VirtualDesktop.BodyStateEvent`, copies it again and
  compares (the Streamer writes without a sequence counter), and stamps the arrival with `Stopwatch` (QPC). The stock
  mapping to Unified Expressions then reads that one copy instead of the live shared memory.
- Publishes every copy raw to the shared-memory ring `Local\VRCFT.Fusion.Tracking.v1` (70 Meta weights, both face
  confidences, validity flags, eye poses and confidences; one slot per signal and per 50 ms timeout). Layout in
  `Rings/SharedRing.cs`, a copy of the fork's `VRCFaceTracking.Core/Fusion/Rings/SharedRing.cs`.
- Own module id (`a84a29ae-...`, name "Virtual Desktop (Fusion)"), so the module store never replaces it; the display
  name the module reports stays "Virtual Desktop" (calibration priors are keyed by it). Replace the stock module with
  it, never run both: `install-fusion.ps1` installs into the fusion build only and moves the stock one aside.
- Live replay (`TrackingModule.Replay.cs`): while the fork's `tools/fusion/replay_live.py` plays a recording into
  `Local\VRCFT.Fusion.TrackingReplay.v1`, the module takes its face states from there instead of the Streamer, through
  the same publish and mapping code, and flags the slots it publishes `Replay` (16). It goes back to the Streamer about a
  second after the player stops.
- `fusion-options.json` next to the DLL (written with defaults on first start), all off by default except the ring and
  replay: `EyelidFix` (lids and brows update whenever the face is tracked, from RealWhyKnot's fork d1862b2),
  `EyeValidPrecedenceFix` (stock reads `_eyeAvailable && LeftEyeIsValid || RightEyeIsValid`) and `AllowReplay`.
- Builds against the bundled stock Core (`3rdParty\VRCFaceTracking.Core.dll`), so it still runs on stock VRCFaceTracking.
