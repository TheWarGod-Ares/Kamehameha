using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BlackMagicAPI.Modules.Spells;
using BlackMagicAPI.Network;
using FishNet;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Networking;

namespace Kamehameha
{
    public class KamehamehaLogic : SpellLogic
    {
        private const float CHARGE_DURATION  = 10f;   // seconds of wind-up before firing
        private const float POST_BLAST_HOLD   = 8f;    // seconds to stay airborne after blast fires
        private const float RISE_TIME        = 0.7f;  // seconds of upward flight before hold
        private const float RISE_SPEED       = 12f;   // m/s upward launch (velocity.y units/s)
        private const float BEAM_RANGE       = 80f;   // max reach of the fireball chain
        private const float EYE_HEIGHT       = 1.5f;  // eye offset above feet
        private const float FIREBALL_SPACING = 3.5f;  // metres between each dark blast
        private const float FIREBALL_DELAY   = 0.27f; // seconds between blasts — ~22 steps × 0.27s ≈ 6s

        // Harmony patch: players currently being levitated by Kamehameha.
        // UpdateGravity is suppressed for these players so we can control velocity.y.
        internal static readonly HashSet<PlayerMovement> s_levitatingPlayers =
            new HashSet<PlayerMovement>();

        // PlayerMovement.velocity — the Vector3 that CharacterController.Move() reads from.
        private static readonly FieldInfo s_velocityField =
            typeof(PlayerMovement).GetField("velocity",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        [HarmonyPatch(typeof(PlayerMovement), "UpdateGravity")]
        private static class PatchUpdateGravity
        {
            // Returning false skips the original UpdateGravity method entirely,
            // preventing gravity from accumulating in velocity.y while levitating.
            static bool Prefix(PlayerMovement __instance) =>
                __instance != null && s_levitatingPlayers.Contains(__instance)
                    ? false   // skip gravity
                    : true;   // run normally
        }

        // Track the caster this instance is currently levitating so OnDestroy can clean up.
        private PlayerMovement _activeCaster;

        private void OnDestroy()
        {
            if (_activeCaster != null)
                s_levitatingPlayers.Remove(_activeCaster);
            _activeCaster = null;
        }

        // ── SERVER: begin charge sequence ────────────────────────────────────────
        public override bool CastSpell(
            PlayerMovement caster,
            PageController page,
            Vector3        spawnPos,
            Vector3        viewDirectionVector,
            int            castingLevel)
        {
            StartCoroutine(KamehamehaRoutine(caster));
            return true;
        }

        // ── SERVER → ALL CLIENTS: write cast origin + direction ──────────────────
        public override void WriteData(
            DataWriter     writer,
            PageController page,
            PlayerMovement caster,
            Vector3        spawnPos,
            Vector3        viewDirectionVector,
            int            level)
        {
            writer.Write(spawnPos.x); writer.Write(spawnPos.y); writer.Write(spawnPos.z);
            writer.Write(viewDirectionVector.x);
            writer.Write(viewDirectionVector.y);
            writer.Write(viewDirectionVector.z);
        }

        // ── ALL CLIENTS: play charge sound and show visual wave ──────────────────
        public override void SyncData(object[] values)
        {
            if (IsPrefab) return;
            try
            {
                var origin = new Vector3(
                    Convert.ToSingle(values[0]),
                    Convert.ToSingle(values[1]),
                    Convert.ToSingle(values[2]));
                var direction = new Vector3(
                    Convert.ToSingle(values[3]),
                    Convert.ToSingle(values[4]),
                    Convert.ToSingle(values[5]));
                StartCoroutine(PlayChargeSequence(origin, direction));
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError("[Kamehameha] SyncData error: " + e.Message);
            }
        }

        // ── SERVER: float the caster, wait for charge, then fire fireball chain ──
        private IEnumerator KamehamehaRoutine(PlayerMovement caster)
        {
            // Cache the Dark Blast spell prefab via any PageController in memory.
            // This is used by PlayChargeSequence (all clients) for damage + visuals.
            if (s_darkBlastPrefab == null)
            {
                foreach (PageController pc in Resources.FindObjectsOfTypeAll<PageController>())
                {
                    var prefab = pc.spellprefab;
                    if (prefab != null && prefab.GetComponent<DarkBlastController>() != null)
                    {
                        s_darkBlastPrefab = prefab;
                        break;
                    }
                }
            }

            UnityEngine.Debug.Log("[Kamehameha] Charge start | darkBlastPrefab=" +
                (s_darkBlastPrefab != null ? s_darkBlastPrefab.name : "none"));

            // ── Phase 1: Rise ──────────────────────────────────────────────────
            // The game uses CharacterController.Move() driven by PlayerMovement.velocity.
            // We Harmony-patch UpdateGravity to skip it (no gravity accumulation),
            // then write velocity.y directly so UpdateMovement lifts the caster.
            s_levitatingPlayers.Add(caster);
            _activeCaster = caster;

            float riseElapsed = 0f;
            while (riseElapsed < RISE_TIME)
            {
                if (caster == null) { s_levitatingPlayers.Remove(caster); _activeCaster = null; yield break; }
                if (s_velocityField != null)
                {
                    var v = (Vector3)s_velocityField.GetValue(caster);
                    v.y = RISE_SPEED;
                    s_velocityField.SetValue(caster, v);
                }
                riseElapsed += Time.deltaTime;
                yield return null;
            }

            // ── Phase 2: Hold altitude during charge ───────────────────────────
            // Zero velocity.y every frame; UpdateGravity is still suppressed.
            float holdElapsed = 0f;
            while (holdElapsed < CHARGE_DURATION - RISE_TIME)
            {
                if (caster == null) { s_levitatingPlayers.Remove(caster); _activeCaster = null; yield break; }
                if (s_velocityField != null)
                {
                    var v = (Vector3)s_velocityField.GetValue(caster);
                    v.y = 0f;
                    s_velocityField.SetValue(caster, v);
                }
                holdElapsed += Time.deltaTime;
                yield return null;
            }

            // ── Phase 3: Hold airborne during the rolling blast (8 seconds) ────────
            // PlayChargeSequence fires the dark blast wave for ~6s.
            // The caster floats for the full 8s, landing 2s after the wave finishes.
            float blastHoldElapsed = 0f;
            while (blastHoldElapsed < POST_BLAST_HOLD)
            {
                if (caster == null) { s_levitatingPlayers.Remove(caster); _activeCaster = null; yield break; }
                if (s_velocityField != null)
                {
                    var v = (Vector3)s_velocityField.GetValue(caster);
                    v.y = 0f;
                    s_velocityField.SetValue(caster, v);
                }
                blastHoldElapsed += Time.deltaTime;
                yield return null;
            }

            // ── Phase 4: Restore gravity ───────────────────────────────────────
            s_levitatingPlayers.Remove(caster);
            _activeCaster = null;
            if (caster != null) s_velocityField?.SetValue(caster, Vector3.zero);
        }

        // ── ALL CLIENTS: charge sound + growing blue glow + rolling visual wave ──
        // The sound plays for CHARGE_DURATION then the visual wave rolls outward.
        // Direction is captured at fire-time from the live caster transform (synced
        // by FishNet) so it matches whatever direction they were facing at release.
        private IEnumerator PlayChargeSequence(Vector3 castOrigin, Vector3 castDir)
        {
            if (castDir.sqrMagnitude < 0.001f) castDir = Vector3.forward;
            castDir = castDir.normalized;

            Transform casterTf = FindNearestPlayer(castOrigin);
            bool      isCaster = IsLocalCaster(casterTf);

            // Find a particle material early so blue impacts are textured
            if (s_particleMat == null)
                foreach (var psr in FindObjectsOfType<ParticleSystemRenderer>())
                    if (psr.sharedMaterial != null) { s_particleMat = psr.sharedMaterial; break; }

            // Load the charge sound (user places Kamehameha.wav in Sounds/)
            string    dllDir  = Path.GetDirectoryName(typeof(KamehamehaLogic).Assembly.Location);
            string    wavPath = Path.Combine(dllDir, "Sounds", "Kamehameha.wav");
            string    fileUrl = "file:///" + wavPath.Replace('\\', '/');
            AudioClip clip    = null;
            var req = UnityWebRequestMultimedia.GetAudioClip(fileUrl, AudioType.WAV);
            yield return req.SendWebRequest();
            if (req.result == UnityWebRequest.Result.Success)
                clip = DownloadHandlerAudioClip.GetContent(req);
            req.Dispose();

            var audioObj = new GameObject("KamehamehaAudio");
            var src      = audioObj.AddComponent<AudioSource>();
            src.spatialBlend = 0f;
            src.volume       = 1f;
            if (clip != null) { src.clip = clip; src.Play(); }

            // ── Charge glow: blue point light that swells over 10 seconds ────────
            var chargeObj   = new GameObject("KamehamehaChargeGlow");
            var chargeLight = chargeObj.AddComponent<Light>();
            chargeLight.type  = LightType.Point;
            chargeLight.color = new Color(0.2f, 0.65f, 1f);
            chargeLight.range = 35f;

            // ── Ki ball: particles (same material/colours as SpawnBlueImpact muzzle flash)
            // + two backing lights so the orb glows even if particles are dim.
            // Sparse slow-drifting spherical shell — looks like an energy ball.
            var kiBallObj  = new GameObject("KamKiBall");
            var kiBallPs   = kiBallObj.AddComponent<ParticleSystem>();
            var kiBallMain = kiBallPs.main;
            kiBallMain.loop            = true;
            kiBallMain.duration        = 999f;
            kiBallMain.startLifetime   = new ParticleSystem.MinMaxCurve(0.3f, 0.55f);
            kiBallMain.startSpeed      = new ParticleSystem.MinMaxCurve(0.05f, 0.2f);  // slight outward drift
            kiBallMain.startSize       = new ParticleSystem.MinMaxCurve(0.08f, 0.22f);
            kiBallMain.startColor      = new ParticleSystem.MinMaxGradient(            // same as muzzle flash
                new Color(0f, 0.55f, 1f, 1f), new Color(0.6f, 0.92f, 1f, 0.8f));
            kiBallMain.maxParticles    = 300;
            kiBallMain.simulationSpace = ParticleSystemSimulationSpace.World;
            var kiBallEmit  = kiBallPs.emission;
            kiBallEmit.rateOverTime = 150f;
            var kiBallShape = kiBallPs.shape;
            kiBallShape.shapeType       = ParticleSystemShapeType.Sphere;
            kiBallShape.radius          = 0.05f;
            kiBallShape.radiusThickness = 0f;   // shell only
            if (s_particleMat != null)          // same material guaranteed to work in SpawnBlueImpact
                kiBallPs.GetComponent<ParticleSystemRenderer>().sharedMaterial = s_particleMat;
            // Inner core light — bright enough that bloom makes a visible orb
            var kiBallInner = kiBallObj.AddComponent<Light>();
            kiBallInner.type      = LightType.Point;
            kiBallInner.color     = new Color(0.5f, 0.85f, 1f);
            kiBallInner.range     = 1.5f;
            kiBallInner.intensity = 0f;
            var kiBallOuterGO = new GameObject("KiBallOuter");
            kiBallOuterGO.transform.SetParent(kiBallObj.transform, false);
            var kiBallOuter = kiBallOuterGO.AddComponent<Light>();
            kiBallOuter.type      = LightType.Point;
            kiBallOuter.color     = new Color(0.2f, 0.65f, 1f);
            kiBallOuter.range     = 5f;
            kiBallOuter.intensity = 0f;

            float elapsed = 0f;
            while (elapsed < CHARGE_DURATION)
            {
                if (chargeObj == null) { if (kiBallObj != null) Destroy(kiBallObj); yield break; }
                Vector3 cPos    = (casterTf != null ? casterTf.position : castOrigin) + Vector3.up;
                Vector3 forward = casterTf != null ? casterTf.forward : Vector3.forward;
                chargeObj.transform.position = cPos;
                float t = elapsed / CHARGE_DURATION;
                // Steady build-up with a crackle effect near maximum charge
                chargeLight.intensity = Mathf.Lerp(0f, 120f, t)
                    + UnityEngine.Random.Range(-8f, 8f) * (t * t);

                // Grow the ki ball — pushed further right/down to stay out of view
                if (kiBallObj != null)
                {
                    Vector3 right = casterTf != null ? casterTf.right : Vector3.right;
                    kiBallObj.transform.position = (casterTf != null ? casterTf.position : castOrigin)
                        + Vector3.up * 0.3f + forward * 0.5f + right * 0.8f;
                    float tEased      = Mathf.Pow(t, 1.8f);
                    var   shapeM      = kiBallPs.shape;
                    shapeM.radius     = Mathf.Lerp(0.05f, 0.5f, tEased);
                    kiBallInner.intensity = Mathf.Lerp(0f, 600f, tEased);
                    kiBallInner.range     = Mathf.Lerp(1.5f, 3.5f, tEased);
                    kiBallOuter.intensity = Mathf.Lerp(0f, 60f, tEased);
                    kiBallOuter.range     = Mathf.Lerp(5f, 18f, tEased);
                }

                elapsed += Time.deltaTime;
                yield return null;
            }

            if (kiBallObj  != null) Destroy(kiBallObj);
            if (chargeObj  != null) Destroy(chargeObj);

            // ── Capture fire direction at release ─────────────────────────────────
            // Local caster: Camera.main.forward (includes pitch)
            // Remote observers: casterTf.forward (synced yaw from FishNet)
            Vector3 fireDir;
            if (isCaster && Camera.main != null)
                fireDir = Camera.main.transform.forward;
            else if (casterTf != null)
                fireDir = casterTf.forward;
            else
                fireDir = castDir;

            Vector3 eyePos = (casterTf != null ? casterTf.position : castOrigin) + Vector3.up * EYE_HEIGHT;
            float   range  = GetBeamRange(eyePos, fireDir);
            Vector3 end    = eyePos + fireDir * range;
            float   dist   = Vector3.Distance(eyePos, end);
            int     count  = Mathf.Max(1, Mathf.FloorToInt(dist / FIREBALL_SPACING));

            // Try to find the dark blast prefab if the server hasn't cached it yet
            if (s_darkBlastPrefab == null)
            {
                foreach (PageController pc in Resources.FindObjectsOfTypeAll<PageController>())
                {
                    var prefab = pc.spellprefab;
                    if (prefab != null && prefab.GetComponent<DarkBlastController>() != null)
                    { s_darkBlastPrefab = prefab; break; }
                }
            }

            // Muzzle flash at the caster
            SpawnBlueImpact(eyePos + fireDir * 1f);

            // ── Rolling wave: 3 stacked DarkBlastControllers per step (blue, silenced) ──
            // Each stack = 3× the damage of a single dark blast.
            // Falls back to particles if the dark blast prefab isn't available.
            for (int i = 0; i < count; i++)
            {
                float   t     = (i + 1f) / count;
                Vector3 fbPos = eyePos + fireDir * (dist * t);

                if (s_darkBlastPrefab != null)
                {
                    float[] yOffsets = { 0f, 0.55f, -0.55f };
                    foreach (float yOff in yOffsets)
                    {
                        try
                        {
                            var dbGO = Instantiate(s_darkBlastPrefab,
                                fbPos + Vector3.up * yOff, Quaternion.identity);
                            var dbc  = dbGO.GetComponent<DarkBlastController>();
                            if (dbc != null)
                            {
                                // Silence the original dark blast sound
                                if (dbc.asour != null)
                                {
                                    dbc.asour.Stop();
                                    dbc.asour.volume  = 0f;
                                    dbc.asour.enabled = false;
                                }
                                // Recolor lights blue
                                foreach (var lt in dbGO.GetComponentsInChildren<Light>())
                                    lt.color = new Color(0.2f, 0.65f, 1f);
                                // Fire — DamageRoutine handles hits; lightRout handles visuals
                                dbc.CastDarkBlast(fireDir,
                                    casterTf != null ? casterTf.gameObject : null);
                            }
                        }
                        catch (Exception ex)
                        {
                            UnityEngine.Debug.LogWarning(
                                "[Kamehameha] DarkBlast " + i + " error: " + ex.Message);
                        }
                    }
                }
                else
                {
                    // Fallback visuals when prefab is unavailable
                    SpawnBlueImpact(fbPos);
                    StartCoroutine(SpawnBlueFire(fbPos));
                }

                yield return new WaitForSeconds(FIREBALL_DELAY);
            }

            // Wait for the rest of the audio clip, then clean up
            if (clip != null)
            {
                float remaining = clip.length - CHARGE_DURATION - (count * FIREBALL_DELAY);
                if (remaining > 0f) yield return new WaitForSeconds(remaining);
            }
            Destroy(audioObj);
        }

        // ── Cached references ─────────────────────────────────────────────────────
        private static GameObject s_darkBlastPrefab = null;  // PageController.spellprefab with DarkBlastController
        private static Material   s_particleMat     = null;

        // ── Visual helpers ────────────────────────────────────────────────────────

        // Outward burst of blue particles + a brief light flash at a point.
        private static void SpawnBlueImpact(Vector3 pos)
        {
            var go = new GameObject("KamBlueImpact");
            go.transform.position = pos;

            var ps   = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration        = 0.2f;
            main.loop            = false;
            main.startLifetime   = new ParticleSystem.MinMaxCurve(0.25f, 0.65f);
            main.startSpeed      = new ParticleSystem.MinMaxCurve(4f, 10f);
            main.startSize       = new ParticleSystem.MinMaxCurve(0.15f, 0.55f);
            main.startColor      = new ParticleSystem.MinMaxGradient(
                new Color(0f, 0.55f, 1f, 1f),
                new Color(0.6f, 0.92f, 1f, 0.8f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(0.25f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles    = 40;

            var emission = ps.emission;
            emission.rateOverTime = 0f;
            emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 25, 35, 1, 0.01f) });

            var shape = ps.shape;
            shape.enabled   = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius    = 0.3f;

            if (s_particleMat != null)
                ps.GetComponent<ParticleSystemRenderer>().sharedMaterial = s_particleMat;

            var lightGO = new GameObject("ImpactLight");
            lightGO.transform.SetParent(go.transform, false);
            var lt       = lightGO.AddComponent<Light>();
            lt.type      = LightType.Point;
            lt.color     = new Color(0.3f, 0.7f, 1f);
            lt.intensity = 18f;
            lt.range     = 14f;

            UnityEngine.Object.Destroy(go, 2f);
        }

        // Waits one frame, then drops two small blue fire pools on the ground near pos.
        private IEnumerator SpawnBlueFire(Vector3 endpoint)
        {
            yield return null;
            for (int i = 0; i < 2; i++)
            {
                Vector3 offset = new Vector3(
                    UnityEngine.Random.Range(-1.5f, 1.5f), 0f,
                    UnityEngine.Random.Range(-1.5f, 1.5f));
                Vector3 origin    = endpoint + offset + Vector3.up * 2f;
                Vector3 groundPos = endpoint + offset;
                if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 30f))
                    groundPos = hit.point;
                CreateBlueFirePool(groundPos);
            }
        }

