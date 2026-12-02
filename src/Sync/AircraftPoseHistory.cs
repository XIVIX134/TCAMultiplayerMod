using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Sync
{
    internal struct PoseHistorySample
    {
        public double HostTime;
        public double PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float VelX, VelY, VelZ;
    }

    /// <summary>
    /// Host-side bounded pose history ring buffer for lag-compensated gun hit detection.
    /// Stores absolute double-precision coordinates so FloatingOrigin shifts never corrupt history.
    /// Pure C# (zero Unity dependency) so all rewind/clamping math is directly unit-testable.
    /// </summary>
    internal sealed class AircraftPoseHistory
    {
        internal const int CapacityPerActor = 48; // ~0.80 s at 60 Hz
        internal const double MaxWireLagSeconds = 0.28;
        internal const double MaxVisualRewindSeconds = 0.24;
        internal const double MaxTotalRewindSeconds = 0.32;
        internal const double BroadphaseRadiusMeters = 28.0;
        private const double MaxBackwardClampAge = 0.20;

        private sealed class Track
        {
            internal readonly PoseHistorySample[] Samples = new PoseHistorySample[CapacityPerActor];
            internal uint Life;
            internal int Head;
            internal int Count;
        }

        private readonly Dictionary<ulong, Track> _tracks = new Dictionary<ulong, Track>(16);
        internal int TrackCount => _tracks.Count;

        internal void Clear() => _tracks.Clear();
        internal void Remove(ulong objectId) => _tracks.Remove(objectId);

        internal void Record(
            ulong objectId,
            uint life,
            double hostTime,
            double posX, double posY, double posZ,
            float rotX, float rotY, float rotZ, float rotW,
            float velX, float velY, float velZ)
        {
            if (objectId == 0 || !IsFinite(hostTime) || hostTime < 0.0
                || !IsFinite(posX) || !IsFinite(posY) || !IsFinite(posZ)
                || !IsFinite(rotX) || !IsFinite(rotY) || !IsFinite(rotZ) || !IsFinite(rotW)
                || !IsFinite(velX) || !IsFinite(velY) || !IsFinite(velZ))
                return;

            double qSq = (double)rotX * rotX + (double)rotY * rotY + (double)rotZ * rotZ + (double)rotW * rotW;
            if (!IsFinite(qSq) || qSq < 0.25) return;
            float invQ = (float)(1.0 / Math.Sqrt(qSq));
            rotX *= invQ; rotY *= invQ; rotZ *= invQ; rotW *= invQ;

            if (!_tracks.TryGetValue(objectId, out var track))
            {
                track = new Track { Life = life };
                _tracks[objectId] = track;
            }
            else if (track.Life != life)
            {
                // Respawn / new aircraft life: never interpolate across old life positions.
                track.Life = life;
                track.Head = 0;
                track.Count = 0;
            }

            var sample = new PoseHistorySample
            {
                HostTime = hostTime,
                PosX = posX, PosY = posY, PosZ = posZ,
                RotX = rotX, RotY = rotY, RotZ = rotZ, RotW = rotW,
                VelX = velX, VelY = velY, VelZ = velZ
            };

            if (track.Count > 0)
            {
                int newestIdx = (track.Head - 1 + CapacityPerActor) % CapacityPerActor;
                double newestTime = track.Samples[newestIdx].HostTime;
                if (hostTime < newestTime - 1e-5)
                    return; // ignore out-of-order older timestamp
                if (hostTime <= newestTime + 1e-5)
                {
                    track.Samples[newestIdx] = sample;
                    return;
                }
            }

            track.Samples[track.Head] = sample;
            track.Head = (track.Head + 1) % CapacityPerActor;
            if (track.Count < CapacityPerActor) track.Count++;
        }

        internal bool TrySample(ulong objectId, uint life, double targetHostTime, out PoseHistorySample sample)
        {
            sample = default;
            if (!_tracks.TryGetValue(objectId, out var track) || track.Count == 0 || track.Life != life
                || !IsFinite(targetHostTime))
                return false;

            int newestIdx = (track.Head - 1 + CapacityPerActor) % CapacityPerActor;
            int oldestIdx = (track.Head - track.Count + CapacityPerActor) % CapacityPerActor;

            var newest = track.Samples[newestIdx];
            if (targetHostTime >= newest.HostTime || track.Count == 1)
            {
                sample = newest;
                return true;
            }

            var oldest = track.Samples[oldestIdx];
            if (targetHostTime <= oldest.HostTime)
            {
                // Clamp gently to the oldest recorded sample in the bounded ring.
                if (oldest.HostTime - targetHostTime > MaxBackwardClampAge)
                {
                    sample = oldest;
                    return true;
                }
                sample = oldest;
                return true;
            }

            // Walk backward from newest (lag compensation almost always hits within the last 5-20 frames).
            int afterIdx = newestIdx;
            for (int step = 1; step < track.Count; step++)
            {
                int beforeIdx = (newestIdx - step + CapacityPerActor) % CapacityPerActor;
                var a = track.Samples[beforeIdx];
                var b = track.Samples[afterIdx];
                if (targetHostTime >= a.HostTime && targetHostTime <= b.HostTime)
                {
                    double dt = b.HostTime - a.HostTime;
                    double t = dt > 1e-6 ? Math.Max(0.0, Math.Min(1.0, (targetHostTime - a.HostTime) / dt)) : 1.0;
                    sample = Interpolate(in a, in b, t, targetHostTime);
                    return true;
                }
                afterIdx = beforeIdx;
            }

            sample = oldest;
            return true;
        }

        /// <summary>
        /// Computes strictly bounded wire catch-up and visual target rewind durations for a client shot.
        /// Guarantees total rewind never exceeds <see cref="MaxTotalRewindSeconds"/> and prevents low-ping
        /// peers from forging inflated visual rewind claims.
        /// </summary>
        internal static void ComputeBoundedRewind(
            double hostNow,
            double shotHostTime,
            float reportedVisualLagSeconds,
            float peerSmoothedRttMs,
            out double wireLagSeconds,
            out double visualRewindSeconds)
        {
            wireLagSeconds = 0.0;
            visualRewindSeconds = 0.0;
            if (!IsFinite(hostNow) || !IsFinite(shotHostTime)) return;

            double rawWire = hostNow - shotHostTime;
            if (rawWire > 0.0)
                wireLagSeconds = Math.Min(MaxWireLagSeconds, rawWire);

            if (!IsFinite(reportedVisualLagSeconds) || reportedVisualLagSeconds <= 0f)
                return;

            double measuredOneWay = (IsFinite(peerSmoothedRttMs) && peerSmoothedRttMs > 0f)
                ? (peerSmoothedRttMs * 0.001) * 0.5
                : wireLagSeconds;
            double referenceOneWay = Math.Max(measuredOneWay, wireLagSeconds);
            // Fair ceiling: covers one-way transit + client adaptive interpolation buffer (~0.04-0.16 s),
            // while blocking LAN clients from forging huge rewind claims.
            double fairVisualCap = Math.Min(MaxVisualRewindSeconds, referenceOneWay * 1.25 + 0.12);
            double remainingBudget = Math.Max(0.0, MaxTotalRewindSeconds - wireLagSeconds);
            double maxAllowedVisual = Math.Min(fairVisualCap, remainingBudget);

            visualRewindSeconds = Math.Max(0.0, Math.Min(maxAllowedVisual, reportedVisualLagSeconds));
        }

        internal static double DistanceSquaredPointToSegment(
            double px, double py, double pz,
            double ax, double ay, double az,
            double bx, double by, double bz)
        {
            double abx = bx - ax, aby = by - ay, abz = bz - az;
            double apx = px - ax, apy = py - ay, apz = pz - az;
            double abLenSq = abx * abx + aby * aby + abz * abz;
            double t = abLenSq > 1e-12 ? (apx * abx + apy * aby + apz * abz) / abLenSq : 0.0;
            if (t < 0.0) t = 0.0;
            else if (t > 1.0) t = 1.0;
            double cx = ax + abx * t - px;
            double cy = ay + aby * t - py;
            double cz = az + abz * t - pz;
            return cx * cx + cy * cy + cz * cz;
        }

        private static PoseHistorySample Interpolate(in PoseHistorySample a, in PoseHistorySample b, double t, double hostTime)
        {
            float ft = (float)t;
            float dot = a.RotX * b.RotX + a.RotY * b.RotY + a.RotZ * b.RotZ + a.RotW * b.RotW;
            float bx = b.RotX, by = b.RotY, bz = b.RotZ, bw = b.RotW;
            if (dot < 0f) { dot = -dot; bx = -bx; by = -by; bz = -bz; bw = -bw; }

            float rx, ry, rz, rw;
            if (dot > 0.9995f)
            {
                rx = a.RotX + (bx - a.RotX) * ft;
                ry = a.RotY + (by - a.RotY) * ft;
                rz = a.RotZ + (bz - a.RotZ) * ft;
                rw = a.RotW + (bw - a.RotW) * ft;
            }
            else
            {
                double theta = Math.Acos(Math.Max(-1.0, Math.Min(1.0, dot)));
                double sinTheta = Math.Sin(theta);
                float w0 = (float)(Math.Sin((1.0 - t) * theta) / sinTheta);
                float w1 = (float)(Math.Sin(t * theta) / sinTheta);
                rx = a.RotX * w0 + bx * w1;
                ry = a.RotY * w0 + by * w1;
                rz = a.RotZ * w0 + bz * w1;
                rw = a.RotW * w0 + bw * w1;
            }

            float qMag = (float)Math.Sqrt(rx * rx + ry * ry + rz * rz + rw * rw);
            if (qMag > 1e-6f) { float inv = 1f / qMag; rx *= inv; ry *= inv; rz *= inv; rw *= inv; }
            else { rx = 0f; ry = 0f; rz = 0f; rw = 1f; }

            return new PoseHistorySample
            {
                HostTime = hostTime,
                PosX = a.PosX + (b.PosX - a.PosX) * t,
                PosY = a.PosY + (b.PosY - a.PosY) * t,
                PosZ = a.PosZ + (b.PosZ - a.PosZ) * t,
                RotX = rx, RotY = ry, RotZ = rz, RotW = rw,
                VelX = a.VelX + (b.VelX - a.VelX) * ft,
                VelY = a.VelY + (b.VelY - a.VelY) * ft,
                VelZ = a.VelZ + (b.VelZ - a.VelZ) * ft
            };
        }

        private static bool IsFinite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    }
}
