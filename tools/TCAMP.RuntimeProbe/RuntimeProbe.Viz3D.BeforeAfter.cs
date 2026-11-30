using System;
using System.Collections.Generic;
using Falcon.Damage;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using UnityEngine;
using Flare = Falcon.Targeting.Flare;

namespace TCAMP.RuntimeProbe
{
    public sealed partial class RuntimeProbe
    {
        /// <summary>
        /// Ultra-clean, plain-English Before (Left, Red = The Issue) vs After (Right, Green = The Fix)
        /// 3D in-game system visualizations rendered on the EXACT same live 3D TCA scene & camera.
        /// </summary>
        private void RenderVizBeforeAfter(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            switch (_vizMode)
            {
                case "ba_deltas":
                    RenderBA_Deltas(cam, localAc, remotes, t, isAfter);
                    break;
                case "ba_batching":
                    RenderBA_Batching(cam, localAc, remotes, t, isAfter);
                    break;
                case "ba_packing":
                    RenderBA_Packing(cam, localAc, remotes, t, isAfter);
                    break;
                case "ba_cadence":
                    RenderBA_Cadence(cam, localAc, remotes, t, isAfter);
                    break;
                case "ba_zeroalloc":
                    RenderBA_ZeroAlloc(cam, localAc, remotes, t, isAfter);
                    break;
            }
        }

        // ── 1. FULL COPIES (250 B) vs TINY MOVEMENT DELTAS (42 B) ───────────
        private void RenderBA_Deltas(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;
            if (peerAc == null) return;

            Vector3 hp = localAc.transform.position;
            Vector3 cp = peerAc.transform.position;
            Vector3 mid = (hp + cp) * 0.5f;
            float gap = Vector3.Distance(hp, cp);
            float arcH = Mathf.Clamp(gap * 0.30f, 7.5f, 15f);
            Vector3 a = hp + Vector3.up * 2.2f;
            Vector3 b = cp + Vector3.up * 2.2f;
            Vector3 ctrl = (a + b) * 0.5f + Vector3.up * (arcH * 2f);
            Vector3 arcTop = mid + Vector3.up * (arcH + 2.2f);

            if (!isAfter)
            {
                // BEFORE: Thick red stream flooding giant chunky 250 B full-copy blocks nonstop!
                DrawArc3D(cam, a, b, arcH, 0.42f, 22,
                    new Color(0.98f, 0.28f, 0.28f, 0.88f), new Color(0.95f, 0.16f, 0.16f, 0.24f),
                    pulsePhase: 0f, pulseCount: 0, pulseRadius: 0f, pulseColor: Color.red);

                for (int i = 0; i < 4; i++)
                {
                    float u = (t * 0.85f + i * 0.25f) % 1f;
                    Vector3 pt = EvalQuadBezier(a, ctrl, b, u);
                    Quaternion spin = Quaternion.Euler(t * 45f + i * 50f, t * 70f, 0f);
                    DrawOrientedBox3D(cam, pt, spin, new Vector3(2.4f, 1.7f, 2.4f), 0.16f,
                        new Color(1.0f, 0.38f, 0.32f, 0.96f), new Color(0.95f, 0.18f, 0.18f, 0.34f));
                }
                AddLabel(cam, arcTop + Vector3.up * 4.2f, "Big 250 B Full Copy (every update)", 248, 113, 113, -4);
            }
            else
            {
                // AFTER: One calm gold ring (static info sent once) + sleek tiny 42 B green dots!
                DrawRing3D(cam, hp, Vector3.up, 9.5f, 0.22f, 32, new Color(0.98f, 0.80f, 0.25f, 0.80f), 0.05f);
                AddLabel(cam, hp + Vector3.down * 4.2f, "Jet Info Sent Once", 251, 191, 36, 12);

                DrawArc3D(cam, a, b, arcH, 0.22f, 22,
                    new Color(0.20f, 0.98f, 0.62f, 0.92f), new Color(0.12f, 0.85f, 0.52f, 0.20f),
                    pulsePhase: t * 1.15f, pulseCount: 5, pulseRadius: 0.72f,
                    pulseColor: new Color(0.55f, 1.0f, 0.80f, 1.0f));
                AddLabel(cam, arcTop + Vector3.up * 2.5f, "Tiny 42 B Move Only (6x smaller)", 74, 222, 128, -4);
            }
        }

