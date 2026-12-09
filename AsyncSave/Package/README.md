# AsyncSave

AsyncSave moves Valheim's world and character saves off the main thread, so a save no longer
freezes the game. Nothing about the save *format* changes: on the game version it was built for,
the bytes it writes are the bytes vanilla would have written. A game update can change those bytes,
so update AsyncSave along with the game.

The two halves are independent and neither syncs anything over the network, so the same DLL runs
unmodified on a dedicated server, a client, or a host, any mix is supported.

## How it works

### World save (server or host)

Vanilla's `ZNet.SaveWorld` clones every ZDO in the world into a fresh list, on one frame, and only
then hands it to the writer thread. AsyncSave replaces that with a coroutine that walks
`ZDOMan`'s sectors across many frames, serializing each ZDO straight into a reusable buffer, while
the writer thread waits on it.

Mods that add their own data to the world save as it is prepared (Path of Valheiman, Voxheim,
Rivers and Lakes, Longship Upgrades) keep working. Their patches on `ZDOMan.PrepareSave`,
`ZDOExtraData.PrepareSave` and `ZoneSystem.PrepareSave` still run, at the point vanilla runs them,
around a stand-in body that hands them what vanilla's body would have built: the clone of each
chunk's ZDOs and the save tables. What they change there is written as they left it, and a mod that
stops a save stops it as it would without AsyncSave. Their own work in those patches still happens
on the frame the save is prepared, as it does in vanilla. A mod that rewrites the body of one of those
methods is the exception: its change does not apply to background saves, and AsyncSave names it in
the log.

### Character save (anywhere there is a local player)

Vanilla's minimap save writes 8.4 million individual booleans through a `BinaryWriter`, then
gzips the result and writes the `.fch` synchronously. AsyncSave bulk-copies the explored arrays
(two `memcpy`s producing the identical byte sequence), then hands compression, hashing and the
file write to a background worker. The parts that touch Unity-owned or gameplay-mutated state stay
on the main thread.

The character save made on quit, logout and shutdown still runs synchronously and in full before the
scene goes away, so it is never in flight; only its minimap step uses the bulk copy.

### Steam Cloud writes (anywhere a save goes to Steam Cloud)

The game's Steam Cloud writer allocates a 100 MB buffer for every file it writes, whatever the file's
size, so one save of a cloud world or character allocates gigabytes. Allocating that much from a
background writer also stalls the main thread, which waits on the garbage collector. AsyncSave sizes
that buffer to the file instead; Steam receives the same bytes in the same calls. This applies to every
cloud write, with or without the two settings above.

### Automatic stand-downs

If the mod cannot safely run — it fails to patch `ZNet.SaveWorld`, the `.fch` layout is not the one
this build was written against, the revision hooks are missing, or the host is big-endian — it
disables the affected half or falls back to `FullScan` **for that session only** and logs why. Your
config file is never rewritten, so the setting you chose is still there next launch. If the game's
Steam Cloud writer no longer looks the way this build expects, it is left as the game wrote it.

## Requirements

BepInEx. No dependencies on other mods. Incompatible with SmoothSave (they patch the same paths);
BepInEx will refuse to load both.

<!--
AI_Assisted_Creation: This assembly was partially or fully created with the assistance of generative AI (Claude Code, using Anthropic's Claude models).
AI_Model_Vendor: Anthropic
-->

---

If you enjoy my mods donations are appreciated. My mods will never be paid and donations are not required.

<a href="https://ko-fi.com/midnightsfx"><img height="36" src="https://storage.ko-fi.com/cdn/kofi2.png?v=3" alt="Support me on Ko-fi"></a>
