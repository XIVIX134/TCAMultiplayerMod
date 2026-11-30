using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.World;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private bool _atActive;
        private float _atIntervalSec = 0.05f;
        private float _atNextSampleAt;
        private float _atStartedRealtime;
        private int _atCapacity = 6000;
        private int _atOverflow;
        private int _atOriginShiftCount;
        private bool _atHasLastOrigin;
        private double _atLastOriginX, _atLastOriginY, _atLastOriginZ;
        private string _atPhase = "default";
        private string _atFileName = "agent-telemetry.json";
        private readonly List<object> _atSamples = new List<object>();

        private object AgentTelemetry(GameSession session, JObject command)
        {
            string op = (string)command["op"] ?? "status";
            switch (op)
            {
                case "start":
                {
                    _atSamples.Clear();
                    _atOverflow = 0;
                    _atOriginShiftCount = 0;
                    _atHasLastOrigin = false;
                    float intervalMs = (float?)command["intervalMs"] ?? 50f;
                    if (float.IsNaN(intervalMs) || intervalMs < 20f || intervalMs > 2000f)
                        throw new ArgumentOutOfRangeException("intervalMs");
                    int capacity = (int?)command["capacity"] ?? 6000;
                    if (capacity < 100 || capacity > 30000)
                        throw new ArgumentOutOfRangeException("capacity");
                    _atIntervalSec = intervalMs / 1000f;
                    _atCapacity = capacity;
                    _atPhase = (string)command["phase"] ?? "init";
                    _atFileName = SanitizeTelemetryFileName((string)command["file"] ?? "agent-telemetry.json");
                    _atStartedRealtime = Time.realtimeSinceStartup;
                    _atNextSampleAt = _atStartedRealtime;
                    _atActive = true;
                    // Capture an immediate baseline sample on start.
                    CaptureAgentTelemetrySample(session);
                    return AgentTelemetryStatus(session);
                }
                case "mark":
                {
                    if (!_atActive) throw new InvalidOperationException("Agent telemetry is not active");
                    _atPhase = (string)command["phase"] ?? _atPhase;
                    CaptureAgentTelemetrySample(session);
                    return AgentTelemetryStatus(session);
                }
                case "stop":
                {
                    if (_atActive)
                    {
                        CaptureAgentTelemetrySample(session);
                        _atActive = false;
                    }
                    var payload = new
                    {
                        schemaVersion = 1,
                        localPeer = session?.LocalPeerId ?? 0UL,
                        isHost = session?.IsHost ?? false,
                        sessionId = session?.SessionId ?? 0UL,
                        matchId = session?.MatchId ?? 0U,
                        intervalMs = Math.Round(_atIntervalSec * 1000f, 2),
                        durationSec = Math.Round(Math.Max(0f, Time.realtimeSinceStartup - _atStartedRealtime), 4),
                        sampleCount = _atSamples.Count,
                        overflow = _atOverflow,
                        originShiftCount = _atOriginShiftCount,
                        runtimeFaults = new Dictionary<string, int>(_runtimeFaults),
                        samples = _atSamples
                    };
                    string path = Path.Combine(_directory, _atFileName);
                    string tmp = path + ".tmp";
                    File.WriteAllText(tmp, JsonConvert.SerializeObject(payload, Formatting.None));
                    if (File.Exists(path)) File.Replace(tmp, path, null); else File.Move(tmp, path);
                    return new
                    {
                        file = path,
                        sampleCount = _atSamples.Count,
                        overflow = _atOverflow,
                        originShiftCount = _atOriginShiftCount,
                        durationSec = payload.durationSec,
                        faultCount = _runtimeFaults.Values.Sum()
                    };
                }
                case "status":
                    return AgentTelemetryStatus(session);
                default:
                    throw new ArgumentException("op must be start, mark, stop, or status");
            }
        }

        private object AgentTelemetryStatus(GameSession session)
        {
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            double ox = 0, oy = 0, oz = 0;
            origin?.GetCumulativeOffset(out ox, out oy, out oz);
            var nativeOrigin = FloatingOrigin.TotalOffset;
            float threshold = FloatingOrigin.Instance != null ? FloatingOrigin.Instance.Threshold : 0f;
            return new
            {
                active = _atActive,
                phase = _atPhase,
                sampleCount = _atSamples.Count,
                overflow = _atOverflow,
                originShiftCount = _atOriginShiftCount,
                originService = new[] { ox, oy, oz },
                nativeOrigin = new[] { (double)nativeOrigin.x, (double)nativeOrigin.y, (double)nativeOrigin.z },
                originThreshold = threshold,
                hostTime = ConsistencyHostTime(Read(Read(_runner, "_world"), "_inputs")),
                activeRadars = Radar.ActiveRadars?.Count ?? 0,
                faultCount = _runtimeFaults.Values.Sum()
            };
        }

        private void TickAgentTelemetry()
        {
            if (!_atActive || _runner == null) return;
            float now = Time.realtimeSinceStartup;
            if (now < _atNextSampleAt) return;
            _atNextSampleAt = now + _atIntervalSec;
            var session = Read(_runner, "_activeSession") as GameSession;
            CaptureAgentTelemetrySample(session);
        }

        private void CaptureAgentTelemetrySample(GameSession session)
        {
            if (_atSamples.Count >= _atCapacity)
            {
                _atOverflow++;
                return;
            }
            var origin = Read(_runner, "_originService") as FloatingOriginService;
            double ox = 0, oy = 0, oz = 0;
            origin?.GetCumulativeOffset(out ox, out oy, out oz);
            if (_atHasLastOrigin)
            {
                if (Math.Abs(ox - _atLastOriginX) > 1e-3 || Math.Abs(oy - _atLastOriginY) > 1e-3 || Math.Abs(oz - _atLastOriginZ) > 1e-3)
                    _atOriginShiftCount++;
            }
            _atHasLastOrigin = true;
            _atLastOriginX = ox; _atLastOriginY = oy; _atLastOriginZ = oz;

            var nativeOrigin = FloatingOrigin.TotalOffset;
            double hostTime = ConsistencyHostTime(Read(Read(_runner, "_world"), "_inputs"));
            var aircraftList = new List<object>();

            if (session != null)
            {
                foreach (var player in session.Players.Values)
                {
                    var ac = Aircraft(session, player.PeerId);
                    if (ac == null) continue;
                    double wx = 0, wy = 0, wz = 0;
                    double bx = 0, by = 0, bz = 0;
                    var localPos = ac.transform.position;
                    var bodyPos = ac.Rigidbody != null ? ac.Rigidbody.position : localPos;
                    if (origin != null)
                    {
                        origin.LocalToAbsolute(localPos, out wx, out wy, out wz);
                        origin.LocalToAbsolute(bodyPos, out bx, out by, out bz);
                    }
                    else
                    {
                        wx = localPos.x; wy = localPos.y; wz = localPos.z;
                        bx = bodyPos.x; by = bodyPos.y; bz = bodyPos.z;
                    }
                    var rot = ac.transform.rotation;
                    var vel = ac.Rigidbody != null ? ac.Rigidbody.velocity : Vector3.zero;
                    bool isLocal = player.PeerId == session.LocalPeerId;
                    double[] expectedWorld = null;
                    if (isLocal && _driveMotion && ac == _drivenAircraft)
                    {
                        double elapsed = _driveUseHostClock
                            ? Math.Max(0, hostTime - _driveStartHostTime)
                            : Math.Max(0, Time.fixedTime - _driveStartedAt);
                        ControlledMotionAt(elapsed, out double ex, out double ey, out double ez, out _, out _);
                        expectedWorld = new[] { ex, ey, ez };
                    }

                    object interp = null;
                    if (!isLocal)
                    {
                        var buffer = Read(ac.GetComponent<RemoteAircraftController>(), "_buffer") as InterpolationBuffer;
                        if (buffer != null)
                        {
                            float compLead = Read(buffer, "LastLatencyCompensationSeconds") is float cl ? cl : 0f;
                            float conf = Read(buffer, "LastManeuverConfidence") is float cf ? cf : 1f;
                            float jitter = Read(buffer, "LastEstimatedJitterSeconds") is float jt ? jt : 0f;
                            float residual = Read(buffer, "LastResidualCorrectionMeters") is float rs ? rs : 0f;
                            interp = new
                            {
                                mode = buffer.LastMode.ToString(),
                                count = buffer.Count,
                                renderTime = Math.Round(buffer.LastRenderTime, 4),
                                rate = Math.Round(buffer.LastRenderClockRate, 4),
                                lead = Math.Round(buffer.LastBufferedLeadSeconds, 4),
                                effDelay = Math.Round(buffer.LastEffectiveInterpolationDelay, 4),
                                compLead = Math.Round(compLead, 4),
                                conf = Math.Round(conf, 3),
                                jitter = Math.Round(jitter, 4),
                                residual = Math.Round(residual, 3),
                                extrap = Math.Round(buffer.LastExtrapolationSeconds, 4),
                                dropped = buffer.DroppedOutOfOrderSamples
                            };
                        }
                    }

                    aircraftList.Add(new
                    {
                        peer = player.PeerId,
                        isLocal,
                        life = player.LifeId,
                        hp = ac.Damage?.HitPoints,
                        gunAmmo = ac.FireControl?.Gun?.Ammo,
                        flares = ac.Countermeasures?.GetFlareCount(),
                        lockedThreats = ac.ThreatWarning?.GetNumberOfLockedThreats(),
                        worldPos = new[] { wx, wy, wz },
                        bodyWorldPos = new[] { bx, by, bz },
                        localPos = new[] { (double)localPos.x, (double)localPos.y, (double)localPos.z },
                        rot = new[] { (double)rot.x, (double)rot.y, (double)rot.z, (double)rot.w },
                        vel = new[] { (double)vel.x, (double)vel.y, (double)vel.z },
                        expectedWorldPos = expectedWorld,
                        interp
                    });
                }
            }

            var connection = Read(_runner, "_connection") as ConnectionManager;
            var worldObj = Read(_runner, "_world");
            var relStats = connection?.GetReliabilityStats();
            var quality = connection?.GetNetworkQuality();
            int activeCraters = 0;
            if (WorldCraters2.Instance != null)
            {
                var pool = Read(WorldCraters2.Instance, "Craters");
                if (pool != null && Read(pool, "NumActiveMeshes") is int craterCount) activeCraters = craterCount;
            }

            _atSamples.Add(new
            {
                t = Math.Round(Time.realtimeSinceStartup - _atStartedRealtime, 4),
                utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                hostTime = Math.Round(hostTime, 5),
                fixedTime = Math.Round(Time.fixedTime, 5),
                frame = Time.frameCount,
                dtMs = Math.Round(Time.unscaledDeltaTime * 1000f, 2),
                phase = _atPhase,
                state = session?.StateMachine.CurrentState.ToString(),
                match = session?.MatchId ?? 0U,
                originService = new[] { ox, oy, oz },
                nativeOrigin = new[] { (double)nativeOrigin.x, (double)nativeOrigin.y, (double)nativeOrigin.z },
                originShiftCount = _atOriginShiftCount,
                aircraft = aircraftList,
                health = new
                {
                    activeRadars = Radar.ActiveRadars?.Count ?? 0,
                    activeCraters,
                    worldRecords = Read(Read(worldObj, "World"), "Objects") is IDictionary objs ? objs.Count : 0,
                    worldViews = Read(worldObj, "_views") is IDictionary views ? views.Count : 0,
                    pendingReliable = relStats?.PendingCount ?? 0,
                    retransmits = relStats?.ReliableRetransmitted ?? 0L,
                    droppedReliable = relStats?.ReliableDropped ?? 0L,
                    rttMs = quality.HasValue ? Math.Round(quality.Value.SmoothedRttMs, 2) : 0,
                    inKbps = quality.HasValue ? Math.Round(quality.Value.RecentIncomingKbps, 2) : 0,
                    outKbps = quality.HasValue ? Math.Round(quality.Value.RecentOutgoingKbps, 2) : 0,
                    managedMb = Math.Round(GC.GetTotalMemory(false) / (1024.0 * 1024.0), 2),
                    faultCount = _runtimeFaults.Values.Sum()
                }
            });
        }

        private void ShutdownAgentTelemetry()
        {
            _atActive = false;
            _atSamples.Clear();
        }

        private static string SanitizeTelemetryFileName(string name)
        {
            string clean = Path.GetFileName(name ?? "agent-telemetry.json");
            if (string.IsNullOrWhiteSpace(clean) || !clean.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return "agent-telemetry.json";
            return clean;
        }
    }
}
