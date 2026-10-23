using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using VirtualDesktop.FaceTracking.Rings;

namespace VirtualDesktop.FaceTracking
{
    /// <summary>
    /// Fusion fork (nov-ash's VRCFaceTracking fork, docs/fusion/FOUNDATION.md): copies the face state out of shared
    /// memory as soon as the Streamer signals, stamps it with the arrival time, and publishes every copy raw (70 Meta
    /// weights, confidences, validity flags, eye poses) to the tracking ring for the fusion pipeline and the recorder.
    /// What the module hands VRCFaceTracking is the stock mapping, now read from that one copy.
    /// </summary>
    public unsafe partial class TrackingModule
    {
        #region Fusion constants
        public const string TrackingRingName = "Tracking";
        public const uint TrackingPayloadSchema = 1;
        public const int TrackingSlots = 256;           // ~2.8 s at the Streamer's ~90 Hz
        public const int TrackingPayloadBytes = 356;
        private const string OptionsFileName = "fusion-options.json";
        private const int CopyAttempts = 3;
        private static readonly TimeSpan StatsEvery = TimeSpan.FromMinutes(10);
        #endregion

        /// <summary> Slot flags of the tracking ring (payload schema 1). </summary>
        [Flags]
        public enum TrackingFlags : uint
        {
            Timeout = 1,        // the 50 ms wait timed out: no signal, payload is the shared memory as it stands
            NewFace = 2,        // expression weights differ from the previous slot's
            TornRetried = 4,    // two copies differed (the Streamer was writing); copied again
            Unstable = 8,       // still differing after the last attempt
            Replay = 16,        // from a recording being replayed (TrackingModule.Replay.cs), not live
        }

        /// <summary> fusion-options.json next to the DLL. Defaults keep the stock behaviour. </summary>
        private sealed class FusionOptions
        {
            public bool WriteTrackingRing { get; set; } = true;
            /// <summary> Update eye openness, lids and brows whenever the face is tracked, also while the eye-following
            /// blendshapes are flagged invalid (RealWhyKnot's fork, d1862b2). </summary>
            public bool EyelidFix { get; set; }
            /// <summary> Gaze only when eye tracking is enabled and an eye is valid: stock reads
            /// <c>_eyeAvailable &amp;&amp; LeftEyeIsValid || RightEyeIsValid</c>. </summary>
            public bool EyeValidPrecedenceFix { get; set; }
            /// <summary> Take the face from the tracking replay ring while a recording is replayed into it. </summary>
            public bool AllowReplay { get; set; } = true;
        }

        #region Fusion fields
        private FusionOptions _options = new FusionOptions();
        private RingWriter _ring;
        private readonly byte[] _payload = new byte[TrackingPayloadBytes];
        private readonly float[] _previousWeights = new float[FaceState.ExpressionCount];
        private bool _hasPrevious;
        private long _slots, _timeouts, _newFaces, _torn, _unstable, _statsSince, _statsLogged;
        #endregion

        private void InitializeFusion()
        {
            _options = LoadOptions();
            Logger.LogInformation("[VirtualDesktop] Fusion fork: tracking ring {Ring}, eyelid fix {Eyelid}, eye-valid precedence fix {Precedence}",
                _options.WriteTrackingRing ? RingLayout.MapName(TrackingRingName) : "off", _options.EyelidFix, _options.EyeValidPrecedenceFix);

            _statsSince = _statsLogged = Stopwatch.GetTimestamp();
            if (!_options.WriteTrackingRing)
            {
                return;
            }

            try
            {
                _ring = new RingWriter(TrackingRingName, RingKind.Tracking, TrackingSlots, TrackingPayloadBytes, TrackingPayloadSchema);
            }
            catch (Exception ex)
            {
                // The module keeps working for VRCFaceTracking without the ring.
                Logger.LogWarning("[VirtualDesktop] Fusion fork: no tracking ring ({Message})", ex.Message);
                _ring = null;
            }
        }

        private FusionOptions LoadOptions()
        {
            var path = Path.Combine(Path.GetDirectoryName(GetType().Assembly.Location) ?? ".", OptionsFileName);
            var json = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
                WriteIndented = true,
            };
            try
            {
                if (File.Exists(path))
                {
                    return JsonSerializer.Deserialize<FusionOptions>(File.ReadAllText(path), json) ?? new FusionOptions();
                }

                // Write the defaults once, so the switches can be found next to the DLL.
                var defaults = new FusionOptions();
                File.WriteAllText(path, JsonSerializer.Serialize(defaults, json));
                return defaults;
            }
            catch (Exception ex)
            {
                Logger.LogWarning("[VirtualDesktop] Fusion fork: could not read {Path} ({Message}); using defaults", path, ex.Message);
                return new FusionOptions();
            }
        }

