using System.Collections.Generic;
using FistVR;
using HarmonyLib;
using JerryGloves;
using UnityEngine;

namespace GT3PoseKit
{
    // Short "event" poses on the gun, played by the hand holding it and blended back:
    //  * MagRelease: the magazine leaves the held gun by the button (not pulled out by the other hand).
    //  * SlideRelease: the slide (handguns) or bolt (closed-bolt rifles) is sent home from lock-back by the
    //    release button, not by racking it with the other hand.
    // GlovesTan3 has no working slot for these, so the blend is written into the gun's Idle / Fire start /
    // Fire end poses for that side (whichever GlovesTan3 is showing) and restored afterwards.
    public partial class PoseKitPlugin
    {
        const float MagBlendIn = 0.08f, MagHold = 0.22f, MagBlendOut = 0.18f;
        static readonly string[] EventKinds = { "MagRelease", "SlideRelease" };

        class MagWatch
        {
            public FVRFireArm gun;
            public FVRFireArmMagazine last;
            public float start = -1f;
            public bool left;
            public string kind;   // event pose playing (MagRelease / SlideRelease)
            public int preview;   // 0 none, 1 left, 2 right: VR editor is showing an event slot
            public string previewKind;
        }

        readonly Dictionary<int, MagWatch> _magWatch = new Dictionary<int, MagWatch>();
        float _magWatchCleanup;
        // Guns whose slide / bolt release was pressed since the last frame (from the Harmony patches).
        static readonly List<FVRFireArm> _slideReleased = new List<FVRFireArm>();

        internal static void NoteSlideRelease(FVRFireArm gun)
        {
            if (gun != null && !_slideReleased.Contains(gun)) _slideReleased.Add(gun);
        }

        static PoseData FindPose(PoseData[] arr, string slot)
        {
            if (arr != null) foreach (var p in arr) if (p != null && p.slot == slot && p.joints != null && p.joints.Length > 0) return p;
            return null;
        }

        static string EventKindOf(string slot)
        {
            foreach (var k in EventKinds) if (slot != null && slot.StartsWith(k)) return k;
            return null;
        }

        void UpdateMagRelease()
        {
            var mm = GM.CurrentMovementManager;
            if (mm == null || mm.Hands == null || mm.Hands.Length < 2) { _slideReleased.Clear(); return; }

            foreach (var e in _injected)
            {
                if (e.target != "gun" || e.hpi == null || e.parent == null || e.set == null) continue;
                int key = e.hpi.GetInstanceID();
                MagWatch w;
                if (!_magWatch.TryGetValue(key, out w))
                {
                    var fa0 = e.parent.GetComponentInParent<FVRFireArm>();
                    if (fa0 == null) continue;
                    w = new MagWatch { gun = fa0, last = fa0.Magazine };
                    _magWatch[key] = w;
                }
                var fa = w.gun;
                if (fa == null) continue;

                bool held = fa.IsHeld && fa.m_hand != null;
                bool left = held && fa.m_hand == mm.Hands[0]; // GlovesTan3's glove-to-hand mapping
                var mag = fa.Magazine;
                // Ejected by the button: the magazine left while the gun is held and no hand is holding the magazine.
                if (w.last != null && mag == null && held && !w.last.IsHeld) StartEvent(e, w, "MagRelease", left);
                w.last = mag;
                if (held && _slideReleased.Contains(fa)) StartEvent(e, w, "SlideRelease", left);

                // While the VR editor has this gun's event slot selected, hold the pose so you can see it.
                int preview = 0;
                string previewKind = _vrPanel != null && _vrPanel.activeInHierarchy && _vrGun == fa && _vrTarget == "gun" ? EventKindOf(_vrSlot) : null;
                if (previewKind != null && FindPose(e.set.poses, _vrSlot) != null) preview = _vrSlot.EndsWith("L") ? 1 : 2;
                else previewKind = null;
                if (preview != w.preview || previewKind != w.previewKind)
                {
                    if (w.preview != 0) ApplyEventBlend(e, w.previewKind, w.preview == 1, 0f);
                    w.preview = preview;
                    w.previewKind = previewKind;
                }
                if (preview != 0) { ApplyEventBlend(e, previewKind, preview == 1, 1f); continue; }

                if (w.start >= 0f)
                {
                    float t = Time.time - w.start, total = MagBlendIn + MagHold + MagBlendOut;
                    float weight = t < MagBlendIn ? t / MagBlendIn
                                 : t < MagBlendIn + MagHold ? 1f
                                 : t < total ? 1f - (t - MagBlendIn - MagHold) / MagBlendOut
                                 : 0f;
                    ApplyEventBlend(e, w.kind, w.left, Mathf.SmoothStep(0f, 1f, weight));
                    if (t >= total) w.start = -1f;
                }
            }
            _slideReleased.Clear();

            // Forget guns that no longer exist.
            if (Time.time > _magWatchCleanup)
            {
                _magWatchCleanup = Time.time + 5f;
                var dead = new List<int>();
                foreach (var kv in _magWatch) if (kv.Value.gun == null) dead.Add(kv.Key);
                foreach (var k in dead) _magWatch.Remove(k);
            }
        }

