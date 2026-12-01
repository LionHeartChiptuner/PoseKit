using System.Collections.Generic;
using FistVR;
using UnityEngine;

namespace GT3PoseKit
{
    // Magazine poses by gun. Several guns' pose sets can cover the same magazine (by item ID or magazine type), each
    // with its own way of holding it. The magazine in your hand uses the set of the gun you're using it with:
    //   1. the gun in your other hand (reloading);
    //   2. the set being edited in the VR editor's Magazine target;
    //   3. the gun this magazine was last in;
    //   4. the gun you held most recently;
    //   5. otherwise the set loaded or edited last.
    // While the magazine is held, its poses follow that choice (e.g. picked up near one gun, then loaded into another).
    public partial class PoseKitPlugin
    {
        readonly Dictionary<int, FVRFireArm> _magLastGun = new Dictionary<int, FVRFireArm>(); // magazine -> gun it was in
        FVRFireArm _recentGun;
        float _magContextCleanup;

        // Every pose set whose magazine section covers this magazine: item ID matches first, then type matches.
        List<PoseSet> MagazineCandidates(FVRFireArmMagazine mag)
        {
            var list = new List<PoseSet>();
            List<PoseSet> found;
            var id = mag.ObjectWrapper != null ? mag.ObjectWrapper.ItemID : null;
            if (!string.IsNullOrEmpty(id) && _magById.TryGetValue(id, out found)) list.AddRange(found);
            if (_magByType.TryGetValue(mag.MagazineType.ToString(), out found))
                foreach (var s in found) if (!list.Contains(s)) list.Add(s);
            // Sets with poses of their own for this exact magazine (e.g. its drum version) beat sets that only
            // cover its type.
            if (!string.IsNullOrEmpty(id))
            {
                var own = list.FindAll(s => { var v = FindVariant(s.magazine, id); return v != null && HasPoses(v.poses); });
                if (own.Count > 0) return own;
            }
            return list;
        }

        static PoseSet Pick(List<PoseSet> candidates, PoseSet wanted)
        {
            if (wanted == null) return null;
            string key = SetKey(wanted);
            foreach (var s in candidates) if (ReferenceEquals(s, wanted) || SetKey(s) == key) return s;
            return null;
        }

        PoseSet GunSet(FVRFireArm gun)
        {
            if (gun == null) return null;
            try { return FindSet(gun); }
            catch { return null; }
        }

        // The pose set this magazine should use right now, or null if none covers it.
        PoseSet ChooseMagSet(FVRFireArmMagazine mag)
        {
            var candidates = MagazineCandidates(mag);
            if (candidates.Count == 0) return null;
            if (candidates.Count == 1) return candidates[0];

            var hand = mag.m_hand;
            var other = hand != null ? hand.OtherHand : null;
            var otherGun = other != null ? RootObject(other.CurrentInteractable) as FVRFireArm : null;
            FVRFireArm lastGun;
            _magLastGun.TryGetValue(mag.GetInstanceID(), out lastGun);
            PoseSet vr = _vrPanel != null && _vrPanel.activeInHierarchy && _vrTarget == "mag" ? _vrSet : null;

            return ChooseAmong(candidates, GunSet(otherGun), vr, GunSet(lastGun), GunSet(_recentGun));
        }

        // The priority order on its own (no game objects), so it can be tested.
        static PoseSet ChooseAmong(List<PoseSet> candidates, PoseSet otherGun, PoseSet vrEditing, PoseSet lastGun, PoseSet recentGun)
        {
            if (candidates == null || candidates.Count == 0) return null;
            return Pick(candidates, otherGun)
                ?? Pick(candidates, vrEditing)
                ?? Pick(candidates, lastGun)
                ?? Pick(candidates, recentGun)
                ?? candidates[candidates.Count - 1];
        }

        // Every frame: remember which gun each magazine is in and which gun was held last, and keep each held
        // magazine on the poses of the gun it's being used with.
        void UpdateMagContext()
        {
            var mm = GM.CurrentMovementManager;
            if (mm == null || mm.Hands == null) return;
            foreach (var hand in mm.Hands)
            {
                if (hand == null) continue;
                var phys = RootObject(hand.CurrentInteractable);
                var gun = phys as FVRFireArm;
                if (gun != null)
                {
                    _recentGun = gun;
                    if (gun.Magazine != null) _magLastGun[gun.Magazine.GetInstanceID()] = gun;
                }
                var mag = phys as FVRFireArmMagazine;
                if (mag != null) RetargetMagazine(mag);
            }

            if (Time.time > _magContextCleanup)
            {
                _magContextCleanup = Time.time + 10f;
                var dead = new List<int>();
                foreach (var kv in _magLastGun) if (kv.Value == null) dead.Add(kv.Key);
                foreach (var k in dead) _magLastGun.Remove(k);
            }
        }

        void RetargetMagazine(FVRFireArmMagazine mag)
        {
            var parent = HpiParent(mag);
            Injected e = null;
            foreach (var x in _injected) if (x.target == "mag" && x.parent == parent && x.hpi != null) { e = x; break; }
            if (e == null) return; // not posed by PoseKit (yet): TryInject handles the first grab
            var want = ChooseMagSet(mag);
            if (want == null || SetKey(want) == SetKey(e.set)) return;
            var magId = MagItemId(mag);
            var data = MagPoses(want.magazine, magId);
            if (!HasPoses(data)) return;

            if (!UpdateInPlace(e.hpi, data, false))
            {
                // Different slots: build a new pose item and point the hand at it, as a live update does.
                var old = e.hpi;
                e.hpi = InjectHpi(e.parent, data, false, null);
                Relock(old, e.hpi);
                DestroyImmediate(old.gameObject);
            }
            e.set = want;
            e.magId = magId;
            Logger.LogInfo("Magazine " + mag.gameObject.name + " now uses the magazine poses from '" + want.name + "'");
        }
    }
}