        /// <summary>
        /// Copies the whole face state twice and compares: the Streamer writes the file without a sequence counter, so a
        /// difference is the only sign of a frame rewritten mid-copy.
        /// </summary>
        private uint CopyFaceState(FaceState* copy)
        {
            var size = sizeof(FaceState);
            uint flags = 0;
            *copy = *_faceState;
            for (var attempt = 0; attempt < CopyAttempts; attempt++)
            {
                var again = *_faceState;
                if (new ReadOnlySpan<byte>(copy, size).SequenceEqual(new ReadOnlySpan<byte>(&again, size)))
                {
                    return flags;
                }

                flags |= (uint)TrackingFlags.TornRetried;
                *copy = again;
            }

            return flags | (uint)TrackingFlags.Unstable;
        }

        /// <summary> Writes one tracking ring slot for this copy (payload schema 1, docs/fusion/FOUNDATION.md 3). </summary>
        private void PublishFrame(FaceState* state, long tick, uint flags)
        {
            var weights = state->ExpressionWeights;
            var changed = !_hasPrevious;
            for (var i = 0; i < FaceState.ExpressionCount; i++)
            {
                if (weights[i] != _previousWeights[i])
                {
                    changed = true;
                }
                _previousWeights[i] = weights[i];
            }
            _hasPrevious = true;
            if (changed)
            {
                flags |= (uint)TrackingFlags.NewFace;
            }

            CountSlot(tick, flags);
            if (_ring == null)
            {
                return;
            }

            _payload[0] = state->FaceFlags;
            _payload[1] = state->IsEyeFollowingBlendshapesValid ? (byte)1 : (byte)0;
            _payload[2] = state->LeftEyeIsValid ? (byte)1 : (byte)0;
            _payload[3] = state->RightEyeIsValid ? (byte)1 : (byte)0;
            var f = MemoryMarshal.Cast<byte, float>(_payload.AsSpan(4));
            var o = 0;
            for (var i = 0; i < FaceState.ExpressionCount; i++)
            {
                f[o++] = weights[i];
            }
            f[o++] = state->ExpressionConfidences[0];
            f[o++] = state->ExpressionConfidences[1];
            o = WritePose(f, o, state->LeftEyePose);
            o = WritePose(f, o, state->RightEyePose);
            f[o++] = state->LeftEyeConfidence;
            f[o] = state->RightEyeConfidence;
            _ring.Write(tick, flags, _payload);
        }

        /// <summary> A wait timed out: publish the shared memory as it stands, flagged, so readers see the gap. </summary>
        private void PublishTimeout()
        {
            if (_faceState == null)
            {
                return;
            }

            var tick = Stopwatch.GetTimestamp();
            FaceState state;
            var flags = CopyFaceState(&state) | (uint)TrackingFlags.Timeout;
            PublishFrame(&state, tick, flags);
        }

        private static int WritePose(Span<float> f, int o, Pose pose)
        {
            f[o++] = pose.Orientation.X;
            f[o++] = pose.Orientation.Y;
            f[o++] = pose.Orientation.Z;
            f[o++] = pose.Orientation.W;
            f[o++] = pose.Position.X;
            f[o++] = pose.Position.Y;
            f[o++] = pose.Position.Z;
            return o;
        }

        private bool EyePoseValid(FaceState* state) => _options.EyeValidPrecedenceFix
            ? _eyeAvailable && (state->LeftEyeIsValid || state->RightEyeIsValid)
            : _eyeAvailable && state->LeftEyeIsValid || state->RightEyeIsValid;

        private bool EyeExpressionsValid(FaceState* state) =>
            _eyeAvailable && (state->IsEyeFollowingBlendshapesValid || _options.EyelidFix && (state->FaceFlags & 0b0001) != 0);

        private void CountSlot(long tick, uint flags)
        {
            _slots++;
            if ((flags & (uint)TrackingFlags.Timeout) != 0) _timeouts++;
            if ((flags & (uint)TrackingFlags.NewFace) != 0) _newFaces++;
            if ((flags & (uint)TrackingFlags.TornRetried) != 0) _torn++;
            if ((flags & (uint)TrackingFlags.Unstable) != 0) _unstable++;
            if (tick - _statsLogged >= (long)(StatsEvery.TotalSeconds * Stopwatch.Frequency))
            {
                LogStats(tick);
            }
        }

        private void LogStats(long tick)
        {
            var seconds = (tick - _statsSince) / (double)Stopwatch.Frequency;
            if (seconds <= 0 || _slots == 0)
            {
                return;
            }

            Logger.LogInformation("[VirtualDesktop] Fusion fork: {Slots} slots in {Seconds:N0} s ({Rate:N1} Hz), new face {Faces:N1} Hz, " +
                                  "timeouts {Timeouts}, torn copies {Torn} (unstable {Unstable})",
                _slots, seconds, _slots / seconds, _newFaces / seconds, _timeouts, _torn, _unstable);
            _slots = _timeouts = _newFaces = _torn = _unstable = 0;
            _statsSince = _statsLogged = tick;
        }

        private void TeardownFusion()
        {
            if (_replay != null)
            {
                StopReplay("stopped by teardown");
            }
            LogStats(Stopwatch.GetTimestamp());
            _ring?.Dispose();
            _ring = null;
            _hasPrevious = false;
        }
    }
}
