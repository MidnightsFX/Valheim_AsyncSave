using System.Collections.Generic;
using AsyncSave.Patches;

namespace AsyncSave.Snapshot
{
    /// Stand-in for ZoneSystem.PrepareSave's clones, copied into pooled arrays.
    ///
    /// Vanilla's PrepareSave rehashes every generated zone into a new HashSet and copies every
    /// location instance into a new List, on the main thread in one frame. HashSet and Dictionary
    /// CopyTo are linear slot walks with no hashing, and once the arrays have grown to world size
    /// they allocate nothing. The global keys still go through PrepareSave, because other mods add
    /// to that clone (see ZonePrepareSavePatch).
    ///
    /// Enumeration order is what keeps the output byte-identical: vanilla's clone is built by
    /// sequential Add over the source's slot order, and CopyTo walks the same slots in that order.
    ///
    /// The arrays only grow within a session; ReleasePools hands them back when the world unloads.
    internal static class ZoneSnapshot
    {
        public static Vector2s[] Zones = new Vector2s[16384];
        public static int ZoneCount;

        public static ZoneSystem.LocationInstance[] Locations = new ZoneSystem.LocationInstance[8192];
        public static int LocationCount;

        public static string[] GlobalKeys = new string[64];
        public static int GlobalKeyCount;

        /// Scratch for the save-thread equivalent of vanilla's RemoveWhere filter. Kept
        /// separate from GlobalKeys so the capture stays intact and the write is repeatable
        /// (the verify harness runs the write twice).
        public static string[] FilteredKeys = new string[64];

        public static bool LocationsGenerated;

        /// Deliberately separate from SnapshotState.ReadyForWrite. ZoneSystem.Save runs after
        /// ZDOMan.SaveChunks (ZNet.SaveWorldThread), and that one clears its own flag on the way
        /// out - sharing a flag would drop the zone write into the vanilla path with null
        /// m_temp*SaveClone fields and NRE inside vanilla's try/catch.
        public static volatile bool Ready;

        /// Main thread, no yields - the copy must be atomic with respect to zone generation.
        public static void Capture(ZoneSystem zs)
        {
            var zones = zs.m_generatedZones;
            Grow(ref Zones, zones.Count);
            zones.CopyTo(Zones, 0);
            ZoneCount = zones.Count;

            // LocationInstance is a struct holding a reference to a shared ZoneLocation, so
            // this copy aliases the same ZoneLocation objects the save thread will read
            // m_prefabName from. Vanilla's List clone aliases them identically - no new
            // cross-thread exposure.
            var locations = zs.m_locationInstances;
            Grow(ref Locations, locations.Count);
            locations.Values.CopyTo(Locations, 0);
            LocationCount = locations.Count;

            ZonePrepareSavePatch.StandIn = true;
            try
            {
                zs.PrepareSave();
                HashSet<string> keys = zs.m_tempGlobalKeysSaveClone ?? zs.m_globalKeys;
                Grow(ref GlobalKeys, keys.Count);
                keys.CopyTo(GlobalKeys, 0);
                GlobalKeyCount = keys.Count;
                Grow(ref FilteredKeys, keys.Count);
            }
            finally
            {
                // ZoneSavePatch writes from the arrays and never reaches the end of ZoneSystem.Save,
                // which is what clears these. No vanilla save can be holding them: a sync save aborts
                // the snapshot before it prepares, and an async one does not start while a save
                // thread is alive.
                ZonePrepareSavePatch.StandIn = false;
                zs.m_tempGeneratedZonesSaveClone = null;
                zs.m_tempGlobalKeysSaveClone = null;
                zs.m_tempLocationsSaveClone = null;
            }

            LocationsGenerated = zs.LocationsGenerated;
        }

        public static void Reset()
        {
            Ready = false;
        }

        /// Drop the arrays back to seed size when a world unloads - see SnapshotState.ReleasePools.
        public static void ReleasePools()
        {
            Ready = false;
            Zones = new Vector2s[16384];
            ZoneCount = 0;
            Locations = new ZoneSystem.LocationInstance[8192];
            LocationCount = 0;
            GlobalKeys = new string[64];
            GlobalKeyCount = 0;
            FilteredKeys = new string[64];
        }

        /// Size the arrays for a world before its first save, from the live counts. These are the
        /// grows Capture would otherwise do on the first save's closing block; WorldLoadPatch
        /// calls this on the loading screen instead.
        public static void Presize(int zones, int locations, int keys)
        {
            Grow(ref Zones, zones);
            Grow(ref Locations, locations);
            Grow(ref GlobalKeys, keys);
            Grow(ref FilteredKeys, keys);
        }

        private static void Grow<T>(ref T[] arr, int need)
        {
            if (arr.Length >= need) return;
            int cap = arr.Length < 16 ? 16 : arr.Length;
            while (cap < need) cap *= 2;
            arr = new T[cap];
        }
    }
}
