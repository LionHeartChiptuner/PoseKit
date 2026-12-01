using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using FistVR;
using HarmonyLib;

namespace GT3PoseKit
{
    // "Posed weapons only": Take and Hold and Supply Raid spawn only guns that have hand poses. Other items
    // (magazines, ammo, attachments, melee, grenades...) are untouched. A pool with no posed guns at all keeps
    // its full list, so the game always has something to spawn.
    public partial class PoseKitPlugin
    {
        ConfigEntry<bool> _posedOnlyTnh, _posedOnlySr;
        readonly HashSet<string> _posedOnlyTold = new HashSet<string>();

        void BindPosedOnlyConfig()
        {
            _posedOnlyTnh = Config.Bind("Posed weapons only", "TakeAndHold", false,
                "Take and Hold spawns only guns that have PoseKit poses: starting weapons, the item constructor, weapon cases and sosig drops. Other items are unchanged, and a pool with no posed guns keeps all of its guns. Takes effect when the next run starts.");
            _posedOnlySr = Config.Bind("Posed weapons only", "SupplyRaid", false,
                "Supply Raid (mod) spawns only guns that have PoseKit poses: the buy menu, starting gear and loot drops. Other items are unchanged, and a category with no posed guns keeps all of its guns.");
        }

        void InstallPosedOnlyTnh()
        {
            PosedOnlyPatches.Plugin = this;
            var h = new Harmony(Guid + ".posedonly");
            h.Patch(AccessTools.Method(typeof(ObjectTable), "Initialize", new[] { typeof(ObjectTableDef) }),
                postfix: new HarmonyMethod(typeof(PosedOnlyPatches), nameof(PosedOnlyPatches.TablePostfix)));
            h.Patch(AccessTools.Method(typeof(TNH_Manager), "InitTables"),
                prefix: new HarmonyMethod(typeof(PosedOnlyPatches), nameof(PosedOnlyPatches.TnhStartPrefix)));
            h.Patch(AccessTools.Method(typeof(TNH_Manager), "OnDisable"),
                postfix: new HarmonyMethod(typeof(PosedOnlyPatches), nameof(PosedOnlyPatches.TnhEndPostfix)));
        }

        // Supply Raid is another mod: patched by name once every plugin has loaded, only when it's installed.
        void InstallPosedOnlySr()
        {
            var g = AccessTools.TypeByName("SupplyRaid.SR_Global");
            var cat = AccessTools.TypeByName("SupplyRaid.SR_ItemCategory");
            if (g == null || cat == null) return;
            var m = AccessTools.Method(g, "SpawnLoot");
            PosedOnlyPatches.SrGroups = AccessTools.Field(cat, "objectGroups");
            PosedOnlyPatches.SrLootTags = AccessTools.Field(cat, "lootTagsEnabled");
            PosedOnlyPatches.SrName = AccessTools.Field(cat, "name");
            var grp = AccessTools.TypeByName("SupplyRaid.SR_ItemCategory+ObjectGroup") ?? cat.GetNestedType("ObjectGroup");
            PosedOnlyPatches.SrGroupIds = grp != null ? AccessTools.Field(grp, "objectID") : null;
            if (m == null || PosedOnlyPatches.SrGroups == null || PosedOnlyPatches.SrGroupIds == null)
            { Logger.LogWarning("Posed weapons only: this Supply Raid version isn't supported"); return; }
            var h = new Harmony(Guid + ".posedonly.sr");
            h.Patch(m, prefix: new HarmonyMethod(typeof(PosedOnlyPatches), nameof(PosedOnlyPatches.SrPrefix)),
                finalizer: new HarmonyMethod(typeof(PosedOnlyPatches), nameof(PosedOnlyPatches.SrFinalizer)));
            Logger.LogInfo("Posed weapons only: Supply Raid found" + (_posedOnlySr.Value ? " (on)" : " (off)"));
        }

        internal bool PosedOnlyTnh { get { return _posedOnlyTnh != null && _posedOnlyTnh.Value; } }
        internal bool PosedOnlySr { get { return _posedOnlySr != null && _posedOnlySr.Value; } }

        internal void TellOnce(string key, string msg)
        {
            if (_posedOnlyTold.Add(key) && Logger != null) Logger.LogInfo("Posed weapons only: " + msg);
        }

        static bool IsGun(FVRObject o)
        {
            return !ReferenceEquals(o, null) && o.Category == FVRObject.ObjectCategory.Firearm;
        }

