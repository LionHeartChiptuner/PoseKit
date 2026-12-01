using System;
using System.Reflection;
using BepInEx.Configuration;
using FistVR;
using HarmonyLib;
using JerryHand;
using UnityEngine;

namespace GT3PoseKit
{
    // GlovesTan3 lets you grab anything that isn't a gun freely: while a hand holds an object with no HandPoseItem,
    // its palm (HandsPalm.Update) switches the object to grab-where-you-touch (UseGrabPointChild, UseGripRotInterp,
    // interpolation speeds 0), so it doesn't snap to its grip rotation, and switches it back on release. It only
    // skips this when the held object already has a HandPoseItem (its "goahead" flag), but that flag is updated
    // after the palm runs and is never cleared on release, and PoseKit adds its HandPoseItem once the object is in
    // the hand. So a posed magazine, knife or foregrip could still be grabbed freely.
    //
    // This makes the palm treat anything with a PoseKit pose file like an object with a HandPoseItem: no free
    // grab, so H3VR snaps it to its grip as usual. If the palm had already switched it, its own settings are put back.
    [HarmonyPatch(typeof(HandsPalm), "Update")]
    static class GrabSnapPatch
    {
        internal static PoseKitPlugin Plugin;
        static readonly FieldInfo GoAhead = AccessTools.Field(typeof(HandsPalm), "goahead");
        static readonly FieldInfo IsLeft = AccessTools.Field(typeof(HandsPalm), "isLeft");
        static readonly FieldInfo ObjStore = AccessTools.Field(typeof(HandsPalm), "objstore");
        static readonly FieldInfo UsesPos = AccessTools.Field(typeof(HandsPalm), "usespos");
        static readonly FieldInfo UsesRot = AccessTools.Field(typeof(HandsPalm), "usesrot");
        static readonly FieldInfo PosSpeed = AccessTools.Field(typeof(HandsPalm), "posspeedstore");
        static readonly FieldInfo RotSpeed = AccessTools.Field(typeof(HandsPalm), "rotspeedstore");
        static bool _warned;

        internal static bool Ready
        {
            get { return GoAhead != null && IsLeft != null && ObjStore != null && UsesPos != null && UsesRot != null && PosSpeed != null && RotSpeed != null; }
        }

        static void Prefix(HandsPalm __instance)
        {
            try
            {
                if (Plugin == null || !Plugin.SnapPosedGrabs || __instance == null) return;
                var mm = GM.CurrentMovementManager;
                if (mm == null || mm.Hands == null || mm.Hands.Length < 2) return;
                // The palm reads Hands[0] for the left glove and Hands[1] for the right.
                var hand = mm.Hands[(bool)IsLeft.GetValue(__instance) ? 0 : 1];
                var io = hand != null ? hand.CurrentInteractable : null;
                if (io == null || !Plugin.HasPoseFile(io)) return;

                GoAhead.SetValue(__instance, false);
                // Undo a free grab the palm already applied to this object.
                var stored = ObjStore.GetValue(__instance) as FVRInteractiveObject;
                if (stored != null && stored == io)
                {
                    io.UseGrabPointChild = (bool)UsesPos.GetValue(__instance);
                    io.UseGripRotInterp = (bool)UsesRot.GetValue(__instance);
                    io.PositionInterpSpeed = (float)PosSpeed.GetValue(__instance);
                    io.RotationInterpSpeed = (float)RotSpeed.GetValue(__instance);
                    ObjStore.SetValue(__instance, null);
                }
            }
            catch (Exception e)
            {
                if (!_warned && Plugin != null) { _warned = true; Plugin.WarnSnap(e.Message); }
            }
        }
    }

    public partial class PoseKitPlugin
    {
        ConfigEntry<bool> _snapPosed;

        internal bool SnapPosedGrabs { get { return _snapPosed != null && _snapPosed.Value; } }

        void BindSnapConfig()
        {
            _snapPosed = Config.Bind("Grab", "SnapPosedItems", true,
                "GlovesTan3 lets you grab non-gun objects anywhere, at any angle (free grab). With this on, objects that have a PoseKit pose file (magazines, knives, foregrips and other posed items) snap to their grip as usual, so the pose lines up. Off = GlovesTan3's free grab for them too.");
        }

        void InstallSnapPatch()
        {
            if (!GrabSnapPatch.Ready) { Logger.LogWarning("Grab snapping for posed items unavailable (this GlovesTan3 version isn't supported)"); return; }
            GrabSnapPatch.Plugin = this;
            new HarmonyLib.Harmony(Guid + ".grabsnap").PatchAll(typeof(GrabSnapPatch));
        }

        internal void WarnSnap(string msg) { Logger.LogWarning("Grab snapping for posed items: " + msg); }

        // The held object, or the gun it belongs to, has a pose file (a gun, part, magazine or any other posed item).
        internal bool HasPoseFile(FVRInteractiveObject io)
        {
            var phys = RootObject(io);
            if (phys == null) return false;
            var mag = phys as FVRFireArmMagazine;
            if (mag != null) return MagazineCandidates(mag).Count > 0 || FindSet(phys) != null;
            return FindSet(phys) != null;
        }
    }
}