        // ── 2. MANY SEPARATE PACKETS vs 1 COMBINED BATCH ────────────────────
        private void RenderBA_Batching(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;
            Vector3 hp = localAc.transform.position;
            Vector3 cp = peerAc != null ? peerAc.transform.position : hp + localAc.transform.right * 30f;
            var targets = GatherNearbyTargets(hp, 24000f, 12, localAc, peerAc);

            if (!isAfter)
            {
                // BEFORE: Fan out 6 visibly separate chaotic red packet arcs from Host -> Client (plus live unit feeds)
                // so the viewer IMMEDIATELY sees "many separate packets" vs "1 combined packet"!
                Color redCore = new Color(0.98f, 0.30f, 0.26f, 0.88f);
                Color redGlow = new Color(0.95f, 0.18f, 0.15f, 0.20f);

                for (int k = 0; k < 6; k++)
                {
                    float hArc = 4.5f + k * 3.2f;
                    Vector3 offsetY = Vector3.up * (1.2f + k * 0.45f);
                    DrawArc3D(cam, hp + offsetY, cp + offsetY, hArc, 0.20f, 16,
                        redCore, redGlow, pulsePhase: t * (1.15f + k * 0.14f) + k * 0.21f, pulseCount: 2,
                        pulseRadius: 0.92f, pulseColor: new Color(1.0f, 0.50f, 0.36f, 0.98f));
                }
                for (int i = 0; i < Math.Min(targets.Count, 6); i++)
                {
                    Vector3 tp = targets[i].transform.position + Vector3.up * 3f;
                    DrawBeam3D(cam, tp, hp + Vector3.up * 2f, 0.16f, new Color(1f, 0.40f, 0.30f, 0.55f), redGlow);
                }
                AddLabel(cam, (hp + cp) * 0.5f + Vector3.up * 22.5f, "Many Separate Packets (High Overhead!)", 248, 113, 113, -4);
            }
            else
            {
                // AFTER: Calm feeder lines merge into ONE green Hub above Host -> ONE single clean beam to Client!
                Vector3 hub = hp + Vector3.up * 12.5f;
                DrawPolygonRing3D(cam, hub, Vector3.up, 6.2f, 6, t * 35f, 0.30f,
                    new Color(0.20f, 0.98f, 0.68f, 0.96f), new Color(0.12f, 0.85f, 0.58f, 0.18f));
                DrawBeam3D(cam, hp + Vector3.up * 2f, hub, 0.20f,
                    new Color(0.25f, 0.95f, 0.72f, 0.85f), new Color(0.12f, 0.80f, 0.60f, 0.18f));

                Color calmFeed = new Color(0.35f, 0.84f, 1.0f, 0.62f);
                Color calmGlow = new Color(0.20f, 0.72f, 1.0f, 0.12f);
                for (int i = 0; i < targets.Count; i++)
                {
                    Vector3 tp = targets[i].transform.position + Vector3.up * 3f;
                    DrawBeam3D(cam, tp, hub, 0.16f, calmFeed, calmGlow);
                }

                // ONE clean combined beam from Hub -> Client!
                DrawArc3D(cam, hub, cp + Vector3.up * 2.5f, 8.5f, 0.44f, 18,
                    new Color(0.20f, 1.0f, 0.64f, 0.98f), new Color(0.10f, 0.88f, 0.52f, 0.28f),
                    pulsePhase: t * 0.95f, pulseCount: 2, pulseRadius: 1.35f,
                    pulseColor: new Color(0.75f, 1.0f, 0.88f, 1.0f));

                AddLabel(cam, hub + Vector3.up * 4.5f, "Bundles All Units Together", 56, 189, 248, -6);
                AddLabel(cam, (hub + cp) * 0.5f + Vector3.up * 6.5f, "1 Combined Packet", 74, 222, 128, -4);
            }
        }

