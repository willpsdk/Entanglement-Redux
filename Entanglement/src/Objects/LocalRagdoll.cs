using System;
using System.Collections.Generic;
using Entanglement.Data;
using Entanglement.Managers;
using Entanglement.UI;
using Entanglement.Representation;
using StressLevelZero.Rig;
using StressLevelZero.VRMK;
using StressLevelZero;
using UnityEngine;

namespace Entanglement.Objects {
    // Use the articulated body from the player bundle. The live controller rig
    // stays parked until recovery so tracked poses cannot drive the falling bones.
    internal static class LocalRagdoll {
        const float Duration = 3f;
        static float deadline;
        static PhysicsRig settling;
        static int settleFrames;

        static void LimitSpeed(Rigidbody body, float cap) {
            if (!body || body.isKinematic) return;
            var velocity = Vector3.ClampMagnitude(body.velocity, cap);
            velocity.y = Mathf.Min(velocity.y, .35f);
            body.velocity = velocity;
            body.angularVelocity = Vector3.ClampMagnitude(body.angularVelocity, 4f);
        }

        // The rig is parked while the falling skeleton takes over. Flush forces
        // queued by the locomotion solver before the first dynamic step.
        public static void Settle() {
            if (settleFrames <= 0) return;
            if (!settling || !PlayerScripts.playerRig || settling != PlayerScripts.playerRig.physicsRig ||
                SceneLoader.loading || PlayerDeathManager.hasDied || Active) {
                settleFrames = 0; settling = null; return;
            }
            var body = settling.physBody;
            body._forceToAdd = Vector3.zero;
            body._monoVel = body._monoRemainder = 0f;
            LimitSpeed(body.rbFeet, 1.5f);
            LimitSpeed(body.rbKnee, 1.5f);
            LimitSpeed(body.rbPelvis, 1.5f);
            LimitSpeed(body.rbHead, 1.5f);
            if (settling.leftHand) LimitSpeed(settling.leftHand.rb, 3f);
            if (settling.rightHand) LimitSpeed(settling.rightHand.rb, 3f);
            if (--settleFrames == 0) settling = null;
        }
        static RigManager owner;
        static PhysicsRig rig;
        static Camera view;
        static Transform eye, head, left, right, hips;
        static GameObject falling;
        static Vector3 before, written, offset;
        static bool adjusted, stereo, locomotion, ball;
        static readonly List<Renderer> hidden = new List<Renderer>();
        static readonly List<Rigidbody> frozen = new List<Rigidbody>();
        static readonly List<Rigidbody> collisions = new List<Rigidbody>();
        public static bool Active { get; private set; }

        public static Transform PosePoint(int i, Transform normal) {
            if (!Active) return normal;
            var point = i == 0 ? head : i == 1 ? left : right;
            return point ? point : normal;
        }

        static void Park(Rigidbody rb) {
            if (!rb) return;
            if (rb.detectCollisions) { collisions.Add(rb); rb.detectCollisions = false; }
            if (!rb.isKinematic) {
                rb.velocity = rb.angularVelocity = Vector3.zero;
                frozen.Add(rb);
                rb.isKinematic = true;
            }
        }

