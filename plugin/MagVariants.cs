using System;
using System.Collections.Generic;
using FistVR;
using UnityEngine;

namespace GT3PoseKit
{
    // Magazine variants: a pose set's magazine section holds the poses shared by every magazine it covers (by type),
    // plus optional separate poses for particular magazines by item ID, e.g. a drum that's held differently from the
    // stick magazine of the same type. A variant only needs the slots that differ.
    public partial class PoseKitPlugin
    {
        static string MagItemId(FVRFireArmMagazine mag)
        {
            return mag != null && mag.ObjectWrapper != null ? mag.ObjectWrapper.ItemID : null;
        }

        internal static MagazineVariant FindVariant(MagazinePoses m, string itemId)
        {
            if (m == null || m.variants == null || string.IsNullOrEmpty(itemId)) return null;
            foreach (var v in m.variants)
                if (v != null && v.itemIds != null)
                    foreach (var id in v.itemIds)
                        if (id != null && string.Equals(id.Trim(), itemId, StringComparison.OrdinalIgnoreCase)) return v;
            return null;
        }

        static bool HasVariantContent(MagazineVariant v)
        {
            return v != null && (HasPoses(v.poses) || (v.palmed != null && v.palmed.Length > 0));
        }

        // The poses a particular magazine uses: its variant's slots, then the shared ones it doesn't replace.
        static PoseData[] MagPoses(MagazinePoses m, string itemId)
        {
            if (m == null) return null;
            var v = FindVariant(m, itemId);
            if (v == null || !HasPoses(v.poses)) return m.poses;
            var list = new List<PoseData>();
            var have = new HashSet<string>();
            foreach (var p in v.poses) if (p != null && p.joints != null && p.joints.Length > 0 && have.Add(p.slot)) list.Add(p);
            foreach (var p in m.poses ?? new PoseData[0]) if (p != null && !have.Contains(p.slot)) list.Add(p);
            return list.ToArray();
        }

        // Where the palmed magazine sits for a particular magazine and hand: its variant's placement, else the shared one.
        internal static PalmedMag FindPalmedFor(MagazinePoses m, string itemId, string side)
        {
            var v = FindVariant(m, itemId);
            var own = v != null ? FindPalmed(v.palmed, side) : null;
            return own ?? FindPalmed(m, side);
        }

        // Drop variants that have nothing of their own (no poses, or exactly the shared poses and placements).
        static void PruneVariants(MagazinePoses m)
        {
            if (m == null || m.variants == null || m.variants.Length == 0) return;
            var keep = new List<MagazineVariant>();
            foreach (var v in m.variants)
            {
                if (!HasVariantContent(v)) continue;
                if (SameJson(v.poses, m.poses) && SameJson(v.palmed, m.palmed)) continue;
                keep.Add(v);
            }
            m.variants = keep.ToArray();
        }

        [Serializable] class PoseList { public PoseData[] a; }
        [Serializable] class PalmedList { public PalmedMag[] a; }

        static bool SameJson(PoseData[] x, PoseData[] y)
        {
            return JsonUtility.ToJson(new PoseList { a = Sorted(x) }) == JsonUtility.ToJson(new PoseList { a = Sorted(y) });
        }

        static bool SameJson(PalmedMag[] x, PalmedMag[] y)
        {
            var a = new List<PalmedMag>(x ?? new PalmedMag[0]); a.RemoveAll(p => p == null); a.Sort((p, q) => string.CompareOrdinal(p.side, q.side));
            var b = new List<PalmedMag>(y ?? new PalmedMag[0]); b.RemoveAll(p => p == null); b.Sort((p, q) => string.CompareOrdinal(p.side, q.side));
            return JsonUtility.ToJson(new PalmedList { a = a.ToArray() }) == JsonUtility.ToJson(new PalmedList { a = b.ToArray() });
        }

        static PoseData[] Sorted(PoseData[] x)
        {
            var l = new List<PoseData>(x ?? new PoseData[0]);
            l.RemoveAll(p => p == null);
            l.Sort((p, q) => string.CompareOrdinal(p.slot, q.slot));
            return l.ToArray();
        }

        static T DeepCopy<T>(T o) where T : class
        {
            return o == null ? null : JsonUtility.FromJson<T>(JsonUtility.ToJson(o));
        }
    }
}