        // ── 3. HEAVY DATA & COARSE TURNS vs COMPACT PRECISION PACKING ───────
        private void RenderBA_Packing(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            Vector3 pos = localAc.transform.position;
            Quaternion rot = localAc.transform.rotation;
            Vector3 up = rot * Vector3.up;
            Vector3 right = rot * Vector3.right;
            Vector3 fwd = rot * Vector3.forward;

            // Smooth sweep angle vs visibly stepped coarse angle (clearly illustrates 4x coarser quantization!)
            float smoothDeg = (t * 95f) % 360f;
            float coarseDeg = Mathf.Floor(smoothDeg / 18f) * 18f; // Visibly ticks/snaps in coarse steps!

            if (!isAfter)
            {
                // BEFORE: Bulky red wireframe box + thick coarse-stepping red angle ring + chunky red missile blocks!
                DrawOrientedBox3D(cam, pos, rot, new Vector3(9.2f, 4.4f, 10.5f), 0.22f,
                    new Color(0.98f, 0.34f, 0.30f, 0.85f), new Color(0.95f, 0.20f, 0.20f, 0.14f));
                // Coarse-stepped polygon ring (12 chunky sides) + snapping pointer arrow
                DrawPolygonRing3D(cam, pos, up, 12.2f, 12, 0f, 0.28f,
                    new Color(1.0f, 0.45f, 0.32f, 0.90f), new Color(0.95f, 0.22f, 0.18f, 0.05f));
                float rad = coarseDeg * Mathf.Deg2Rad;
                Vector3 snapDir = (right * Mathf.Cos(rad) + fwd * Mathf.Sin(rad)).normalized;
                DrawArrow3D(cam, pos, snapDir * 12.2f, 0.30f, new Color(1.0f, 0.30f, 0.25f, 0.98f));

                AddLabel(cam, pos + up * 7.8f, "Heavy Data · Coarser Steps", 248, 113, 113, -6);

                // Live missiles & flares shown as bulky red blocks
                bool taggedOrd = false;
                var munitions = UnityEngine.Object.FindObjectsByType<Munition>(FindObjectsSortMode.None);
                for (int i = 0; i < munitions.Length; i++)
                {
                    var m = munitions[i];
                    if (m == null || !m.IsLaunched || !m.gameObject.activeInHierarchy) continue;
                    DrawOrientedBox3D(cam, m.transform.position, m.transform.rotation, new Vector3(3.4f, 3.4f, 5.2f), 0.22f,
                        new Color(1.0f, 0.32f, 0.28f, 0.95f), new Color(0.95f, 0.18f, 0.18f, 0.32f));
                    if (!taggedOrd) { AddLabel(cam, m.transform.position + Vector3.up * 6f, "Bloated Missile Data", 248, 113, 113, -4); taggedOrd = true; }
                }
                var flares = UnityEngine.Object.FindObjectsByType<Flare>(FindObjectsSortMode.None);
                for (int i = 0; i < flares.Length; i++)
                {
                    var fl = flares[i];
                    if (fl == null || !fl.gameObject.activeInHierarchy) continue;
                    DrawOrientedBox3D(cam, fl.transform.position, Quaternion.identity, new Vector3(2.2f, 2.2f, 2.2f), 0.18f,
                        new Color(1.0f, 0.42f, 0.25f, 0.88f), new Color(0.95f, 0.25f, 0.15f, 0.25f));
                }
            }
            else
            {
                // AFTER: Sleek ultra-smooth 48-seg green precision ring + smooth gliding needle + tiny crisp missile/flare markers!
                DrawRing3D(cam, pos, up, 10.6f, 0.22f, 48, new Color(0.20f, 0.98f, 0.62f, 0.95f), 0.04f);
                DrawRing3D(cam, pos, fwd, 9.2f, 0.18f, 48, new Color(0.30f, 0.85f, 1.0f, 0.82f), 0.02f);
                float rad = smoothDeg * Mathf.Deg2Rad;
                Vector3 smoothDir = (right * Mathf.Cos(rad) + fwd * Mathf.Sin(rad)).normalized;
                DrawArrow3D(cam, pos, smoothDir * 10.6f, 0.22f, new Color(0.35f, 1.0f, 0.72f, 0.98f));

                AddLabel(cam, pos + up * 7.8f, "3x Smaller Data · 4x Smoother", 74, 222, 128, -6);

                bool taggedOrd = false;
                var munitions = UnityEngine.Object.FindObjectsByType<Munition>(FindObjectsSortMode.None);
                for (int i = 0; i < munitions.Length; i++)
                {
                    var m = munitions[i];
                    if (m == null || !m.IsLaunched || !m.gameObject.activeInHierarchy) continue;
                    Vector3 mp = m.transform.position;
                    DrawOctahedron3D(cam, mp, 2.0f, new Color(0.20f, 1.0f, 0.65f, 0.65f), Color.white);
                    if (m.HasSeeker && m.Seeker.IsTracking && m.Target != null)
                        DrawBeam3D(cam, mp, m.Target.transform.position, 0.18f,
                            new Color(0.25f, 0.98f, 0.70f, 0.92f), new Color(0.15f, 0.85f, 0.55f, 0.18f));
                    if (!taggedOrd) { AddLabel(cam, mp + Vector3.up * 5f, "Tiny 34 B Missile", 74, 222, 128, -4); taggedOrd = true; }
                }
                var flares = UnityEngine.Object.FindObjectsByType<Flare>(FindObjectsSortMode.None);
                for (int i = 0; i < flares.Length; i++)
                {
                    var fl = flares[i];
                    if (fl == null || !fl.gameObject.activeInHierarchy) continue;
                    DrawRing3D(cam, fl.transform.position, cam.transform.forward, 1.8f, 0.18f, 16,
                        new Color(1.0f, 0.85f, 0.25f, 0.95f), 0.18f);
                }
            }
        }