        // Starts an event pose if the gun has one for that hand; a newer event replaces one still playing.
        void StartEvent(Injected e, MagWatch w, string kind, bool left)
        {
            if (FindPose(e.set.poses, kind + (left ? "L" : "R")) == null) return;
            if (w.start >= 0f && (w.left != left || w.kind != kind)) ApplyEventBlend(e, w.kind, w.left, 0f);
            w.start = Time.time;
            w.left = left;
            w.kind = kind;
        }

        // Blend this side's showing poses toward the event pose by weight (0 restores the saved poses exactly).
        void ApplyEventBlend(Injected e, string kind, bool left, float weight)
        {
            if (kind == null) return;
            string side = left ? "L" : "R";
            var mr = FindPose(e.set.poses, kind + side);
            if (mr == null) return;
            var data = GunPoses(e.set, e.frame);
            foreach (var showing in new[] { "Idle", "FireStart", "FireEnd" })
            {
                var hp = GetSlot(e.hpi, showing + side);
                var pd = FindPose(data, showing + side);
                if (hp == null || hp.Fingers == null || pd == null) continue;
                int n = Mathf.Min(hp.Fingers.Length, Mathf.Min(pd.joints.Length, mr.joints.Length));
                for (int i = 0; i < n; i++)
                {
                    if (hp.Fingers[i] == null) continue;
                    var t = hp.Fingers[i].transform;
                    t.localPosition = Vector3.Lerp(pd.joints[i].Pos, mr.joints[i].Pos, weight);
                    t.localRotation = Quaternion.Slerp(pd.joints[i].Rot, mr.joints[i].Rot, weight);
                }
            }
        }
    }

    // Handguns: the slide stop is dropped by the release button while the slide is locked back. The slide also
    // calls DropSlideRelease every time it slams to the rear (HandgunSlide.SlideEvent_SmackRear), including on the
    // last shot as it locks back, so only drops made while the gun reads its holder's input count: the button
    // itself (UpdateInputAndAnimate) or the held-down slide stop it sets (UpdateComponents).
    static class SlideReleasePatch
    {
        static Handgun _reading;

        internal static void ReadPrefix(Handgun __instance) { _reading = __instance; }
        internal static System.Exception ReadFinalizer(System.Exception __exception) { _reading = null; return __exception; }

        internal static void DropPrefix(Handgun __instance)
        {
            if (__instance == null || _reading != __instance || !__instance.IsSlideLockUp || !__instance.IsHeld) return;
            if (__instance.Slide != null && __instance.Slide.IsHeld) return; // racking it with the other hand
            PoseKitPlugin.NoteSlideRelease(__instance);
        }

        internal static void Install(Harmony h)
        {
            var read = new HarmonyMethod(typeof(SlideReleasePatch), nameof(ReadPrefix));
            var done = new HarmonyMethod(typeof(SlideReleasePatch), nameof(ReadFinalizer));
            h.Patch(AccessTools.Method(typeof(Handgun), "UpdateInputAndAnimate"), prefix: read, finalizer: done);
            h.Patch(AccessTools.Method(typeof(Handgun), "UpdateComponents"), prefix: read, finalizer: done);
            h.Patch(AccessTools.Method(typeof(Handgun), "DropSlideRelease"),
                prefix: new HarmonyMethod(typeof(SlideReleasePatch), nameof(DropPrefix)));
        }
    }

    // Closed-bolt rifles: the bolt is released from lock-back by the bolt release button. ReleaseBolt is also
    // called when a magazine goes in or the bolt handle is let go, so only calls made while the gun reads its
    // holder's input count.
    static class BoltReleasePatch
    {
        static ClosedBoltWeapon _reading;

        internal static void InputPrefix(ClosedBoltWeapon __instance) { _reading = __instance; }
        internal static System.Exception InputFinalizer(System.Exception __exception) { _reading = null; return __exception; }

        internal static void ReleasePrefix(ClosedBolt __instance)
        {
            if (__instance == null || _reading == null || __instance.Weapon != _reading || __instance.IsHeld) return;
            if (!__instance.IsBoltLocked()) return;
            PoseKitPlugin.NoteSlideRelease(_reading);
        }

        internal static void Install(Harmony h)
        {
            h.Patch(AccessTools.Method(typeof(ClosedBoltWeapon), "UpdateInputAndAnimate"),
                prefix: new HarmonyMethod(typeof(BoltReleasePatch), nameof(InputPrefix)),
                finalizer: new HarmonyMethod(typeof(BoltReleasePatch), nameof(InputFinalizer)));
            h.Patch(AccessTools.Method(typeof(ClosedBolt), "ReleaseBolt"),
                prefix: new HarmonyMethod(typeof(BoltReleasePatch), nameof(ReleasePrefix)));
        }
    }
}