        // A gun with hand poses of its own (or borrowed through auto copy when that's on).
        internal bool IsPosedGun(FVRObject o)
        {
            if (ReferenceEquals(o, null) || string.IsNullOrEmpty(o.ItemID)) return false;
            PoseSet set;
            if (_byItemId.TryGetValue(o.ItemID, out set) && HasGunPoses(set)) return true;
            return _autoCopy.Value && AutoCopyId(o.ItemID, o.DisplayName) != null;
        }

        static bool HasGunPoses(PoseSet s)
        {
            return s != null && (HasPoses(s.poses) || s.parts != null && s.parts.Length > 0);
        }

        // Keeps every non-gun and every posed gun. null when nothing would change, or when no posed gun is left
        // (the caller then keeps the full list).
        internal List<FVRObject> FilterPosed(List<FVRObject> list)
        {
            if (list == null || list.Count == 0) return null;
            var keep = new List<FVRObject>(list.Count);
            bool removed = false, posedLeft = false;
            foreach (var o in list)
            {
                if (!IsGun(o)) { keep.Add(o); continue; }
                if (IsPosedGun(o)) { keep.Add(o); posedLeft = true; }
                else removed = true;
            }
            return removed && posedLeft ? keep : null;
        }

        // A Supply Raid object group (a gun with its magazines etc.) or a vault file is kept when it has no gun,
        // or when one of its guns is posed.
        internal int GroupState(IEnumerable<string> ids)
        {
            bool gun = false;
            if (ids != null)
                foreach (var id in ids)
                {
                    FVRObject o;
                    if (string.IsNullOrEmpty(id) || IM.OD == null || !IM.OD.TryGetValue(id, out o) || !IsGun(o)) continue;
                    if (IsPosedGun(o)) return 2; // posed gun
                    gun = true;
                }
            return gun ? 0 : 1;                  // 0: only unposed guns, 1: no gun
        }
    }

    static class PosedOnlyPatches
    {
        internal static PoseKitPlugin Plugin;
        internal static FieldInfo SrGroups, SrGroupIds, SrLootTags, SrName;
        static bool _inTnh;
        // Starting-weapon lists on the character, swapped for the run and put back when it ends.
        static readonly Dictionary<TNH_CharacterDef.LoadoutEntry, List<FVRObject>> _savedLists =
            new Dictionary<TNH_CharacterDef.LoadoutEntry, List<FVRObject>>();
        static readonly FieldInfo CharField = AccessTools.Field(typeof(TNH_Manager), "C");

        // ------------------------------------------------------------------ Take and Hold

        internal static void TnhStartPrefix(TNH_Manager __instance)
        {
            _inTnh = true;
            Restore();
            if (ReferenceEquals(Plugin, null) || !Plugin.PosedOnlyTnh) return;
            var c = CharField != null ? CharField.GetValue(__instance) as TNH_CharacterDef : null;
            if (c == null) return;
            Plugin.TellOnce("tnh-run", "on for Take and Hold");
            foreach (var e in new[] { c.Weapon_Primary, c.Weapon_Secondary, c.Weapon_Tertiary, c.Item_Primary, c.Item_Secondary, c.Item_Tertiary, c.Item_Shield })
            {
                if (e == null || e.ListOverride == null || _savedLists.ContainsKey(e)) continue;
                var f = Plugin.FilterPosed(e.ListOverride);
                if (f == null) continue;
                _savedLists[e] = e.ListOverride;
                e.ListOverride = f;
            }
        }

        internal static void TnhEndPostfix()
        {
            _inTnh = false;
            Restore();
        }

        static void Restore()
        {
            foreach (var kv in _savedLists) if (kv.Key != null) kv.Key.ListOverride = kv.Value;
            _savedLists.Clear();
        }

        internal static void TablePostfix(ObjectTable __instance, ObjectTableDef d)
        {
            try
            {
                if (ReferenceEquals(Plugin, null) || !Plugin.PosedOnlyTnh || __instance == null) return;
                if (!_inTnh && GM.TNH_Manager == null) return;
                var name = d != null ? d.name : "?";
                var f = Plugin.FilterPosed(__instance.Objs);
                if (f != null) __instance.Objs = f;
                else if (HasUnposedGun(__instance.Objs)) Plugin.TellOnce("tnh:" + name, "table '" + name + "' has no posed guns, so it keeps all of them");
                if (__instance.VaultFiles != null && __instance.VaultFiles.Count > 0)
                {
                    var keep = __instance.VaultFiles.FindAll(v => Plugin.GroupState(VaultIds(v)) != 0);
                    if (keep.Count > 0) __instance.VaultFiles = keep;
                    else Plugin.TellOnce("tnhv:" + name, "table '" + name + "' has no posed guns in its saved loadouts, so it keeps all of them");
                }
            }
            catch (Exception e) { if (!ReferenceEquals(Plugin, null)) Plugin.TellOnce("tnh-err", "skipped a Take and Hold table: " + e.Message); }
        }