        // ── 4. EQUAL RATE EVERYWHERE vs SMART DISTANCE & THREAT PRIORITY ────
        private void RenderBA_Cadence(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            Vector3 anchor = localAc.transform.position;
            UniAircraft peerAc = remotes.Count > 0 ? remotes[0] : null;
            var targets = GatherNearbyTargets(anchor, 42000f, 26, localAc, peerAc);

            if (!isAfter)
            {
                // BEFORE: EVERY single AI jet and far-away vehicle blasts rapid RED spam beams at the player!
                Color redCore = new Color(1.0f, 0.28f, 0.28f, 0.86f);
                Color redGlow = new Color(0.95f, 0.15f, 0.15f, 0.22f);
                DrawRing3D(cam, anchor - Vector3.up * 3f, Vector3.up, 32f, 0.30f, 40, redCore, 0.06f);

                int spamBeams = 0;
                for (int i = 0; i < targets.Count; i++)
                {
                    var tg = targets[i];
                    Vector3 tp = tg.transform.position;
                    float dist = Vector3.Distance(anchor, tp);
                    float r = Mathf.Clamp(dist * 0.015f, 4f, 80f);
                    DrawOctahedron3D(cam, tp, r, new Color(1f, 0.22f, 0.22f, 0.45f), redCore);

                    if (spamBeams < 16)
                    {
                        DrawArc3D(cam, tp, anchor, Mathf.Clamp(dist * 0.04f, 6f, 120f),
                            Mathf.Clamp(dist * 0.0012f, 0.26f, 1.8f), 12,
                            redCore, redGlow, pulsePhase: t * 1.9f + i * 0.13f, pulseCount: 2,
                            pulseRadius: Mathf.Clamp(dist * 0.008f, 1.4f, 24f), pulseColor: new Color(1f, 0.55f, 0.45f, 0.98f));
                        spamBeams++;
                    }
                }
                AddLabel(cam, anchor + Vector3.up * 11f, "Every Far & Idle Unit Spams Full Speed!", 248, 113, 113, -6);
            }
            else
            {
                // AFTER: Calm concentric zones — far units stay quiet blue dots; ONLY nearby/locking enemy lights up!
                DrawRing3D(cam, anchor - Vector3.up * 3f, Vector3.up, 28f, 0.34f, 44, new Color(0.18f, 0.98f, 0.58f, 0.92f), 0.07f);
                DrawRing3D(cam, anchor - Vector3.up * 4f, Vector3.up, 110f, 0.26f, 56, new Color(0.38f, 0.68f, 0.98f, 0.52f), 0.02f);

                bool labeledLock = false;
                bool labeledFar = false;
                for (int i = 0; i < targets.Count; i++)
                {
                    var tg = targets[i];
                    Vector3 tp = tg.transform.position;
                    float dist = Vector3.Distance(anchor, tp);
                    bool isAir = Target.IsAirTarget(tg.TargetType);
                    var aiAc = isAir ? tg.GetComponentInParent<UniAircraft>() : null;
                    bool radarLocked = aiAc != null && aiAc.Radar != null && aiAc.Radar.IsActive && aiAc.Radar.LockedTarget != null;

                    float r = Mathf.Clamp(dist * 0.014f, 4f, 75f);
                    if (radarLocked)
                    {
                        Color pink = new Color(1.0f, 0.24f, 0.68f, 0.98f);
                        DrawOctahedron3D(cam, tp, r * 1.25f, new Color(1f, 0.22f, 0.65f, 0.55f), Color.white);
                        Vector3 targetPos = aiAc.Radar.LockedTarget.transform.position;
                        DrawCone3D(cam, tp, (targetPos - tp).normalized, Mathf.Min(dist, 240f), 9f, 12,
                            new Color(1.0f, 0.22f, 0.64f, 0.22f), pink);
                        DrawBeam3D(cam, tp, targetPos, Mathf.Clamp(dist * 0.002f, 0.35f, 2.2f), pink,
                            new Color(1.0f, 0.18f, 0.58f, 0.30f));
                        if (!labeledLock)
                        {
                            AddLabel(cam, tp + Vector3.up * (r * 1.8f), "Locking Enemy: Full Speed!", 244, 114, 182, -6);
                            labeledLock = true;
                        }
                    }
                    else if (isAir && dist <= 10000f)
                    {
                        Color green = new Color(0.22f, 0.98f, 0.65f, 0.92f);
                        DrawOctahedron3D(cam, tp, r, new Color(0.18f, 0.92f, 0.58f, 0.40f), green);
                    }
                    else
                    {
                        // Calm dim blue dot — NO beam, NO spam!
                        Color calmBlue = new Color(0.42f, 0.68f, 0.98f, 0.55f);
                        DrawOctahedron3D(cam, tp, r * 0.65f, new Color(0.35f, 0.60f, 0.95f, 0.24f), calmBlue);
                        if (!labeledFar && dist > 9000f)
                        {
                            AddLabel(cam, tp + Vector3.up * (r * 1.4f), "Far Units: Calm & Slow", 147, 197, 253, -4);
                            labeledFar = true;
                        }
                    }
                }
                AddLabel(cam, anchor + cam.transform.right * 24f - Vector3.up * 2f, "Nearby Zone: Fast", 74, 222, 128, 8);
            }
        }