        static void Hide(Transform root) {
            if (!root) return;
            foreach (var render in root.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                if (render && render.enabled) { hidden.Add(render); render.enabled = false; }
        }

        public static void Toggle() {
            if (Active) { Stop(); return; }
            try {
                owner = PlayerScripts.playerRig;
                if (!owner || !owner.physicsRig || !owner.ControllerRig || !owner.physicsRig.physBody ||
                    !owner.gameWorldSkeletonRig || !owner.gameWorldSkeletonRig.body ||
                    SceneLoader.loading || PlayerDeathManager.hasDied) return;
                rig = owner.physicsRig;
                var body = rig.physBody;
                // Camera.allCameras can lose its IL2CPP array on the BONEWORKS runtime.
                var camera = owner.gameWorldSkeletonRig ? owner.gameWorldSkeletonRig.GetComponentInChildren<Camera>() : null;
                if (!camera || !camera.stereoEnabled) {
                    var hmd = owner.ControllerRig.hmdTransform;
                    var tracked = hmd ? hmd.GetComponentInChildren<Camera>() : null;
                    if (tracked && tracked.stereoEnabled) camera = tracked;
                    else {
                        var main = Camera.main;
                        if (!camera || (main && main.stereoEnabled)) camera = main;
                    }
                }
                if (!camera || !body.rbHead || !body.rbPelvis) return;
                view = camera;
                eye = camera.transform;
                var pose = owner.gameWorldSkeletonRig.body;
                offset = Vector3.ClampMagnitude(eye.position - pose.references.skull.position, .16f);
                locomotion = owner.ControllerRig.locoEnabled;
                ball = rig._ballLocoEnabled;
                deadline = Time.realtimeSinceStartup + Duration;
                Active = true;
                var velocity = Vector3.ClampMagnitude(body.rbPelvis.velocity, 8f);
                falling = PlayerRepresentation.CreateFall(pose, velocity);
                var bones = falling.GetComponentInChildren<SLZ_Body>().references;
                head = bones.skull;
                left = bones.leftWrist;
                right = bones.rightWrist;
                hips = bones.sacrum;
                if (!head || !hips) throw new InvalidOperationException("Missing physics bones");
                var bodies = falling.GetComponentsInChildren<Rigidbody>(true);
                if (bodies.Length < 4) throw new InvalidOperationException("Missing articulated body");
                foreach (var rb in bodies) {
                    rb.isKinematic = false;
                    rb.useGravity = true;
                    rb.velocity = velocity;
                    rb.WakeUp();
                }
                // Tip a stationary, perfectly balanced pose into a fall.
                var torso = hips.GetComponentInParent<Rigidbody>();
                if (torso) torso.AddForce(-owner.transform.forward * .65f, ForceMode.VelocityChange);
                owner.ControllerRig.locoEnabled = false;
                if (ball) rig.DisableBallLoco();
                Park(body.rbFeet); Park(body.rbKnee); Park(body.rbPelvis); Park(body.rbHead);
                if (rig.leftHand) Park(rig.leftHand.rb);
                if (rig.rightHand) Park(rig.rightHand.rb);
                Hide(owner.gameWorldSkeletonRig.transform);
                Hide(rig.transform);
                EntangleLogger.Debug("[Ragdoll] Falling with " + bodies.Length + " dynamic bodies");
            } catch (Exception ex) { Fail(ex); }
        }

        static void RestoreEye() {
            if (stereo && view) view.ResetStereoViewMatrices();
            stereo = false;
            if (adjusted && eye && (eye.localPosition - written).sqrMagnitude < .000001f)
                eye.localPosition = before;
            adjusted = false;
        }

        public static void Update() {
            if (!Active) return;
            try {
                RestoreEye();
                if (!owner || owner != PlayerScripts.playerRig || !rig || !eye || !head ||
                    PlayerDeathManager.hasDied || SceneLoader.loading || Time.realtimeSinceStartup >= deadline || Input.GetKeyDown(KeyCode.F8))
                    Stop();
            } catch (Exception e) { Fail(e); }
        }

        public static void FollowHead() {
            if (!Active) return;
            try {
                // Preserve tracked rotation. Never rotate the headset with a tumbling body.
                RestoreEye();
                before = eye.localPosition;
                Vector3 target = head.position + offset;
                var delta = target - eye.position;
                if (delta.sqrMagnitude > 9f) { Stop(); return; }
                // XR refreshes the tracked camera pose after LateUpdate. Offset both
                // eye views by the same world translation, keeping IPD and head rotation.
                if (view.stereoEnabled) {
                    var shift = Matrix4x4.Translate(-delta);
                    var l = view.GetStereoViewMatrix(Camera.StereoscopicEye.Left);
                    var r = view.GetStereoViewMatrix(Camera.StereoscopicEye.Right);
                    stereo = true;
                    view.SetStereoViewMatrix(Camera.StereoscopicEye.Left, l * shift);
                    view.SetStereoViewMatrix(Camera.StereoscopicEye.Right, r * shift);
                    return;
                }
                eye.position = target;
                written = eye.localPosition;
                adjusted = true;
            } catch (Exception e) { Fail(e); }
        }

        static void Fail(Exception e) {
            Stop();
            EntangleLogger.Warn("[Ragdoll] " + e);
            GameNotify.Show("Ragdoll stopped. Check Latest.log.", 4f);
        }

        public static void Stop() {
            if (!Active) return;
            Active = false;
            try { RestoreEye(); } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            bool recover = false;
            try {
                recover = owner && rig && owner == PlayerScripts.playerRig && !SceneLoader.loading && !PlayerDeathManager.hasDied;
                if (recover) {
                    rig.physBody._forceToAdd = Vector3.zero;
                    rig.physBody._monoVel = rig.physBody._monoRemainder = 0f;
                }
            } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            try { if (falling) { falling.SetActive(false); UnityEngine.Object.Destroy(falling); } } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            foreach (var rb in frozen) {
                try { if (rb) { rb.isKinematic = false; rb.velocity = rb.angularVelocity = Vector3.zero; } }
                catch (Exception e) { EntangleLogger.Warn(e.Message); }
            }
            foreach (var rb in collisions) {
                try { if (rb) rb.detectCollisions = true; } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            }
            foreach (var render in hidden) {
                try { if (render) render.enabled = true; } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            }
            hidden.Clear(); frozen.Clear(); collisions.Clear();
            try { if (rig && ball) rig.EnableBallLoco(); } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            try { if (owner && owner.ControllerRig) owner.ControllerRig.locoEnabled = locomotion; }
            catch (Exception e) { EntangleLogger.Warn(e.Message); }
            try {
                if (recover) {
                    settling = rig;
                    settleFrames = Mathf.Clamp(Mathf.CeilToInt(.24f / Mathf.Max(.001f, Time.fixedDeltaTime)), 6, 48);
                    rig.ResetHands(Handedness.BOTH);
                    Settle();
                }
            } catch (Exception e) { EntangleLogger.Warn(e.Message); }
            falling = null; hips = left = right = null;
            view = null;
            owner = null; rig = null; head = null; eye = null;
            EntangleLogger.Debug("[Ragdoll] Restored body, hands and view");
            GameRadial.RefreshRagdoll();
        }
    }
}
