using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using VirtualDesktop.FaceTracking.Rings;

namespace VirtualDesktop.FaceTracking
{
    /// <summary>
    /// Fusion fork, live replay (docs/fusion/FOUNDATION.md component 8): while tools/fusion/replay_live.py plays a
    /// recording into the tracking replay ring, the module takes its face states from there instead of Virtual Desktop's
    /// shared memory, and runs each through the same code as a live one. It is published to the tracking ring, flagged
    /// <see cref="TrackingFlags.Replay"/>, and mapped for VRCFaceTracking, or for a timeout slot only published. So the app, the
    /// recorder and the avatar re-perform the session. A replay starts when the ring has a live writer and ends when the
    /// writer stops. AllowReplay=false in fusion-options.json turns it off.
    /// </summary>
    public unsafe partial class TrackingModule
    {
        #region Replay constants
        public const string ReplayRingName = "TrackingReplay";
        public const string ReplayEventName = @"Local\VRCFT.Fusion.TrackingReplay.Event";   // set by the player after each slot
        private static readonly TimeSpan ReplayCheckEvery = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan ReplayStaleAfter = TimeSpan.FromSeconds(1);
        #endregion

        #region Replay fields
        private RingReader _replay;
        private EventWaitHandle _replayEvent;
        private RingSlotHandler _replayHandler;
        private long _nextReplayCheck, _replaySlots;
        #endregion

        /// <summary> Whether a replay is playing; opens the replay ring when its writer appears and drops it when it stops. </summary>
        private bool Replaying()
        {
            if (!_options.AllowReplay)
            {
                return false;
            }

            var now = Stopwatch.GetTimestamp();
            if (_replay != null)
            {
                if (_replay.WriterAlive(now, ReplayStaleAfter))
                {
                    return true;
                }

                StopReplay("ended");
                return false;
            }

            if (now < _nextReplayCheck)
            {
                return false;
            }

            _nextReplayCheck = now + (long)(ReplayCheckEvery.TotalSeconds * Stopwatch.Frequency);
            var ring = RingReader.TryOpen(ReplayRingName);
            if (ring == null)
            {
                return false;
            }

            if (!ring.IsValid || ring.Kind != RingKind.TrackingReplay || ring.PayloadSchema != TrackingPayloadSchema ||
                ring.MaxPayloadBytes < TrackingPayloadBytes || !ring.WriterAlive(now, ReplayStaleAfter))
            {
                ring.Dispose();   // a ring left behind by a finished player, or not ours
                return false;
            }

            _replay = ring;
            EventWaitHandle.TryOpenExisting(ReplayEventName, out _replayEvent);
            _replaySlots = 0;
            _hasPrevious = false;
            Logger.LogInformation("[VirtualDesktop] Fusion fork: replaying {Ring} (player pid {Pid}); Virtual Desktop's data is ignored until it ends",
                ring.Name, ring.WriterProcessId);
            return true;
        }

        private void StopReplay(string why)
        {
            Logger.LogInformation("[VirtualDesktop] Fusion fork: replay {Why} after {Slots} slots ({Dropped} dropped); back to Virtual Desktop",
                why, _replaySlots, _replay?.Dropped ?? 0);
            _replay?.Dispose();
            _replay = null;
            _replayEvent?.Dispose();
            _replayEvent = null;
            _hasPrevious = false;
            _nextReplayCheck = Stopwatch.GetTimestamp() + (long)(ReplayCheckEvery.TotalSeconds * Stopwatch.Frequency);
        }

        /// <summary> Every replayed slot since the last update, in order, each handled as if Virtual Desktop had just sent it. </summary>
        private void UpdateFromReplay()
        {
            if (_replayEvent != null)
            {
                _replayEvent.WaitOne(50);
            }
            else
            {
                Thread.Sleep(5);
            }

            _replayHandler ??= ApplyReplaySlot;
            _replay.Poll(_replayHandler);
        }

        private void ApplyReplaySlot(in RingSlot slot, ReadOnlySpan<byte> payload)
        {
            if (payload.Length < TrackingPayloadBytes)
            {
                return;
            }

            FaceState state;
            ReadPayload(payload, &state);
            const uint kept = (uint)(TrackingFlags.Timeout | TrackingFlags.TornRetried | TrackingFlags.Unstable);
            var flags = (slot.Flags & kept) | (uint)TrackingFlags.Replay;
            PublishFrame(&state, Stopwatch.GetTimestamp(), flags);
            _replaySlots++;

            if ((slot.Flags & (uint)TrackingFlags.Timeout) == 0)
            {
                UpdateTracking(&state);
            }
            else
            {
                // A timeout in the original: VRCFaceTracking got no new data then either.
                IsTracking = state.LeftEyeIsValid || state.RightEyeIsValid || state.IsEyeFollowingBlendshapesValid || (state.FaceFlags & 0b0001) != 0;
            }
        }

        /// <summary> The inverse of PublishFrame's payload (schema 1). </summary>
        private static void ReadPayload(ReadOnlySpan<byte> payload, FaceState* state)
        {
            *state = FaceState.Identity;
            state->FaceFlags = payload[0];
            state->IsEyeFollowingBlendshapesValid = payload[1] != 0;
            state->LeftEyeIsValid = payload[2] != 0;
            state->RightEyeIsValid = payload[3] != 0;
            var f = MemoryMarshal.Cast<byte, float>(payload.Slice(4, TrackingPayloadBytes - 4));
            var o = 0;
            for (var i = 0; i < FaceState.ExpressionCount; i++)
            {
                state->ExpressionWeights[i] = f[o++];
            }
            state->ExpressionConfidences[0] = f[o++];
            state->ExpressionConfidences[1] = f[o++];
            state->LeftEyePose = ReadPose(f, ref o);
            state->RightEyePose = ReadPose(f, ref o);
            state->LeftEyeConfidence = f[o++];
            state->RightEyeConfidence = f[o];
        }

        private static Pose ReadPose(ReadOnlySpan<float> f, ref int o)
        {
            var pose = new Pose();
            pose.Orientation.X = f[o++];
            pose.Orientation.Y = f[o++];
            pose.Orientation.Z = f[o++];
            pose.Orientation.W = f[o++];
            pose.Position.X = f[o++];
            pose.Position.Y = f[o++];
            pose.Position.Z = f[o++];
            return pose;
        }
    }
}
