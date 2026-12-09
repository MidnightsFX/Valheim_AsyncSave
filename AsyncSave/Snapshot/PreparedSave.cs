using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace AsyncSave.Snapshot
{
    /// What ZDOMan.PrepareSave leaves behind, built during the walk for other mods' PrepareSave hooks.
    ///
    /// Mods that add save-only data (Voxheim, Rivers and Lakes) read and replace entries in
    /// m_saveData's clone lists and ZDOExtraData's s_save* tables from a PrepareSave postfix, and check
    /// that the lists hold clones, not live ZDOs. Vanilla builds both on one frame: a clone of every ZDO
    /// in the chunks being written, and a copy of every ZDO's extra data in the world. Here the clones
    /// come from a pool and are filled as each ZDO is serialized, and the tables only cover this save's
    /// ZDOs and point at the live inner dictionaries rather than copying them. That is no weaker than
    /// vanilla's copy: BinarySearchDictionary.Clone is a MemberwiseClone that shares its key and value
    /// arrays with the live one, so an edit in place reaches live data in vanilla too, and mods replace
    /// entries instead.
    ///
    /// Our bytes are what gets written. FoldBack compares the tables with live data after the hooks
    /// have run, and re-serializes from the tables any ZDO whose entry a hook replaced, added or removed,
    /// exactly as vanilla's ZDO.Save would have read it.
    internal static class PreparedSave
    {
        /// This walk builds the stand-in; set when another mod hooks either PrepareSave.
        public static bool Enabled;

        private static ZDO[] _clones = new ZDO[0];

        private static readonly Table<BinarySearchDictionary<int, float>> Floats =
            new Table<BinarySearchDictionary<int, float>>(() => ZDOExtraData.s_floats,
                () => ZDOExtraData.s_saveFloats, t => ZDOExtraData.s_saveFloats = t);
        private static readonly Table<BinarySearchDictionary<int, Vector3>> Vec3s =
            new Table<BinarySearchDictionary<int, Vector3>>(() => ZDOExtraData.s_vec3,
                () => ZDOExtraData.s_saveVec3s, t => ZDOExtraData.s_saveVec3s = t);
        private static readonly Table<BinarySearchDictionary<int, Quaternion>> Quats =
            new Table<BinarySearchDictionary<int, Quaternion>>(() => ZDOExtraData.s_quats,
                () => ZDOExtraData.s_saveQuats, t => ZDOExtraData.s_saveQuats = t);
        private static readonly Table<BinarySearchDictionary<int, int>> Ints =
            new Table<BinarySearchDictionary<int, int>>(() => ZDOExtraData.s_ints,
                () => ZDOExtraData.s_saveInts, t => ZDOExtraData.s_saveInts = t);
        private static readonly Table<BinarySearchDictionary<int, long>> Longs =
            new Table<BinarySearchDictionary<int, long>>(() => ZDOExtraData.s_longs,
                () => ZDOExtraData.s_saveLongs, t => ZDOExtraData.s_saveLongs = t);
        private static readonly Table<BinarySearchDictionary<int, string>> Strings =
            new Table<BinarySearchDictionary<int, string>>(() => ZDOExtraData.s_strings,
                () => ZDOExtraData.s_saveStrings, t => ZDOExtraData.s_saveStrings = t);
        private static readonly Table<BinarySearchDictionary<int, byte[]>> Bytes =
            new Table<BinarySearchDictionary<int, byte[]>>(() => ZDOExtraData.s_byteArrays,
                () => ZDOExtraData.s_saveByteArrays, t => ZDOExtraData.s_saveByteArrays = t);
        private static readonly Table<ZDOConnectionHashData> Connections =
            new Table<ZDOConnectionHashData>(() => ZDOExtraData.s_connectionsHashData,
                () => ZDOExtraData.s_saveConnections, t => ZDOExtraData.s_saveConnections = t);

        private static readonly ITable[] Tables = { Floats, Vec3s, Quats, Ints, Longs, Strings, Bytes, Connections };

        private static readonly List<List<ZDO>> _lists = new List<List<ZDO>>();
        private static readonly List<int> _listVersions = new List<int>();
        private static readonly List<Tuple<ZoneSystem.ChunkIndex, List<ZDO>>> _published =
            new List<Tuple<ZoneSystem.ChunkIndex, List<ZDO>>>();
        private static ZDOMan.SaveData _publishedData;

        private static readonly HashSet<int> _marks = new HashSet<int>();
        private static readonly HashSet<int> _rebuild = new HashSet<int>();
        private static readonly ZPackage _pkg = new ZPackage();

        /// ZDO.Clone without the allocation: copies every instance field, so a field a game update
        /// adds is carried along without a change here.
        private static readonly Action<ZDO, ZDO> CopyFields = BuildCopier();

        private static Action<ZDO, ZDO> BuildCopier()
        {
            var dm = new DynamicMethod("AsyncSave_CopyZdo", null, new[] { typeof(ZDO), typeof(ZDO) }, typeof(ZDO), true);
            var il = dm.GetILGenerator();
            foreach (var f in typeof(ZDO).GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Ldfld, f);
                il.Emit(OpCodes.Stfld, f);
            }
            il.Emit(OpCodes.Ret);
            return (Action<ZDO, ZDO>)dm.CreateDelegate(typeof(Action<ZDO, ZDO>));
        }

        /// Empty the tables for a walk of about `expected` ZDOs, a step at a time: on a whole-world save
        /// each table is a large allocation of its own.
        public static IEnumerable<bool> Begin(int expected)
        {
            if (_clones.Length < expected) Array.Resize(ref _clones, expected);
            foreach (var t in Tables)
            {
                yield return true;
                t.Reset(expected);
            }
        }

        /// Called from ZdoSerializer.Write with the lookups it has already made, so filling the tables
        /// costs only the inserts.
        public static void Record(ZDOID uid,
                                  BinarySearchDictionary<int, float> floats,
                                  BinarySearchDictionary<int, Vector3> vec3s,
                                  BinarySearchDictionary<int, Quaternion> quats,
                                  BinarySearchDictionary<int, int> ints,
                                  BinarySearchDictionary<int, long> longs,
                                  BinarySearchDictionary<int, string> strings,
                                  BinarySearchDictionary<int, byte[]> bytes,
                                  ZDOConnectionHashData conn)
        {
            if (floats != null) Floats.Mine[uid] = floats;
            if (vec3s != null) Vec3s.Mine[uid] = vec3s;
            if (quats != null) Quats.Mine[uid] = quats;
            if (ints != null) Ints.Mine[uid] = ints;
            if (longs != null) Longs.Mine[uid] = longs;
            if (strings != null) Strings.Mine[uid] = strings;
            if (bytes != null) Bytes.Mine[uid] = bytes;
            if (conn != null) Connections.Mine[uid] = conn;
        }

        /// The clone for a freshly appended entry.
        public static void Fill(int index, ZDO live)
        {
            if (index >= _clones.Length) Array.Resize(ref _clones, Math.Max(index + 1, _clones.Length + (_clones.Length >> 1) + 1024));
            var clone = _clones[index];
            if (clone == null) _clones[index] = clone = new ZDO();
            CopyFields(live, clone);
            clone.SaveClone = true;
        }

        /// A rewritten entry: the clone again, and table entries live data no longer has.
        public static void Refresh(int index, ZDO live)
        {
            Fill(index, live);
            foreach (var t in Tables) t.Sync(live.m_uid);
        }

        /// Note live table versions just before the hooks run, so the body can tell what a prefix wrote
        /// straight into live data without going through ZDO.Set.
        public static void MarkLive()
        {
            foreach (var t in Tables) t.MarkLive();
        }

        /// Entry indexes whose live extra data a prefix replaced, added or removed directly.
        public static HashSet<int> CollectLiveChanges()
        {
            _marks.Clear();
            foreach (var t in Tables)
            {
                if (t.LiveMoved) t.Diff(t.MineAsSave, _marks);
            }
            return _marks;
        }

        /// A chunk's clone list, built as soon as the walk closes its run of entries, so that on a
        /// whole-world save Publish's frame has only late entries and removals left to apply.
        public static void ListChunk(int slot)
        {
            while (_lists.Count <= slot) _lists.Add(new List<ZDO>());
            var list = _lists[slot];
            list.Clear();
            var range = SnapshotState.ChunkRanges[slot];
            if (list.Capacity < range.Count || list.Capacity > 4 * range.Count + 65536) list.Capacity = range.Count;
            int end = range.Start + range.Count;
            for (int i = range.Start; i < end; ++i) list.Add(_clones[i]);
        }

        /// ZDOMan.PrepareSave's half: m_saveData, with one clone list per chunk this save writes.
        public static void Publish(ZDOMan zdoMan)
        {
            var entries = SnapshotState.Entries;
            var ranges = SnapshotState.ChunkRanges;
            var overflow = SnapshotState.Overflow;
            var removes = SnapshotState.PendingRemoves;
            bool anyRemoves = removes.Count > 0;

            _rebuild.Clear();
            foreach (var uid in removes)
            {
                int index, slot;
                if (SnapshotState.Visited.TryGetIndex(uid, out index) && (slot = RunOf(index)) >= 0) _rebuild.Add(slot);
            }

            _listVersions.Clear();
            int cursor = 0;
            for (int slot = 0; slot < SnapshotState.ChunkCount; ++slot)
            {
                var list = _lists[slot];
                var range = ranges[slot];
                if (_rebuild.Contains(slot))
                {
                    list.Clear();
                    int end = range.Start + range.Count;
                    for (int i = range.Start; i < end; ++i)
                    {
                        if (!removes.Contains(entries[i].Uid)) list.Add(_clones[i]);
                    }
                }
                while (cursor < overflow.Count && (int)(overflow[cursor] >> 32) == slot)
                {
                    int i = (int)overflow[cursor++];
                    if (anyRemoves && removes.Contains(entries[i].Uid)) continue;
                    list.Add(_clones[i]);
                }
                _listVersions.Add(ChangeCounter<List<ZDO>>.Of(list));
            }

            var saveData = new ZDOMan.SaveData();
            _published.Clear();
            var order = SnapshotState.SlotsInVanillaOrder();
            for (int i = 0; i < SnapshotState.ChunkCount; ++i)
            {
                int slot = order[i];
                var tuple = new Tuple<ZoneSystem.ChunkIndex, List<ZDO>>(ranges[slot].Index, _lists[slot]);
                saveData.m_objectsByChunk.Add(tuple);
                _published.Add(tuple);
            }
            saveData.m_numFiles = SnapshotState.TotalChunkFiles + 4;
            saveData.m_dirtyFiles = saveData.m_objectsByChunk.Count + 4;
            zdoMan.m_saveData = saveData;
            _publishedData = saveData;

            if (anyRemoves)
            {
                foreach (var uid in removes)
                {
                    foreach (var t in Tables) t.Remove(uid);
                }
            }
        }

        /// The chunk whose run of entries holds `index`, or -1 for an entry filed late, outside every
        /// run. Runs are opened one after another, so they are in entry order.
        private static int RunOf(int index)
        {
            var ranges = SnapshotState.ChunkRanges;
            int lo = 0, hi = SnapshotState.ChunkCount - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (index < ranges[mid].Start) hi = mid - 1;
                else if (index >= ranges[mid].Start + ranges[mid].Count) lo = mid + 1;
                else return mid;
            }
            return -1;
        }

        /// ZDOExtraData.PrepareSave's half. The connection hashes were regenerated at the start of the
        /// walk and our bytes carry those, so they are not regenerated here.
        public static void PublishTables()
        {
            foreach (var t in Tables) t.Publish();
        }

        /// After every hook has run: carry their changes into our bytes. Throws when a hook replaced
        /// m_saveData or changed which chunks it lists, which the caller hands back to vanilla.
        public static void FoldBack(ZDOMan zdoMan, out int reserialized, out int overridden)
        {
            reserialized = 0;
            overridden = 0;

            var saveData = zdoMan.m_saveData;
            var chunks = saveData?.m_objectsByChunk;
            if (saveData != _publishedData || chunks == null || chunks.Count != _published.Count)
            {
                throw new HookChangedSaveException("another mod replaced the prepared save or changed its chunk list");
            }
            for (int i = 0; i < chunks.Count; ++i)
            {
                if (chunks[i] != _published[i])
                {
                    throw new HookChangedSaveException("another mod changed the prepared save's chunk list");
                }
            }

            _marks.Clear();
            foreach (var t in Tables)
            {
                if (t.SaveMoved) t.Diff(t.CurrentSave, _marks);
            }

            var entries = SnapshotState.Entries;
            foreach (int index in _marks)
            {
                Reserialize(_clones[index], ref entries[index]);
                ++reserialized;
            }

            int cursor = 0;
            for (int slot = 0; slot < SnapshotState.ChunkCount; ++slot)
            {
                if (ListMatches(slot, ref cursor)) continue;
                Override(slot, _lists[slot]);
                ++overridden;
            }
        }

        /// Whether a hook left a chunk's clone list as published, item for item. Slots are checked in
        /// order, so the sorted overflow is read with one cursor across all of them.
        private static bool ListMatches(int slot, ref int cursor)
        {
            var list = _lists[slot];
            var overflow = SnapshotState.Overflow;
            if (ChangeCounter<List<ZDO>>.Of(list) == _listVersions[slot])
            {
                while (cursor < overflow.Count && (int)(overflow[cursor] >> 32) == slot) ++cursor;
                return true;
            }

            var entries = SnapshotState.Entries;
            var removes = SnapshotState.PendingRemoves;
            bool anyRemoves = removes.Count > 0;
            var range = SnapshotState.ChunkRanges[slot];

            bool same = true;
            int at = 0;
            int end = range.Start + range.Count;
            for (int i = range.Start; same && i < end; ++i)
            {
                if (anyRemoves && removes.Contains(entries[i].Uid)) continue;
                same = at < list.Count && list[at++] == _clones[i];
            }
            for (; cursor < overflow.Count && (int)(overflow[cursor] >> 32) == slot; ++cursor)
            {
                int i = (int)overflow[cursor];
                if (!same || (anyRemoves && removes.Contains(entries[i].Uid))) continue;
                same = at < list.Count && list[at++] == _clones[i];
            }
            return same && at == list.Count;
        }

        /// One ZDO as vanilla's ZDO.Save writes it from the prepared tables, appended to the buffer.
        private static void Reserialize(ZDO clone, ref SnapshotEntry e)
        {
            _pkg.Clear();
            clone.Save(_pkg);
            _pkg.Flush();
            var stream = _pkg.m_stream;
            int length = (int)stream.Length;

            var buffer = SnapshotState.Buffer;
            buffer.EnsureFree(length);
            Buffer.BlockCopy(stream.GetBuffer(), 0, buffer.Data, buffer.Position, length);
            e.Block = buffer.Block;
            e.Offset = buffer.Position;
            e.Length = length;
            buffer.Position += length;
        }

        /// A chunk whose clone list a hook changed is written from that list, as vanilla would.
        private static void Override(int slot, List<ZDO> list)
        {
            _pkg.Clear();
            foreach (var zdo in list) zdo.Save(_pkg);
            SnapshotState.ChunkRanges[slot].Override = _pkg.GetArray();
            SnapshotState.ChunkRanges[slot].OverrideCount = list.Count;
        }

        /// Keep the pools near the size this save needed, so one large save (a world's first, which
        /// writes every chunk) is not carried for the rest of the session.
        public static void Trim(int used)
        {
            int keep = Math.Max(used + (used >> 1), 1024);
            if (_clones.Length > keep * 2) Array.Resize(ref _clones, keep);
            if (_lists.Count > SnapshotState.ChunkCount) _lists.RemoveRange(SnapshotState.ChunkCount, _lists.Count - SnapshotState.ChunkCount);
        }

        public static void Release()
        {
            Enabled = false;
            _clones = new ZDO[0];
            _lists.Clear();
            _listVersions.Clear();
            _published.Clear();
            _publishedData = null;
            foreach (var t in Tables) t.Release();
        }

        private interface ITable
        {
            void Reset(int expected);
            void Sync(ZDOID uid);
            void Remove(ZDOID uid);
            void MarkLive();
            bool LiveMoved { get; }
            void Publish();
            bool SaveMoved { get; }
            void Diff(object save, HashSet<int> marks);
            object MineAsSave { get; }
            object CurrentSave { get; }
            void Release();
        }

        private sealed class Table<TV> : ITable where TV : class
        {
            public Dictionary<ZDOID, TV> Mine = new Dictionary<ZDOID, TV>(ZdoIdComparer.Instance);

            private readonly Func<Dictionary<ZDOID, TV>> _live;
            private readonly Func<Dictionary<ZDOID, TV>> _save;
            private readonly Action<Dictionary<ZDOID, TV>> _setSave;
            private int _capacity;
            private int _liveVersion;
            private int _publishedMineVersion;

            public Table(Func<Dictionary<ZDOID, TV>> live, Func<Dictionary<ZDOID, TV>> save,
                         Action<Dictionary<ZDOID, TV>> setSave)
            {
                _live = live;
                _save = save;
                _setSave = setSave;
            }

            /// Sized up front as vanilla's copy is, since growing it rehashes every entry on one frame of
            /// the walk. Replaced rather than cleared when far too big: Clear memsets its whole capacity.
            public void Reset(int expected)
            {
                int want = Math.Min(expected, _live().Count);
                if (want > _capacity || (_capacity > 4 * want && _capacity > 65536))
                {
                    Mine = new Dictionary<ZDOID, TV>(want, ZdoIdComparer.Instance);
                    _capacity = want;
                }
                else
                {
                    Mine.Clear();
                }
            }

            public void Sync(ZDOID uid)
            {
                if (_live().TryGetValue(uid, out var value)) Mine[uid] = value;
                else Mine.Remove(uid);
            }

            public void Remove(ZDOID uid) => Mine.Remove(uid);

            public void MarkLive() => _liveVersion = ChangeCounter<Dictionary<ZDOID, TV>>.Of(_live());

            public bool LiveMoved => ChangeCounter<Dictionary<ZDOID, TV>>.Of(_live()) != _liveVersion;

            public void Publish()
            {
                if (Mine.Count > _capacity) _capacity = Mine.Count;
                _setSave(Mine);
                _publishedMineVersion = ChangeCounter<Dictionary<ZDOID, TV>>.Of(Mine);
            }

            /// Hooks replaced the table or changed it. A live entry a hook replaces after Publish is not
            /// in vanilla's save either, since vanilla copied its tables in the body, so it needs no
            /// look: checking the whole table for one (as Longship Upgrades does for its ships) cost
            /// hundreds of milliseconds on a large world's first save.
            public bool SaveMoved => _save() != Mine || ChangeCounter<Dictionary<ZDOID, TV>>.Of(Mine) != _publishedMineVersion;

            public object MineAsSave => Mine;
            public object CurrentSave => _save();

            /// Marks every entry of this save whose value in `saveObj` is not the live one. Walks
            /// whichever of the live table and the save is smaller: byte arrays are on a few ZDOs in
            /// the world, floats on nearly all of them.
            public void Diff(object saveObj, HashSet<int> marks)
            {
                var save = saveObj as Dictionary<ZDOID, TV>;
                if (save == null) return;
                var live = _live();
                var visited = SnapshotState.Visited;
                var removes = SnapshotState.PendingRemoves;
                int n = SnapshotState.EntryCount;
                int index;

                if (live.Count <= n)
                {
                    foreach (var kv in live)
                    {
                        if (!visited.TryGetIndex(kv.Key, out index) || removes.Contains(kv.Key)) continue;
                        save.TryGetValue(kv.Key, out var mine);
                        if (!ReferenceEquals(mine, kv.Value)) marks.Add(index);
                    }
                    foreach (var kv in save)
                    {
                        if (live.ContainsKey(kv.Key)) continue;
                        if (visited.TryGetIndex(kv.Key, out index) && !removes.Contains(kv.Key)) marks.Add(index);
                    }
                    return;
                }

                var entries = SnapshotState.Entries;
                for (int i = 0; i < n; ++i)
                {
                    var uid = entries[i].Uid;
                    live.TryGetValue(uid, out var l);
                    save.TryGetValue(uid, out var s);
                    if (!ReferenceEquals(l, s) && !removes.Contains(uid)) marks.Add(i);
                }
            }

            public void Release()
            {
                Mine = new Dictionary<ZDOID, TV>(ZdoIdComparer.Instance);
                _capacity = 0;
            }
        }

        /// The private change counter Dictionary and List keep for their enumerators. Without it every
        /// check reports a change, which costs a scan per save but never misses one.
        private static class ChangeCounter<T> where T : class
        {
            private static readonly AccessTools.FieldRef<T, int> Ref = Find();
            private static int _unknown;

            private static AccessTools.FieldRef<T, int> Find()
            {
                foreach (string name in new[] { "version", "_version" })
                {
                    var f = AccessTools.Field(typeof(T), name);
                    if (f != null && f.FieldType == typeof(int)) return AccessTools.FieldRefAccess<T, int>(f);
                }
                return null;
            }

            public static int Of(T collection)
            {
                if (collection == null) return 0;
                return Ref != null ? Ref(collection) : ++_unknown;
            }
        }
    }

    /// A PrepareSave hook changed the prepared save in a way FoldBack cannot carry into our bytes.
    internal sealed class HookChangedSaveException : Exception
    {
        public HookChangedSaveException(string message) : base(message) { }
    }
}