        static bool HasUnposedGun(List<FVRObject> list)
        {
            if (list != null) foreach (var o in list) if (!ReferenceEquals(o, null) && o.Category == FVRObject.ObjectCategory.Firearm) return true;
            return false;
        }

        static IEnumerable<string> VaultIds(VaultFile v)
        {
            if (v == null || v.Objects == null) yield break;
            foreach (var o in v.Objects)
                if (o != null && o.Elements != null)
                    foreach (var el in o.Elements) if (el != null) yield return el.ObjectID;
        }

        // ------------------------------------------------------------------ Supply Raid

        // Every Supply Raid spawn (buy menu, starting gear, loot drops, mod table) goes through
        // SR_Global.SpawnLoot(table, itemCategory, ...). The category's lists are swapped for posed-only copies
        // for the call and put back afterwards.
        internal static void SrPrefix(LootTable table, object itemCategory, out object[] __state)
        {
            __state = null;
            try
            {
                if (ReferenceEquals(Plugin, null) || !Plugin.PosedOnlySr || table == null || itemCategory == null) return;
                var groups = SrGroups.GetValue(itemCategory) as IList;
                List<FVRObject> loot = table.Loot;
                bool tags = SrLootTags == null || (bool)SrLootTags.GetValue(itemCategory);

                var newLoot = Plugin.FilterPosed(loot);
                IList newGroups = null;
                int keptGroups = groups != null ? groups.Count : 0;
                bool posedGroup = false, droppedGroup = false;
                if (groups != null && groups.Count > 0)
                {
                    newGroups = (IList)Activator.CreateInstance(groups.GetType());
                    foreach (var g in groups)
                    {
                        int st = Plugin.GroupState(g != null ? SrGroupIds.GetValue(g) as IEnumerable<string> : null);
                        if (st == 0) { droppedGroup = true; continue; }
                        if (st == 2) posedGroup = true;
                        newGroups.Add(g);
                    }
                    keptGroups = newGroups.Count;
                }

                // Any posed gun left in this category? If not, leave it as it is.
                // Tagged loot only counts when the category uses it (lootTagsEnabled) or has no object groups.
                bool lootUsed = tags || keptGroups == 0 && (groups == null || groups.Count == 0);
                bool lootHasPosed = lootUsed && (newLoot != null || (loot != null && loot.Exists(o => Plugin.IsPosedGun(o))));
                if (!lootHasPosed && !posedGroup)
                {
                    if (HasUnposedGun(loot) || droppedGroup)
                        Plugin.TellOnce("sr:" + SrName.GetValue(itemCategory), "Supply Raid category '" + SrName.GetValue(itemCategory) + "' has no posed guns, so it keeps all of them");
                    return;
                }

                // A category with posed groups but only unposed tagged loot: spawn from the groups alone.
                bool dropTags = tags && keptGroups > 0 && !lootHasPosed && HasUnposedGun(loot);
                if (newLoot == null && !droppedGroup && !dropTags) return;

                __state = new object[] { table, loot, itemCategory, groups, tags };
                if (newLoot != null) table.Loot = newLoot;
                if (droppedGroup) SrGroups.SetValue(itemCategory, newGroups);
                if (dropTags && SrLootTags != null) SrLootTags.SetValue(itemCategory, false);
            }
            catch (Exception e)
            {
                if (!ReferenceEquals(Plugin, null)) Plugin.TellOnce("sr-err", "skipped a Supply Raid spawn: " + e.Message);
                SrRestore(__state);
                __state = null;
            }
        }

        internal static Exception SrFinalizer(Exception __exception, object[] __state)
        {
            SrRestore(__state);
            return __exception;
        }

        static void SrRestore(object[] s)
        {
            if (s == null) return;
            try
            {
                ((LootTable)s[0]).Loot = (List<FVRObject>)s[1];
                SrGroups.SetValue(s[2], s[3]);
                if (SrLootTags != null) SrLootTags.SetValue(s[2], s[4]);
            }
            catch { }
        }
    }
}