        // Upward blue flame column that lingers for several seconds.
        private static void CreateBlueFirePool(Vector3 pos)
        {
            var go = new GameObject("KamBlueFire");
            go.transform.position = pos;

            var ps   = go.AddComponent<ParticleSystem>();
            var main = ps.main;
            main.duration        = 5f;
            main.loop            = false;
            main.startLifetime   = new ParticleSystem.MinMaxCurve(1.2f, 2.5f);
            main.startSpeed      = new ParticleSystem.MinMaxCurve(0.4f, 2f);
            main.startSize       = new ParticleSystem.MinMaxCurve(0.25f, 0.75f);
            main.startColor      = new ParticleSystem.MinMaxGradient(
                new Color(0f, 0.55f, 1f, 1f),
                new Color(0.3f, 0.9f, 1f, 0.6f));
            main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.1f);
            main.simulationSpace = ParticleSystemSimulationSpace.World;
            main.maxParticles    = 60;

            var emission = ps.emission;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(15f);

            var shape = ps.shape;
            shape.enabled   = true;
            shape.shapeType = ParticleSystemShapeType.Cone;
            shape.angle     = 15f;
            shape.radius    = 0.2f;

            if (s_particleMat != null)
                ps.GetComponent<ParticleSystemRenderer>().sharedMaterial = s_particleMat;