        // ── 5. REBUILDING TEMP MEMORY EVERY FRAME vs REUSING CLEAN CACHE ────
        private void RenderBA_ZeroAlloc(Camera cam, UniAircraft localAc, List<UniAircraft> remotes, float t, bool isAfter)
        {
            var jets = new List<UniAircraft>(2) { localAc };
            if (remotes.Count > 0) jets.Add(remotes[0]);

            for (int j = 0; j < jets.Count; j++)
            {
                var ac = jets[j];
                Vector3 pos = ac.transform.position;
                var parts = ac.GetComponentsInChildren<Damageable>(true);

                if (!isAfter)
                {
                    // BEFORE: Flashing chaotic red/orange garbage cubes bursting out of every jet part nonstop!
                    float flash = 0.5f + 0.5f * Mathf.Sin(t * 28f + j * 2f);
                    DrawRing3D(cam, pos, Vector3.up, 11.5f + flash * 1.4f, 0.28f, 24,
                        new Color(1.0f, 0.26f, 0.22f, 0.65f + 0.30f * flash), 0.10f);

                    for (int p = 0; p < parts.Length && p < 12; p++)
                    {
                        if (parts[p] == null) continue;
                        Vector3 dp = parts[p].transform.position;
                        // Animated red "memory trash" cube popping outward & falling away continuously
                        float life = (t * 2.2f + p * 0.17f + j * 0.31f) % 1f;
                        float angle = p * 2.399f + j * 1.1f;
                        Vector3 burst = new Vector3(Mathf.Cos(angle) * life * 6.5f, life * 4.5f - life * life * 6.0f, Mathf.Sin(angle) * life * 6.5f);
                        Vector3 cubePos = dp + burst;
                        float alpha = (1f - life) * 0.95f;
                        Quaternion spin = Quaternion.Euler(t * 140f + p * 40f, t * 180f, 0f);
                        DrawOrientedBox3D(cam, cubePos, spin, Vector3.one * (0.85f * (1f - life * 0.3f)), 0.10f,
                            new Color(1.0f, 0.38f, 0.24f, alpha), new Color(0.95f, 0.18f, 0.18f, alpha * 0.45f));
                    }
                    if (j == 0)
                        AddLabel(cam, pos + Vector3.up * 10.5f, "Creates & Dumps Temp Memory Every Frame", 248, 113, 113, -6);
                }
                else
                {
                    // AFTER: Calm steady emerald halo + peaceful clean dots on each part — ZERO bursts, ZERO trash!
                    DrawPolygonRing3D(cam, pos, Vector3.up, 10.2f, 6, t * 14f + j * 30f, 0.24f,
                        new Color(0.20f, 0.98f, 0.65f, 0.86f), new Color(0.12f, 0.88f, 0.55f, 0.08f));

                    for (int p = 0; p < parts.Length && p < 12; p++)
                    {
                        if (parts[p] == null) continue;
                        Vector3 dp = parts[p].transform.position;
                        DrawOctahedron3D(cam, dp, 0.62f, new Color(0.20f, 0.98f, 0.72f, 0.48f),
                            new Color(0.45f, 1.0f, 0.82f, 0.92f));
                    }
                    if (j == 0)
                        AddLabel(cam, pos + Vector3.up * 10.5f, "Reuses Cached Memory (Zero Garbage)", 74, 222, 128, -6);
                }
            }
        }
    }
}
