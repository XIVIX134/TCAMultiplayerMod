using System;
using System.Collections.Generic;
using Falcon.Damage;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Sync;
using UnityEngine;
using UnityEngine.Rendering;
using Flare = Falcon.Targeting.Flare;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        private sealed class Viz3DLabel
        {
            public double x;
            public double y;
            public string text;
            public int[] color;
            public int dy;
        }

        private string _vizMode = "";
        private Material _vizMatOverlay;
        private Material _vizMatDepth;
        private readonly List<Viz3DLabel> _vizLabels = new List<Viz3DLabel>(32);
        private readonly Dictionary<int, List<Vector3>> _vizTrails = new Dictionary<int, List<Vector3>>();
        private readonly List<int> _vizTrailPrune = new List<int>();
        private float _vizSweepStartedAt;
        private Vector3 _vizLastOriginAnchor;
        private bool _vizHasOriginAnchor;

        private void InitViz3DFromEnv(string explicitMode = null)
        {
            string mode = explicitMode;
            if (string.IsNullOrWhiteSpace(mode))
                mode = Environment.GetEnvironmentVariable("TCAMP_VIZ3D_MODE") ?? "";
            _vizMode = mode.Trim().ToLowerInvariant();
            _vizLabels.Clear();
            _vizTrails.Clear();
            _vizHasOriginAnchor = false;
            _vizSweepStartedAt = Time.realtimeSinceStartup;
        }

        private void ShutdownViz3D()
        {
            _vizMode = "";
            _vizLabels.Clear();
            _vizTrails.Clear();
            if (_vizMatOverlay != null) { UnityEngine.Object.Destroy(_vizMatOverlay); _vizMatOverlay = null; }
            if (_vizMatDepth != null) { UnityEngine.Object.Destroy(_vizMatDepth); _vizMatDepth = null; }
        }

        private bool EnsureVizMaterials()
        {
            if (_vizMatOverlay != null && _vizMatDepth != null) return true;
            var shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null) return false;
            _vizMatOverlay = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _vizMatOverlay.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _vizMatOverlay.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _vizMatOverlay.SetInt("_Cull", (int)CullMode.Off);
            _vizMatOverlay.SetInt("_ZWrite", 0);
            _vizMatOverlay.SetInt("_ZTest", (int)CompareFunction.Always);

            _vizMatDepth = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            _vizMatDepth.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            _vizMatDepth.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            _vizMatDepth.SetInt("_Cull", (int)CullMode.Off);
            _vizMatDepth.SetInt("_ZWrite", 0);
            _vizMatDepth.SetInt("_ZTest", (int)CompareFunction.LessEqual);
            return true;
        }

        private void Render3DVizOverlay(Camera cam, RenderTexture rt, UniAircraft localAc, bool baAfter = false)
        {
            _vizLabels.Clear();
            if (string.IsNullOrEmpty(_vizMode) || cam == null || rt == null || localAc == null) return;
            if (!EnsureVizMaterials()) return;

            // Detect floating-origin shifts so 3D ribbon trails stay seamless.
            Vector3 originTotal = Falcon.World.FloatingOrigin.TotalOffset;
            if (_vizHasOriginAnchor)
            {
                Vector3 deltaOrigin = originTotal - _vizLastOriginAnchor;
                if (deltaOrigin.sqrMagnitude > 1f)
                {
                    foreach (var list in _vizTrails.Values)
                        for (int i = 0; i < list.Count; i++) list[i] -= deltaOrigin;
                }
            }
            _vizLastOriginAnchor = originTotal;
            _vizHasOriginAnchor = true;

            // Gather live remote player aircraft cleanly via RuntimeProbe's existing Aircraft() helper.
            var remoteAcList = new List<UniAircraft>(4);
            var session = _runner != null ? Read(_runner, "_activeSession") as GameSession : null;
            if (session != null)
            {
                foreach (var p in session.Players.Values)
                {
                    if (p.PeerId == session.LocalPeerId) continue;
                    var rAc = Aircraft(session, p.PeerId);
                    if (rAc != null && rAc.gameObject != null && rAc.gameObject.activeInHierarchy)
                        remoteAcList.Add(rAc);
                }
            }
            bool isHost = session?.IsHost ?? false;

            // Sample flight trails for player jets.
            RecordTrail(localAc.GetInstanceID(), localAc.transform.position, 48);
            for (int i = 0; i < remoteAcList.Count; i++)
                RecordTrail(remoteAcList[i].GetInstanceID(), remoteAcList[i].transform.position, 48);

            // Live stats from WorldSyncChannel (via reflection since WorldSyncChannel is internal).
            long deltasSent = 0, batchesSent = 0, nativeChecks = 0;
            if (_runner != null)
            {
                var world = Read(_runner, "_world");
                var states = world != null ? Read(world, "_states") : null;
                if (states != null)
                {
                    if (Read(states, "DeltasSent") is long ds) deltasSent = ds;
                    if (Read(states, "BatchesSent") is long bs) batchesSent = bs;
                }
                if (world != null && Read(world, "NativeChecks") is long nc) nativeChecks = nc;
            }

            var prevActive = RenderTexture.active;
            var prevTarget = cam.targetTexture;
            try
            {
                cam.targetTexture = rt;
                RenderTexture.active = rt;
                GL.PushMatrix();
                GL.Viewport(new Rect(0, 0, rt.width, rt.height));
                GL.LoadProjectionMatrix(cam.projectionMatrix);
                GL.modelview = cam.worldToCameraMatrix;

                float t = Time.realtimeSinceStartup - _vizSweepStartedAt;
                if (_vizMode.StartsWith("ba_", StringComparison.Ordinal))
                {
                    RenderVizBeforeAfter(cam, localAc, remoteAcList, t, baAfter);
                }
                else
                {
                    switch (_vizMode)
                    {
                        case "deltas":
                            RenderVizDeltas(cam, localAc, remoteAcList, isHost, t, deltasSent);
                            break;
                        case "batching":
                            RenderVizBatching(cam, localAc, remoteAcList, isHost, t, deltasSent, batchesSent);
                            break;
                        case "packing":
                            RenderVizPacking(cam, localAc, remoteAcList, isHost, t);
                            break;
                        case "cadence":
                            RenderVizCadence(cam, localAc, remoteAcList, isHost, t);
                            break;
                        case "zeroalloc":
                            RenderVizZeroAlloc(cam, localAc, remoteAcList, isHost, t, nativeChecks);
                            break;
                    }
                }

                GL.PopMatrix();
            }
            finally
            {
                cam.targetTexture = prevTarget;
                RenderTexture.active = prevActive;
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        //  OPT #1: DELTAS INSTEAD OF FULL SNAPSHOTS
        // ════════════════════════════════════════════════════════════════════════
        private void RenderVizDeltas(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, bool isHost, float t, long deltasSent)
        {
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;
            UniAircraft hostAc = isHost ? localAc : peerAc;
            UniAircraft clientAc = isHost ? peerAc : localAc;

            // 1) Translucent 3D flight-path ribbons behind both jets.
            DrawFlightRibbon3D(cam, localAc.GetInstanceID(), 1.0f, new Color(0.15f, 0.92f, 0.62f, 0.42f), new Color(0.15f, 0.92f, 0.62f, 0.02f));
            if (peerAc != null)
                DrawFlightRibbon3D(cam, peerAc.GetInstanceID(), 1.0f, new Color(0.22f, 0.78f, 1.0f, 0.42f), new Color(0.22f, 0.78f, 1.0f, 0.02f));

            // 2) Oriented 3D wireframe bounding hulls + velocity vectors on both jets.
            DrawAircraftHullAndVel(cam, localAc, new Color(0.20f, 0.96f, 0.64f, 0.92f), new Color(0.15f, 0.85f, 0.55f, 0.12f));
            if (peerAc != null)
                DrawAircraftHullAndVel(cam, peerAc, new Color(0.28f, 0.80f, 1.0f, 0.92f), new Color(0.20f, 0.70f, 1.0f, 0.12f));

            if (hostAc != null && clientAc != null)
            {
                Vector3 hp = hostAc.transform.position;
                Vector3 cp = clientAc.transform.position;
                Vector3 mid = (hp + cp) * 0.5f;
                float gap = Vector3.Distance(hp, cp);

                // 3) 3D wingtip formation tether line showing exact synced separation.
                DrawBeam3D(cam, hp, cp, 0.18f, new Color(1.0f, 0.92f, 0.35f, 0.92f), new Color(1.0f, 0.82f, 0.15f, 0.25f));
                DrawOctahedron3D(cam, mid, 0.85f, new Color(1.0f, 0.88f, 0.25f, 0.55f), new Color(1.0f, 0.96f, 0.65f, 0.95f));
                AddLabel(cam, mid + Vector3.up * 1.5f, $"GAP {gap:0.0} m", 253, 224, 71, 14);

                // 4) Parabolic 3D data conduit arc with rapid compact 42 B emerald DELTA capsules!
                float arcH = Mathf.Clamp(gap * 0.30f, 7.5f, 16f);
                DrawArc3D(cam, hp + Vector3.up * 2.0f, cp + Vector3.up * 2.0f, arcH, 0.32f, 24,
                    new Color(0.18f, 0.98f, 0.65f, 0.95f), new Color(0.10f, 0.85f, 0.55f, 0.24f),
                    pulsePhase: t * 1.45f, pulseCount: 5, pulseRadius: 0.90f,
                    pulseColor: new Color(0.45f, 1.0f, 0.78f, 0.98f));

                Vector3 arcTop = mid + Vector3.up * (arcH + 2.0f);
                string dTag = isHost && deltasSent > 0 ? $"42 B MOTION DELTA  (#{deltasSent})" : "42 B MOTION DELTA (60 Hz)";
                AddLabel(cam, arcTop + Vector3.up * 1.0f, dTag, 74, 222, 128, -4);

                // 5) Floating translucent RED 3D reference cube showing OLD ~250 B Full Snapshot size (6x larger volume!).
                Vector3 ghostCenter = arcTop + Vector3.up * 6.5f;
                Quaternion spin = Quaternion.Euler(t * 25f, t * 48f, 0f);
                DrawOrientedBox3D(cam, ghostCenter, spin, new Vector3(2.8f, 2.0f, 2.8f), 0.18f,
                    new Color(0.98f, 0.38f, 0.38f, 0.90f), new Color(0.95f, 0.22f, 0.22f, 0.22f));
                AddLabel(cam, ghostCenter + Vector3.up * 2.8f, "OLD FULL SNAPSHOT ~250 B (RETIRED)", 248, 113, 113, -4);

                // Static-once anchor ring on Host jet.
                DrawRing3D(cam, hp, Vector3.up, 11.0f, 0.22f, 32, new Color(0.98f, 0.80f, 0.25f, 0.68f), 0.04f);
                AddLabel(cam, hp + Vector3.down * 4.5f, "STATIC META: SENT 1x AT BIRTH", 251, 191, 36, 12);
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        //  OPT #2: PACKET BATCHING & COMPACT VARINT INVENTORIES
        // ════════════════════════════════════════════════════════════════════════
        private void RenderVizBatching(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, bool isHost, float t, long deltasSent, long batchesSent)
        {
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;
            UniAircraft hostAc = isHost ? localAc : peerAc;
            UniAircraft clientAc = isHost ? peerAc : localAc;
            Vector3 anchor = hostAc != null ? hostAc.transform.position : localAc.transform.position;

            // 1) Floating 3D rotating hexagonal MTU Batch Hub above Host jet.
            Vector3 hubPos = anchor + Vector3.up * 14f;
            float spinDeg = t * 40f;
            DrawPolygonRing3D(cam, hubPos, Vector3.up, 7.5f, 6, spinDeg, 0.36f,
                new Color(0.20f, 0.95f, 0.72f, 0.95f), new Color(0.10f, 0.80f, 0.60f, 0.16f));
            DrawPolygonRing3D(cam, hubPos, Vector3.up, 4.4f, 6, -spinDeg * 1.4f, 0.22f,
                new Color(0.45f, 0.90f, 1.0f, 0.90f), new Color(0.25f, 0.75f, 1.0f, 0.10f));
            DrawBeam3D(cam, anchor + Vector3.up * 2f, hubPos, 0.24f,
                new Color(0.25f, 0.95f, 0.75f, 0.85f), new Color(0.15f, 0.85f, 0.65f, 0.20f));

            string ratioTxt = (isHost && batchesSent > 0)
                ? $"MTU BATCH HUB  ({(double)deltasSent / Math.Max(1, batchesSent):0.1}x COALESCED)"
                : "MTU BATCH HUB (<= 1120 B)";
            AddLabel(cam, hubPos + Vector3.up * 4.5f, ratioTxt, 52, 211, 153, -10);

            // 2) Gather nearby live campaign vehicles / targets and draw glowing 3D feeder beams into the Batch Hub!
            var targets = GatherNearbyTargets(anchor, 22000f, 18, localAc, peerAc);
            int drawnBeams = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                var tg = targets[i];
                Vector3 tp = tg.transform.position;
                bool isAir = Target.IsAirTarget(tg.TargetType);
                Color cCore = isAir ? new Color(0.35f, 0.88f, 1.0f, 0.88f) : new Color(0.98f, 0.75f, 0.25f, 0.82f);
                Color cGlow = isAir ? new Color(0.20f, 0.75f, 1.0f, 0.20f) : new Color(0.95f, 0.62f, 0.15f, 0.18f);

                // Hex halo around every live campaign unit in 3D space!
                DrawPolygonRing3D(cam, tp, Vector3.up, isAir ? 10f : 14f, 6, t * 22f + i * 20f, 0.28f, cCore, new Color(cCore.r, cCore.g, cCore.b, 0.10f));
                DrawOctahedron3D(cam, tp + Vector3.up * 4f, isAir ? 2.5f : 3.2f, new Color(cCore.r, cCore.g, cCore.b, 0.45f), cCore);

                if (drawnBeams < 12)
                {
                    DrawArc3D(cam, tp + Vector3.up * 4f, hubPos, Mathf.Clamp(Vector3.Distance(tp, hubPos) * 0.12f, 8f, 80f),
                        0.28f, 18, cCore, cGlow, pulsePhase: t * 0.9f + i * 0.17f, pulseCount: 2, pulseRadius: 1.4f, pulseColor: Color.white);
                    drawnBeams++;
                }
            }
            if (targets.Count > 0)
            {
                Vector3 sampleTp = targets[0].transform.position;
                AddLabel(cam, sampleTp + Vector3.up * 10f, $"{targets.Count} LIVE UNITS -> MERGED", 251, 191, 36, -6);
            }

            // 3) Bold coalesced SUPER-BATCH beam from Host Batch Hub -> Client jet!
            if (hostAc != null && clientAc != null)
            {
                DrawAircraftHullAndVel(cam, clientAc, new Color(0.28f, 0.82f, 1.0f, 0.90f), new Color(0.20f, 0.70f, 1.0f, 0.12f));
                DrawArc3D(cam, hubPos, clientAc.transform.position + Vector3.up * 2.5f, 10f, 0.48f, 20,
                    new Color(0.20f, 1.0f, 0.65f, 0.96f), new Color(0.12f, 0.85f, 0.55f, 0.30f),
                    pulsePhase: t * 1.15f, pulseCount: 3, pulseRadius: 1.55f,
                    pulseColor: new Color(0.70f, 1.0f, 0.85f, 1.0f));
                AddLabel(cam, (hubPos + clientAc.transform.position) * 0.5f + Vector3.up * 6f, "1 COMBINED UDP DATAGRAM", 74, 222, 128, -6);
            }

            // 4) Expanding 3D Varint Inventory sonar ring every 2.0 seconds!
            float invPhase = (t % 2.0f) / 2.0f;
            float sweepR = 14f + invPhase * 120f;
            float sweepAlpha = (1f - invPhase) * 0.82f;
            DrawRing3D(cam, anchor, Vector3.up, sweepR, 0.45f, 48, new Color(0.38f, 0.86f, 1.0f, sweepAlpha), sweepAlpha * 0.08f);
            if (invPhase < 0.72f)
                AddLabel(cam, anchor + cam.transform.right * (sweepR * 0.55f), "VARINT INVENTORY (1 PKT < 600 B)", 56, 189, 248, 0);
        }

        // ════════════════════════════════════════════════════════════════════════
        //  OPT #3: PRECISION PACKING (MM POS, 40-BIT QUAT, ZERO-MASK, MISSILES/FLARES)
        // ════════════════════════════════════════════════════════════════════════
        private void RenderVizPacking(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, bool isHost, float t)
        {
            var jets = new List<UniAircraft>(4) { localAc };
            jets.AddRange(remotes);

            // 1) 3D 3-Axis Orientation Gimbal Rings (40-bit 0.043 deg Quat!) + Millimeter Grid Floor on each jet.
            for (int j = 0; j < jets.Count; j++)
            {
                var ac = jets[j];
                Vector3 pos = ac.transform.position;
                Quaternion rot = ac.transform.rotation;
                Vector3 fwd = rot * Vector3.forward;
                Vector3 right = rot * Vector3.right;
                Vector3 up = rot * Vector3.up;

                // 3 orthogonal gimbal rings rotating live with aircraft orientation (Pitch=Red, Yaw=Green, Roll=Blue).
                DrawRing3D(cam, pos, right, 9.8f, 0.24f, 36, new Color(1.0f, 0.38f, 0.42f, 0.88f), 0.02f);
                DrawRing3D(cam, pos, up, 10.6f, 0.24f, 36, new Color(0.25f, 0.98f, 0.58f, 0.88f), 0.02f);
                DrawRing3D(cam, pos, fwd, 9.0f, 0.24f, 36, new Color(0.32f, 0.74f, 1.0f, 0.88f), 0.02f);

                // Crisp 3D XYZ local orientation needles.
                DrawArrow3D(cam, pos, fwd * 14f, 0.22f, new Color(0.35f, 0.80f, 1.0f, 0.95f));
                DrawArrow3D(cam, pos, right * 11f, 0.18f, new Color(1.0f, 0.42f, 0.45f, 0.92f));
                DrawArrow3D(cam, pos, up * 9f, 0.18f, new Color(0.28f, 0.98f, 0.60f, 0.92f));

                // 3D millimeter-precision grid floor directly beneath jet!
                Vector3 gridC = pos - up * 4.5f;
                Vector3 hFwd = Vector3.ProjectOnPlane(fwd, Vector3.up).normalized;
                if (hFwd.sqrMagnitude < 0.01f) hFwd = Vector3.forward;
                Vector3 hRight = Vector3.Cross(Vector3.up, hFwd).normalized;
                DrawGridPlane3D(cam, gridC, hRight, hFwd, 11f, 2.75f, new Color(0.22f, 0.90f, 0.80f, 0.40f));

                if (j == 0)
                {
                    AddLabel(cam, pos + up * 11.5f, "40-BIT QUAT (0.043 deg · 5 B)", 74, 222, 128, -8);
                    AddLabel(cam, gridC - up * 1.5f, "MM FIXED-POINT POS (12 B · 0.5mm)", 56, 189, 248, 8);
                }
                else
                {
                    AddLabel(cam, pos + up * 11.5f, "ZERO-MASKED POSE (34 B)", 125, 211, 252, -8);
                }
            }

            // 2) Live 3D Missiles: volumetric seeker cone + bright tracking beam + glowing trajectory ribbon!
            var munitions = UnityEngine.Object.FindObjectsByType<Munition>(FindObjectsSortMode.None);
            int missileLabels = 0;
            for (int i = 0; i < munitions.Length; i++)
            {
                var m = munitions[i];
                if (m == null || !m.IsLaunched || !m.gameObject.activeInHierarchy) continue;
                Vector3 mp = m.transform.position;
                Vector3 mFwd = m.transform.forward;
                RecordTrail(m.GetInstanceID(), mp, 36);
                bool tracking = m.HasSeeker && m.Seeker.IsTracking && !m.Seeker.IsSpoofed && m.Target != null;
                bool spoofed = m.HasSeeker && m.Seeker.IsSpoofed;

                Color cMain = spoofed ? new Color(1.0f, 0.65f, 0.15f, 0.96f)
                    : tracking ? new Color(1.0f, 0.28f, 0.48f, 0.96f)
                    : new Color(0.35f, 0.85f, 1.0f, 0.90f);

                DrawFlightRibbon3D(cam, m.GetInstanceID(), 0.75f, cMain, new Color(cMain.r, cMain.g, cMain.b, 0.04f));
                DrawOctahedron3D(cam, mp, 2.6f, new Color(cMain.r, cMain.g, cMain.b, 0.55f), Color.white);
                DrawCone3D(cam, mp, mFwd, 28f, 14f, 12, new Color(cMain.r, cMain.g, cMain.b, 0.16f), cMain);

                if (tracking && m.Target != null)
                {
                    DrawBeam3D(cam, mp, m.Target.transform.position, 0.25f, cMain, new Color(cMain.r, cMain.g, cMain.b, 0.22f));
                }
                if (missileLabels < 2)
                {
                    string mName = m.Data != null ? m.Data.Name : "MISSILE";
                    string stateStr = spoofed ? "SPOOFED BY FLARE!" : tracking ? "LOCKED · 34 B" : "BALLISTIC · 34 B";
                    AddLabel(cam, mp + Vector3.up * 4.5f, $"{mName} [{stateStr}]",
                        spoofed ? 251 : 251, spoofed ? 191 : 113, spoofed ? 36 : 133, -6);
                    missileLabels++;
                }
            }

            // 3) Live 3D Flares: pulsing golden decoy spheres (`34 B` compact motion + 2 Hz sync + latency compensation!).
            var flares = UnityEngine.Object.FindObjectsByType<Flare>(FindObjectsSortMode.None);
            int flareLabels = 0;
            for (int i = 0; i < flares.Length; i++)
            {
                var fl = flares[i];
                if (fl == null || !fl.gameObject.activeInHierarchy) continue;
                Vector3 fp = fl.transform.position;
                float r = 2.2f + 0.5f * Mathf.Sin(t * 10f + i);
                DrawRing3D(cam, fp, cam.transform.forward, r, 0.22f, 18, new Color(1.0f, 0.82f, 0.20f, 0.92f), 0.15f);
                DrawRing3D(cam, fp, Vector3.up, r * 1.35f, 0.16f, 18, new Color(1.0f, 0.55f, 0.15f, 0.72f), 0.04f);
                if (flareLabels < 1)
                {
                    AddLabel(cam, fp + Vector3.up * 3.8f, "FLARE 34 B (2 Hz + LAT-COMP)", 253, 224, 71, -4);
                    flareLabels++;
                }
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        //  OPT #4: SMART DISTANCE & MANEUVER UPDATE RATES (AI INTEREST CADENCE)
        // ════════════════════════════════════════════════════════════════════════
        private void RenderVizCadence(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, bool isHost, float t)
        {
            Vector3 anchor = localAc.transform.position;
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;

            // 1) 3D Concentric Interest-Zone Rings centered on the player jets (visual horizon scale + true band coloring!).
            // Draw local horizon rings at 35m (inner NEAR indicator), 120m (MID), 280m (FAR), PLUS true 10 km ring on the map!
            DrawRing3D(cam, anchor - Vector3.up * 3f, Vector3.up, 28f, 0.35f, 44, new Color(0.18f, 0.96f, 0.55f, 0.90f), 0.06f);
            DrawRing3D(cam, anchor - Vector3.up * 4f, Vector3.up, 72f, 0.28f, 52, new Color(0.98f, 0.78f, 0.22f, 0.70f), 0.03f);
            DrawRing3D(cam, anchor - Vector3.up * 5f, Vector3.up, 145f, 0.26f, 60, new Color(0.38f, 0.64f, 0.98f, 0.55f), 0.02f);
            // Real 10 km NEAR boundary ring in the distant sky/terrain!
            DrawRing3D(cam, anchor, Vector3.up, 10000f, 45f, 72, new Color(0.18f, 0.96f, 0.55f, 0.45f), 0f);

            AddLabel(cam, anchor + cam.transform.right * 24f - Vector3.up * 2f, "NEAR <=10km: FULL 10-20 Hz", 74, 222, 128, 0);
            AddLabel(cam, anchor - cam.transform.right * 55f - Vector3.up * 3f, "MID 10-22km: HALF 5-10 Hz", 251, 191, 36, 0);
            AddLabel(cam, anchor + cam.transform.forward * 135f - Vector3.up * 4f, "FAR >22km / PARKED: 0.125-5 Hz", 96, 165, 250, 0);

            DrawAircraftHullAndVel(cam, localAc, new Color(0.20f, 0.98f, 0.62f, 0.90f), new Color(0.15f, 0.85f, 0.55f, 0.12f));
            if (peerAc != null)
                DrawAircraftHullAndVel(cam, peerAc, new Color(0.28f, 0.82f, 1.0f, 0.90f), new Color(0.20f, 0.70f, 1.0f, 0.12f));

            // 2) Scan ALL live AI fighters & vehicles and color-code them in 3D by real interest tier & radar lock!
            var targets = GatherNearbyTargets(anchor, 45000f, 36, localAc, peerAc);
            int airLabeled = 0, vehLabeled = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                var tg = targets[i];
                Vector3 tp = tg.transform.position;
                float dist = Vector3.Distance(anchor, tp);
                bool isAir = Target.IsAirTarget(tg.TargetType);

                var aiAc = isAir ? tg.GetComponentInParent<UniAircraft>() : null;
                bool radarLocked = aiAc != null && aiAc.Radar != null && aiAc.Radar.IsActive && aiAc.Radar.LockedTarget != null;
                var rb = aiAc != null ? aiAc.GetComponent<Rigidbody>() : null;
                float angSpeed = rb != null ? rb.angularVelocity.magnitude : 0f;
                bool highG = isAir && angSpeed > 0.15f;

                Color c;
                string tierTxt;
                int[] rgb;
                string distKm = (dist / 1000f).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                if (radarLocked)
                {
                    c = new Color(1.0f, 0.22f, 0.68f, 0.96f);
                    tierTxt = $"AI {distKm} km · LOCKED PRIORITY 20 Hz";
                    rgb = new[] { 244, 114, 182 };
                }
                else if (isAir && dist <= 10000f)
                {
                    c = highG ? new Color(0.18f, 1.0f, 0.55f, 0.95f) : new Color(0.25f, 0.88f, 1.0f, 0.90f);
                    tierTxt = highG ? $"AI {distKm} km · HIGH-G 20 Hz" : $"AI {distKm} km · CRUISE 10 Hz";
                    rgb = highG ? new[] { 74, 222, 128 } : new[] { 56, 189, 248 };
                }
                else if (dist <= 22000f)
                {
                    c = new Color(0.98f, 0.78f, 0.22f, 0.85f);
                    tierTxt = isAir ? $"AI {distKm} km · MID 5-10 Hz" : $"VEH {distKm} km · MID";
                    rgb = new[] { 251, 191, 36 };
                }
                else
                {
                    c = new Color(0.45f, 0.65f, 0.96f, 0.68f);
                    tierTxt = isAir ? $"AI {distKm} km · FAR 1-5 Hz" : $"VEH {distKm} km · IDLE 0.125 Hz";
                    rgb = new[] { 147, 197, 253 };
                }

                float markerR = Mathf.Clamp(dist * 0.015f, 4f, 95f);
                DrawOctahedron3D(cam, tp, markerR, new Color(c.r, c.g, c.b, 0.32f), c);
                DrawRing3D(cam, tp, Vector3.up, markerR * 1.9f, Mathf.Clamp(markerR * 0.08f, 0.25f, 4f), 20, c, 0.06f);
                // Vertical drop-line connecting airborne AI to the ground plane below!
                if (isAir)
                    DrawBeam3D(cam, tp, new Vector3(tp.x, tp.y - Mathf.Min(tp.y + 400f, 350f), tp.z),
                        Mathf.Clamp(markerR * 0.04f, 0.15f, 2f), new Color(c.r, c.g, c.b, 0.45f), new Color(c.r, c.g, c.b, 0.10f));

                if (radarLocked && aiAc.Radar.LockedTarget != null)
                {
                    Vector3 targetPos = aiAc.Radar.LockedTarget.transform.position;
                    DrawCone3D(cam, tp, (targetPos - tp).normalized, Mathf.Min(dist, 220f), 9f, 12,
                        new Color(1.0f, 0.20f, 0.62f, 0.16f), new Color(1.0f, 0.28f, 0.68f, 0.92f));
                    DrawBeam3D(cam, tp, targetPos, Mathf.Clamp(dist * 0.002f, 0.35f, 2.5f),
                        new Color(1.0f, 0.25f, 0.65f, 0.96f), new Color(1.0f, 0.15f, 0.55f, 0.30f));
                }

                if (isAir && (radarLocked || airLabeled < 3))
                {
                    AddLabel(cam, tp + Vector3.up * (markerR * 1.6f), tierTxt, rgb[0], rgb[1], rgb[2], -6);
                    airLabeled++;
                }
                else if (!isAir && vehLabeled < 2 && dist < 12000f)
                {
                    AddLabel(cam, tp + Vector3.up * (markerR * 1.8f), tierTxt, rgb[0], rgb[1], rgb[2], -4);
                    vehLabeled++;
                }
            }

            // Also highlight live AI flares/chaff in 3D!
            var flares = UnityEngine.Object.FindObjectsByType<Flare>(FindObjectsSortMode.None);
            for (int i = 0; i < flares.Length; i++)
            {
                if (flares[i] == null || !flares[i].gameObject.activeInHierarchy) continue;
                DrawRing3D(cam, flares[i].transform.position, cam.transform.forward, 3.2f, 0.26f, 16,
                    new Color(1.0f, 0.85f, 0.22f, 0.92f), 0.18f);
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        //  OPT #5: ZERO-ALLOC HOT PATHS, CACHED WORLDRECORDS & DAMAGE DIRTY-CHECK
        // ════════════════════════════════════════════════════════════════════════
        private void RenderVizZeroAlloc(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, bool isHost, float t, long nativeChecks)
        {
            var jets = new List<UniAircraft>(4) { localAc };
            jets.AddRange(remotes);

            for (int j = 0; j < jets.Count; j++)
            {
                var ac = jets[j];
                Vector3 pos = ac.transform.position;
                Quaternion rot = ac.transform.rotation;
                Vector3 fwd = rot * Vector3.forward;

                // 1) Translucent 3D "Cached WorldRecord" hexagonal energy shield (emerald = 0-alloc cache hit!).
                float pulse = 0.5f + 0.5f * Mathf.Sin(t * 4.5f + j * 1.5f);
                Color shieldEdge = new Color(0.16f, 0.98f, 0.62f, 0.72f + 0.20f * pulse);
                Color shieldFill = new Color(0.12f, 0.90f, 0.55f, 0.09f + 0.04f * pulse);
                DrawPolygonRing3D(cam, pos, Vector3.up, 11.2f, 6, t * 22f + j * 30f, 0.26f, shieldEdge, shieldFill);
                DrawPolygonRing3D(cam, pos, fwd, 9.2f, 6, -t * 18f, 0.20f, new Color(0.28f, 0.86f, 1.0f, 0.65f), new Color(0.20f, 0.75f, 1.0f, 0.05f));

                // 2) Live 3D Damageable Part Skeleton Nodes directly at every wing/fuselage/tail collider transform!
                var parts = ac.GetComponentsInChildren<Damageable>(true);
                int cleanParts = 0, damagedParts = 0;
                for (int p = 0; p < parts.Length && p < 24; p++)
                {
                    var d = parts[p];
                    if (d == null) continue;
                    Vector3 dp = d.transform.position;
                    bool damaged = d.IsDestroyed || d.HitPoints < d.MaxHitpoints;
                    if (damaged) damagedParts++; else cleanParts++;
                    Color nc = damaged ? new Color(1.0f, 0.30f, 0.25f, 0.96f) : new Color(0.22f, 0.98f, 0.78f, 0.86f);
                    DrawOctahedron3D(cam, dp, damaged ? 1.15f : 0.72f, new Color(nc.r, nc.g, nc.b, 0.42f), nc);
                    if (p > 0)
                        DrawBeam3D(cam, pos, dp, 0.09f, new Color(nc.r, nc.g, nc.b, 0.45f), new Color(nc.r, nc.g, nc.b, 0.10f));
                }

                // 3) 3D flight ribbon & high-speed Mach shock-ring when speed > 175 m/s!
                DrawFlightRibbon3D(cam, ac.GetInstanceID(), 1.0f,
                    j == 0 ? new Color(0.18f, 0.96f, 0.65f, 0.38f) : new Color(0.30f, 0.80f, 1.0f, 0.38f),
                    new Color(0.18f, 0.85f, 0.70f, 0.02f));
                var rb = ac.GetComponent<Rigidbody>();
                if (rb != null)
                {
                    float speed = rb.velocity.magnitude;
                    DrawArrow3D(cam, pos, rb.velocity.normalized * Mathf.Clamp(speed * 0.08f, 8f, 22f), 0.22f,
                        new Color(0.35f, 0.90f, 1.0f, 0.92f));
                    if (speed > 175f)
                        DrawCone3D(cam, pos + fwd * 6.5f, -fwd, 13f, 28f, 18,
                            new Color(0.82f, 0.94f, 1.0f, 0.14f), new Color(0.65f, 0.90f, 1.0f, 0.72f));
                }

                if (j == 0)
                {
                    string auditTxt = !isHost && nativeChecks > 0
                        ? $"CACHED RECORD (0 ALLOC · {nativeChecks:N0} CHECKS)"
                        : $"DAMAGE DIRTY-CHECK: {cleanParts} CLEAN (0 B ALLOC)";
                    AddLabel(cam, pos + Vector3.up * 9.5f, auditTxt, 74, 222, 128, -8);
                }
                else
                {
                    AddLabel(cam, pos + Vector3.up * 9.5f,
                        damagedParts > 0 ? $"DAMAGE CAPTURED ({damagedParts} PARTS)" : $"0-ALLOC AUDIT ({cleanParts} PARTS CLEAN)",
                        damagedParts > 0 ? 248 : 56, damagedParts > 0 ? 113 : 189, damagedParts > 0 ? 113 : 248, -8);
                }
            }
        }

        // ════════════════════════════════════════════════════════════════════════
        //  LOW-LEVEL 3D GL DRAWING PRIMITIVES
        // ════════════════════════════════════════════════════════════════════════
        private void RecordTrail(int key, Vector3 pos, int maxPts)
        {
            if (!_vizTrails.TryGetValue(key, out var list))
                _vizTrails[key] = list = new List<Vector3>(maxPts + 2);
            if (list.Count > 0 && (list[list.Count - 1] - pos).sqrMagnitude > 40000f)
                list.Clear();
            list.Add(pos);
            if (list.Count > maxPts) list.RemoveAt(0);
        }

        private List<Target> GatherNearbyTargets(Vector3 anchor, float maxDist, int limit, UniAircraft exclude1, UniAircraft exclude2)
        {
            var all = UnityEngine.Object.FindObjectsByType<Target>(FindObjectsSortMode.None);
            var candidates = new List<(float distSq, Target t)>(32);
            var seenRoots = new HashSet<int>();
            if (exclude1 != null) seenRoots.Add(exclude1.transform.root.GetInstanceID());
            if (exclude2 != null) seenRoots.Add(exclude2.transform.root.GetInstanceID());
            float maxDistSq = maxDist * maxDist;
            for (int i = 0; i < all.Length; i++)
            {
                var tg = all[i];
                if (tg == null || tg.IsDestroyed || !tg.gameObject.activeInHierarchy) continue;
                int rootId = tg.transform.root.GetInstanceID();
                if (!seenRoots.Add(rootId)) continue;
                bool isAir = Target.IsAirTarget(tg.TargetType);
                bool isVeh = tg.GetComponentInParent<JVehicle2>() != null;
                if (!isAir && !isVeh) continue;
                float dSq = (tg.transform.position - anchor).sqrMagnitude;
                if (dSq > maxDistSq) continue;
                // Prioritize air targets & closer targets.
                candidates.Add((isAir ? dSq * 0.25f : dSq, tg));
            }
            candidates.Sort((a, b) => a.distSq.CompareTo(b.distSq));
            var result = new List<Target>(Math.Min(limit, candidates.Count));
            for (int i = 0; i < candidates.Count && result.Count < limit; i++)
                result.Add(candidates[i].t);
            return result;
        }

        private void AddLabel(Camera cam, Vector3 worldPos, string text, int r, int g, int b, int dy = 0)
        {
            if (_vizLabels.Count >= 14) return;
            Vector3 vp = cam.WorldToViewportPoint(worldPos);
            if (vp.z <= 0.5f || vp.x < 0.03f || vp.x > 0.97f || vp.y < 0.06f || vp.y > 0.94f) return;
            _vizLabels.Add(new Viz3DLabel
            {
                x = Math.Round(vp.x, 4),
                y = Math.Round(vp.y, 4),
                text = text,
                color = new[] { r, g, b },
                dy = dy
            });
        }

        private void DrawAircraftHullAndVel(Camera cam, UniAircraft ac, Color edgeCol, Color fillCol)
        {
            Vector3 p = ac.transform.position;
            Quaternion r = ac.transform.rotation;
            DrawOrientedBox3D(cam, p, r, new Vector3(6.2f, 2.3f, 8.2f), 0.16f, edgeCol, fillCol);
            var rb = ac.GetComponent<Rigidbody>();
            Vector3 v = rb != null && rb.velocity.sqrMagnitude > 4f ? rb.velocity.normalized * 16f : r * Vector3.forward * 14f;
            DrawArrow3D(cam, p + r * Vector3.forward * 8.2f, v, 0.22f, edgeCol);
        }

        private void DrawBeam3D(Camera cam, Vector3 a, Vector3 b, float width, Color core, Color glow)
        {
            Vector3 dir = b - a;
            if (dir.sqrMagnitude < 1e-6f) return;
            Vector3 mid = (a + b) * 0.5f;
            Vector3 toCam = (cam.transform.position - mid).normalized;
            Vector3 side = Vector3.Cross(dir, toCam);
            if (side.sqrMagnitude < 1e-6f) side = cam.transform.right;
            side.Normalize();

            _vizMatOverlay.SetPass(0);
            GL.Begin(GL.QUADS);
            // Soft outer glow pass
            Vector3 gw = side * (width * 2.3f);
            GL.Color(glow);
            GL.Vertex(a - gw); GL.Vertex(a + gw); GL.Vertex(b + gw); GL.Vertex(b - gw);
            // Bright inner core pass
            Vector3 cw = side * width;
            GL.Color(core);
            GL.Vertex(a - cw); GL.Vertex(a + cw); GL.Vertex(b + cw); GL.Vertex(b - cw);
            GL.End();
        }

        private void DrawArc3D(Camera cam, Vector3 a, Vector3 b, float arcHeight, float width, int segs,
            Color core, Color glow, float pulsePhase, int pulseCount, float pulseRadius, Color pulseColor)
        {
            Vector3 ctrl = (a + b) * 0.5f + Vector3.up * (arcHeight * 2f);
            Vector3 prev = a;
            for (int i = 1; i <= segs; i++)
            {
                float u = i / (float)segs;
                Vector3 cur = EvalQuadBezier(a, ctrl, b, u);
                DrawBeam3D(cam, prev, cur, width, core, glow);
                prev = cur;
            }
            for (int p = 0; p < pulseCount; p++)
            {
                float u = (pulsePhase + p / (float)pulseCount) % 1f;
                if (u < 0f) u += 1f;
                Vector3 pt = EvalQuadBezier(a, ctrl, b, u);
                DrawOctahedron3D(cam, pt, pulseRadius, new Color(pulseColor.r, pulseColor.g, pulseColor.b, 0.70f), Color.white);
            }
        }

        private static Vector3 EvalQuadBezier(Vector3 a, Vector3 ctrl, Vector3 b, float u)
        {
            float inv = 1f - u;
            return inv * inv * a + 2f * inv * u * ctrl + u * u * b;
        }

        private void DrawRing3D(Camera cam, Vector3 center, Vector3 normal, float radius, float thickness, int segs, Color color, float fillAlpha)
        {
            normal = normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up;
            Vector3 t1 = Vector3.Cross(normal, Mathf.Abs(normal.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
            Vector3 t2 = Vector3.Cross(normal, t1).normalized;

            if (fillAlpha > 0.001f)
            {
                _vizMatOverlay.SetPass(0);
                GL.Begin(GL.TRIANGLES);
                GL.Color(new Color(color.r, color.g, color.b, fillAlpha));
                for (int i = 0; i < segs; i++)
                {
                    float a0 = (i / (float)segs) * Mathf.PI * 2f;
                    float a1 = ((i + 1) / (float)segs) * Mathf.PI * 2f;
                    Vector3 p0 = center + (t1 * Mathf.Cos(a0) + t2 * Mathf.Sin(a0)) * radius;
                    Vector3 p1 = center + (t1 * Mathf.Cos(a1) + t2 * Mathf.Sin(a1)) * radius;
                    GL.Vertex(center); GL.Vertex(p0); GL.Vertex(p1);
                }
                GL.End();
            }

            Color glow = new Color(color.r, color.g, color.b, color.a * 0.28f);
            Vector3 prev = center + t1 * radius;
            for (int i = 1; i <= segs; i++)
            {
                float a = (i / (float)segs) * Mathf.PI * 2f;
                Vector3 cur = center + (t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a)) * radius;
                DrawBeam3D(cam, prev, cur, thickness, color, glow);
                prev = cur;
            }
        }

        private void DrawPolygonRing3D(Camera cam, Vector3 center, Vector3 normal, float radius, int sides, float angleOffsetDeg, float thickness, Color edge, Color fill)
        {
            normal = normal.sqrMagnitude > 1e-6f ? normal.normalized : Vector3.up;
            Vector3 t1 = Vector3.Cross(normal, Mathf.Abs(normal.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
            Vector3 t2 = Vector3.Cross(normal, t1).normalized;
            float off = angleOffsetDeg * Mathf.Deg2Rad;

            if (fill.a > 0.001f)
            {
                _vizMatOverlay.SetPass(0);
                GL.Begin(GL.TRIANGLES);
                GL.Color(fill);
                for (int i = 0; i < sides; i++)
                {
                    float a0 = off + (i / (float)sides) * Mathf.PI * 2f;
                    float a1 = off + ((i + 1) / (float)sides) * Mathf.PI * 2f;
                    GL.Vertex(center);
                    GL.Vertex(center + (t1 * Mathf.Cos(a0) + t2 * Mathf.Sin(a0)) * radius);
                    GL.Vertex(center + (t1 * Mathf.Cos(a1) + t2 * Mathf.Sin(a1)) * radius);
                }
                GL.End();
            }

            Color glow = new Color(edge.r, edge.g, edge.b, edge.a * 0.28f);
            Vector3 prev = center + (t1 * Mathf.Cos(off) + t2 * Mathf.Sin(off)) * radius;
            for (int i = 1; i <= sides; i++)
            {
                float a = off + (i / (float)sides) * Mathf.PI * 2f;
                Vector3 cur = center + (t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a)) * radius;
                DrawBeam3D(cam, prev, cur, thickness, edge, glow);
                prev = cur;
            }
        }

        private void DrawOrientedBox3D(Camera cam, Vector3 c, Quaternion rot, Vector3 h, float thickness, Color edge, Color face)
        {
            Vector3 rx = rot * new Vector3(h.x, 0, 0);
            Vector3 ry = rot * new Vector3(0, h.y, 0);
            Vector3 rz = rot * new Vector3(0, 0, h.z);

            Vector3 p000 = c - rx - ry - rz; Vector3 p100 = c + rx - ry - rz;
            Vector3 p010 = c - rx + ry - rz; Vector3 p110 = c + rx + ry - rz;
            Vector3 p001 = c - rx - ry + rz; Vector3 p101 = c + rx - ry + rz;
            Vector3 p011 = c - rx + ry + rz; Vector3 p111 = c + rx + ry + rz;

            if (face.a > 0.001f)
            {
                _vizMatOverlay.SetPass(0);
                GL.Begin(GL.QUADS);
                GL.Color(face);
                GL.Vertex(p000); GL.Vertex(p100); GL.Vertex(p110); GL.Vertex(p010);
                GL.Vertex(p001); GL.Vertex(p101); GL.Vertex(p111); GL.Vertex(p011);
                GL.Vertex(p000); GL.Vertex(p001); GL.Vertex(p011); GL.Vertex(p010);
                GL.Vertex(p100); GL.Vertex(p101); GL.Vertex(p111); GL.Vertex(p110);
                GL.Vertex(p010); GL.Vertex(p110); GL.Vertex(p111); GL.Vertex(p011);
                GL.Vertex(p000); GL.Vertex(p100); GL.Vertex(p101); GL.Vertex(p001);
                GL.End();
            }

            Color glow = new Color(edge.r, edge.g, edge.b, edge.a * 0.25f);
            DrawBeam3D(cam, p000, p100, thickness, edge, glow); DrawBeam3D(cam, p010, p110, thickness, edge, glow);
            DrawBeam3D(cam, p001, p101, thickness, edge, glow); DrawBeam3D(cam, p011, p111, thickness, edge, glow);
            DrawBeam3D(cam, p000, p010, thickness, edge, glow); DrawBeam3D(cam, p100, p110, thickness, edge, glow);
            DrawBeam3D(cam, p001, p011, thickness, edge, glow); DrawBeam3D(cam, p101, p111, thickness, edge, glow);
            DrawBeam3D(cam, p000, p001, thickness, edge, glow); DrawBeam3D(cam, p100, p101, thickness, edge, glow);
            DrawBeam3D(cam, p010, p011, thickness, edge, glow); DrawBeam3D(cam, p110, p111, thickness, edge, glow);
        }

        private void DrawOctahedron3D(Camera cam, Vector3 c, float r, Color fill, Color wire)
        {
            Vector3 top = c + Vector3.up * r;
            Vector3 bot = c - Vector3.up * r;
            Vector3 px = c + Vector3.right * r; Vector3 nx = c - Vector3.right * r;
            Vector3 pz = c + Vector3.forward * r; Vector3 nz = c - Vector3.forward * r;

            _vizMatOverlay.SetPass(0);
            GL.Begin(GL.TRIANGLES);
            GL.Color(fill);
            GL.Vertex(top); GL.Vertex(px); GL.Vertex(pz);
            GL.Vertex(top); GL.Vertex(pz); GL.Vertex(nx);
            GL.Vertex(top); GL.Vertex(nx); GL.Vertex(nz);
            GL.Vertex(top); GL.Vertex(nz); GL.Vertex(px);
            GL.Vertex(bot); GL.Vertex(pz); GL.Vertex(px);
            GL.Vertex(bot); GL.Vertex(nx); GL.Vertex(pz);
            GL.Vertex(bot); GL.Vertex(nz); GL.Vertex(nx);
            GL.Vertex(bot); GL.Vertex(px); GL.Vertex(nz);
            GL.End();

            GL.Begin(GL.LINES);
            GL.Color(wire);
            GL.Vertex(top); GL.Vertex(px); GL.Vertex(top); GL.Vertex(nx); GL.Vertex(top); GL.Vertex(pz); GL.Vertex(top); GL.Vertex(nz);
            GL.Vertex(bot); GL.Vertex(px); GL.Vertex(bot); GL.Vertex(nx); GL.Vertex(bot); GL.Vertex(pz); GL.Vertex(bot); GL.Vertex(nz);
            GL.Vertex(px); GL.Vertex(pz); GL.Vertex(pz); GL.Vertex(nx); GL.Vertex(nx); GL.Vertex(nz); GL.Vertex(nz); GL.Vertex(px);
            GL.End();
        }

        private void DrawCone3D(Camera cam, Vector3 apex, Vector3 dir, float length, float halfAngleDeg, int segs, Color fill, Color edge)
        {
            dir = dir.sqrMagnitude > 1e-6f ? dir.normalized : Vector3.forward;
            Vector3 t1 = Vector3.Cross(dir, Mathf.Abs(dir.y) > 0.9f ? Vector3.right : Vector3.up).normalized;
            Vector3 t2 = Vector3.Cross(dir, t1).normalized;
            float baseR = length * Mathf.Tan(halfAngleDeg * Mathf.Deg2Rad);
            Vector3 baseC = apex + dir * length;

            _vizMatOverlay.SetPass(0);
            GL.Begin(GL.TRIANGLES);
            GL.Color(fill);
            for (int i = 0; i < segs; i++)
            {
                float a0 = (i / (float)segs) * Mathf.PI * 2f;
                float a1 = ((i + 1) / (float)segs) * Mathf.PI * 2f;
                Vector3 p0 = baseC + (t1 * Mathf.Cos(a0) + t2 * Mathf.Sin(a0)) * baseR;
                Vector3 p1 = baseC + (t1 * Mathf.Cos(a1) + t2 * Mathf.Sin(a1)) * baseR;
                GL.Vertex(apex); GL.Vertex(p0); GL.Vertex(p1);
            }
            GL.End();

            Color glow = new Color(edge.r, edge.g, edge.b, edge.a * 0.25f);
            DrawRing3D(cam, baseC, dir, baseR, Mathf.Clamp(baseR * 0.03f, 0.14f, 0.8f), segs, edge, 0f);
            for (int i = 0; i < 4; i++)
            {
                float a = (i / 4f) * Mathf.PI * 2f;
                Vector3 bp = baseC + (t1 * Mathf.Cos(a) + t2 * Mathf.Sin(a)) * baseR;
                DrawBeam3D(cam, apex, bp, Mathf.Clamp(baseR * 0.025f, 0.12f, 0.6f), edge, glow);
            }
        }

        private void DrawArrow3D(Camera cam, Vector3 origin, Vector3 vec, float thickness, Color color)
        {
            float len = vec.magnitude;
            if (len < 0.2f) return;
            Vector3 dir = vec / len;
            Vector3 tip = origin + vec;
            Vector3 headBase = tip - dir * Mathf.Min(len * 0.25f, 2.8f);
            DrawBeam3D(cam, origin, headBase, thickness, color, new Color(color.r, color.g, color.b, color.a * 0.25f));
            DrawCone3D(cam, tip, -dir, (tip - headBase).magnitude, 24f, 8, new Color(color.r, color.g, color.b, 0.65f), color);
        }

        private void DrawGridPlane3D(Camera cam, Vector3 center, Vector3 right, Vector3 fwd, float halfSize, float step, Color color)
        {
            _vizMatOverlay.SetPass(0);
            GL.Begin(GL.LINES);
            GL.Color(color);
            for (float d = -halfSize; d <= halfSize + 0.01f; d += step)
            {
                GL.Vertex(center + right * d - fwd * halfSize);
                GL.Vertex(center + right * d + fwd * halfSize);
                GL.Vertex(center + fwd * d - right * halfSize);
                GL.Vertex(center + fwd * d + right * halfSize);
            }
            GL.End();
        }

        private void DrawFlightRibbon3D(Camera cam, int key, float halfWidth, Color headColor, Color tailColor)
        {
            if (!_vizTrails.TryGetValue(key, out var list) || list.Count < 2) return;
            _vizMatOverlay.SetPass(0);
            GL.Begin(GL.QUADS);
            int n = list.Count;
            for (int i = 0; i < n - 1; i++)
            {
                float u0 = i / (float)(n - 1);
                float u1 = (i + 1) / (float)(n - 1);
                Vector3 p0 = list[i];
                Vector3 p1 = list[i + 1];
                Vector3 dir = p1 - p0;
                if (dir.sqrMagnitude < 1e-4f || dir.sqrMagnitude > 25000f) continue;
                Vector3 side = Vector3.Cross(dir, (cam.transform.position - p0).normalized).normalized;
                float w0 = halfWidth * (0.25f + 0.75f * u0);
                float w1 = halfWidth * (0.25f + 0.75f * u1);
                Color c0 = Color.Lerp(tailColor, headColor, u0);
                Color c1 = Color.Lerp(tailColor, headColor, u1);
                GL.Color(c0); GL.Vertex(p0 - side * w0); GL.Vertex(p0 + side * w0);
                GL.Color(c1); GL.Vertex(p1 + side * w1); GL.Vertex(p1 - side * w1);
            }
            GL.End();
        }
    }
}