            var lightGO = new GameObject("FlameLight");
            lightGO.transform.SetParent(go.transform, false);
            var lt       = lightGO.AddComponent<Light>();
            lt.type      = LightType.Point;
            lt.color     = new Color(0.2f, 0.65f, 1f);
            lt.intensity = 5f;
            lt.range     = 8f;

            UnityEngine.Object.Destroy(go, 7f);
        }

        // ── Shared geometry helpers ───────────────────────────────────────────────

        private static float GetBeamRange(Vector3 origin, Vector3 dir)
        {
            if (Physics.Raycast(origin + dir * 0.5f, dir, out RaycastHit hit, BEAM_RANGE,
                    Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore))
                return Mathf.Min(hit.distance + 0.5f, BEAM_RANGE);
            return BEAM_RANGE;
        }

        private static Transform FindNearestPlayer(Vector3 pos)
        {
            Transform best  = null;
            float     bestD = float.MaxValue;
            foreach (PlayerMovement pm in FindObjectsOfType<PlayerMovement>())
            {
                if (pm == null || pm.transform == null) continue;
                float d = Vector3.Distance(pm.transform.position, pos);
                if (d < bestD) { bestD = d; best = pm.transform; }
            }
            return best;
        }

        private static bool IsLocalCaster(Transform casterTf)
        {
            if (casterTf == null) return false;
            try
            {
                var conn = InstanceFinder.ClientManager?.Connection;
                if (conn == null) return false;
                foreach (var nob in conn.Objects)
                {
                    var pm = nob.GetComponent<PlayerMovement>();
                    if (pm != null && pm.transform == casterTf) return true;
                }
            }
            catch { }
            return false;
        }
    }
}
