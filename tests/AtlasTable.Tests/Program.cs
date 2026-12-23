using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Net;
using AtlasTable.Common.Sync;

// Offline checks for the parts of Atlas Table that do not need a running game.
// Run with: dotnet run -c Release (after building AtlasTable.sln with -c Release).

int fails = 0;
var rng = new Random(1);

void Check(bool ok, string what)
{
	Console.WriteLine((ok ? "PASS " : "FAIL ") + what);
	if (!ok)
		fails++;
}

bool Throws(Action action)
{
	try {
		action();
		return false;
	}
	catch (Exception) {
		return true;
	}
}

SectionData Random(int w, int h, double fill)
{
	var d = new SectionData(w, h);
	for (int i = 0; i < w * h; i++) {
		if (rng.NextDouble() >= fill)
			continue;
		d.Light[i] = (byte)rng.Next(1, 256);
		d.Type[i] = (ushort)rng.Next(1, 5000);
		d.Color[i] = (byte)rng.Next(0, 128);
	}
	return d;
}

// Type and color only matter where light != 0.
bool Same(SectionData a, SectionData b) =>
	a.W == b.W && a.H == b.H && a.Light.SequenceEqual(b.Light)
	&& Enumerable.Range(0, a.Light.Length)
		.All(i => a.Light[i] == 0 || (a.Type[i] == b.Type[i] && a.Color[i] == b.Color[i]));

SectionData Tiles(params (int index, byte light, ushort type)[] tiles)
{
	var d = new SectionData(200, 150);
	foreach (var (index, light, type) in tiles) {
		d.Light[index] = light;
		d.Type[index] = type;
	}
	return d;
}

// ---------------------------------------------------------------- codec
foreach (double fill in new[] { 0.0, 0.3, 1.0 }) {
	var d = Random(200, 150, fill);
	byte[] e = SectionCodec.Encode(d);
	Check(Same(d, SectionCodec.Decode(e, 200, 150)), $"codec roundtrip fill={fill} ({e.Length} bytes)");
}

var edge = Random(37, 150, 0.5);
Check(Same(edge, SectionCodec.Decode(SectionCodec.Encode(edge), 37, 150)), "codec partial edge section");

byte[] enc = SectionCodec.Encode(Random(200, 150, 0.5));
Check(Throws(() => SectionCodec.Decode(enc, 199, 150)), "codec rejects wrong size");
Check(Throws(() => SectionCodec.Decode(enc[..(enc.Length / 2)], 200, 150)), "codec rejects truncated data");
Check(Throws(() => SectionCodec.Decode(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, 200, 150)), "codec rejects garbage");

// Decompression bomb: a valid header followed by 200 MB of zeros must be rejected
// without inflating past the expected section size.
{
	using var ms = new MemoryStream();
	using (var z = new DeflateStream(ms, CompressionLevel.Optimal, true)) {
		z.WriteByte(1);
		z.Write(BitConverter.GetBytes((ushort)200));
		z.Write(BitConverter.GetBytes((ushort)150));
		var zeros = new byte[1 << 20];
		for (int i = 0; i < 200; i++)
			z.Write(zeros);
	}
	var sw = Stopwatch.StartNew();
	bool rejected = Throws(() => SectionCodec.Decode(ms.ToArray(), 200, 150));
	Check(rejected && sw.ElapsedMilliseconds < 500,
		$"codec rejects 200MB decompression bomb quickly ({sw.ElapsedMilliseconds} ms, {ms.Length} bytes)");
}

// ---------------------------------------------------------------- assembler
{
	var asm = new Assembler(1 << 20);
	var payload = new byte[150_000];
	rng.NextBytes(payload);
	byte[] got = null;
	const int parts = 3;
	for (int i = parts - 1; i >= 0; i--) {
		int off = i * Packets.FragmentSize;
		int len = Math.Min(Packets.FragmentSize, payload.Length - off);
		var fragment = new Packets.Fragment {
			Session = 1, Index = 5, Part = i, Parts = parts, Bytes = payload[off..(off + len)],
		};
		got = asm.Add(fragment) ?? got;
	}
	Check(got != null && got.SequenceEqual(payload), "assembler out-of-order reassembly");

	var tooMany = new Packets.Fragment { Index = 1, Part = 0, Parts = 100, Bytes = new byte[10] };
	Check(Throws(() => asm.Add(tooMany)), "assembler rejects oversized fragment count");
}

// ---------------------------------------------------------------- store merge: brighter wins
var store = new AtlasStore(8400, 2400);
Check(store.SectionCount == 42 * 16, $"large world has {store.SectionCount} sections");
store.AcceptPalette(new[] { "", "T:Terraria/Dirt:0", "T:Mod/A:0", "W:Terraria/Stone:0" }, 111);

var a = Tiles((0, 100, 1), (1, 200, 2));
var b = Tiles((0, 150, 3), (1, 50, 1), (2, 9, 0));
int improvedA = store.Merge(7, a), improvedB = store.Merge(7, b);
var s7 = store.Sections[7].Data;
Check(improvedA == 2 && improvedB == 1
	&& s7.Light[0] == 150 && s7.Type[0] == 3
	&& s7.Light[1] == 200 && s7.Type[1] == 2
	&& s7.Light[2] == 0,
	"merge keeps brighter tile, ignores type 0");
Check(store.Rev == 2 && store.Sections[7].Rev == 2, "revision bumps only on improvement");
Check(store.Merge(7, b) == 0 && store.Rev == 2, "re-merging same data changes nothing");

// ---------------------------------------------------------------- what to send back (AtlasStore.ShouldSend)
{
	var st = new AtlasStore(4200, 1200);
	MergeSpan Upload(int index, SectionData d)
	{
		st.Merge(index, d, out long before, out long after);
		return new MergeSpan(before, after);
	}

	// Client A (knew nothing, knownRev 0) is the first to record section 1: nothing to send back.
	var fresh = Upload(1, Tiles((5, 80, 1)));
	Check(!AtlasStore.ShouldSend(st.Sections[1].Rev, 0, fresh), "own fresh section is not echoed back");

	// Section 2 was recorded by B; A (knownRev 0) then improves it: A has not seen B's data, so send it.
	Upload(2, Tiles((5, 80, 1)));
	var onTopOfB = Upload(2, Tiles((6, 90, 1)));
	Check(AtlasStore.ShouldSend(st.Sections[2].Rev, 0, onTopOfB), "section with others' unseen data is sent");

	// A already received section 2 (knownRev = current store rev), then improves it again: nothing new for A.
	long known = st.Rev;
	var ownChange = Upload(2, Tiles((7, 100, 1)));
	Check(!AtlasStore.ShouldSend(st.Sections[2].Rev, known, ownChange), "own improvement of a known section not sent");

	// Uploaded without improving anything: nothing to send.
	var noChange = Upload(2, Tiles((7, 50, 1)));
	Check(noChange.RevBefore == noChange.RevAfter && !AtlasStore.ShouldSend(st.Sections[2].Rev, st.Rev, noChange),
		"upload that improved nothing is not sent back");

	// Someone else merged into the section after A's merge in the same sync: send it.
	known = st.Rev;
	var mine = Upload(3, Tiles((5, 80, 1)));
	Upload(3, Tiles((6, 90, 1))); // another player's sync
	Check(AtlasStore.ShouldSend(st.Sections[3].Rev, known, mine), "section changed by another sync meanwhile is sent");

	// Not uploaded by A: send only if newer than what A knows.
	Check(AtlasStore.ShouldSend(st.Sections[3].Rev, known, null), "newer section from others is sent");
	Check(!AtlasStore.ShouldSend(st.Sections[1].Rev, st.Rev, null), "section the client already has is not sent");
}

// ---------------------------------------------------------------- persistence
string path = Path.Combine(Path.GetTempPath(), "atlastest.atlas");
store.Save(path);
var loaded = AtlasStore.Load(path, 8400, 2400);
Check(loaded.AtlasId == store.AtlasId && loaded.Rev == store.Rev
	&& Same(loaded.Sections[7].Data, s7) && loaded.Sections[8].Data == null,
	"save/load roundtrip");
Check(Throws(() => AtlasStore.Load(path, 6400, 1800)), "load rejects different world size");
Check(!loaded.PaletteVerified && loaded.TryVerifyPalette(111) && loaded.PaletteVerified,
	"loaded palette verified by matching hash");

// Palette change: Mod/A removed, Stone moved. Mod/A's tiles are kept under a key after the new palette.
var remapped = AtlasStore.Load(path, 8400, 2400);
string[] withoutA = { "", "W:Terraria/Stone:0", "T:Terraria/Dirt:0" };
Check(remapped.AcceptPalette(withoutA, 222), "palette change accepted");
var r = remapped.Sections[7].Data;
Check(r.Type[0] == 1 && r.Light[0] == 150 && r.Light[1] == 200 && r.Type[1] == 3
	&& remapped.PaletteKeys.Length == 4 && remapped.PaletteKeys[3] == "T:Mod/A:0"
	&& remapped.PaletteKeys.Take(3).SequenceEqual(withoutA),
	"remap moves known types, keeps removed mod content after the clients' palette");
Check(remapped.TryVerifyPalette(222) && !remapped.TryVerifyPalette(111), "kept entries do not change the hash clients match");
Check(remapped.AcceptPalette(withoutA, 222) && remapped.PaletteKeys.Length == 4, "same palette again keeps the kept entries");
string keptPath = Path.Combine(Path.GetTempPath(), "atlastest-kept.atlas");
remapped.Save(keptPath);
var keptBack = AtlasStore.Load(keptPath, 8400, 2400);
Check(keptBack.PaletteKeys.Length == 4 && keptBack.TryVerifyPalette(222), "kept entries survive save/load");
File.Delete(keptPath);
// Mod/A comes back at another index: its tiles return.
keptBack.AcceptPalette(new[] { "", "T:Mod/A:0", "T:Terraria/Dirt:0", "W:Terraria/Stone:0" }, 333);
var back7 = keptBack.Sections[7].Data;
Check(back7.Type[1] == 1 && back7.Light[1] == 200 && back7.Type[0] == 3 && keptBack.PaletteKeys.Length == 4,
	"removed mod content returns when the mod does");
// A palette sharing no key with the stored tiles keeps them all, nothing is lost.
var foreign = AtlasStore.Load(path, 8400, 2400);
foreign.AcceptPalette(new[] { "", "T:Junk/X:0" }, 444);
foreign.AcceptPalette(new[] { "", "T:Terraria/Dirt:0", "T:Mod/A:0", "W:Terraria/Stone:0" }, 111);
Check(Same(foreign.Sections[7].Data, s7), "a foreign palette loses no tiles");
// Kept entries that no longer fit in a palette: refused, nothing changes.
var crowded = AtlasStore.Load(path, 8400, 2400);
var huge = Enumerable.Range(0, Palette.MaxEntries).Select(i => i == 0 ? "" : "T:Big/T" + i + ":0").ToArray();
Check(!crowded.AcceptPalette(huge, 555) && crowded.TryVerifyPalette(111) && Same(crowded.Sections[7].Data, s7),
	"palette refused when kept content would not fit");
File.Delete(path);

// ---------------------------------------------------------------- record of revisions handed out
{
	string atlasFile = Path.Combine(Path.GetTempPath(), "atlastest-issued.atlas");
	string issued = atlasFile + ".synced";
	File.Delete(issued);
	var st = new AtlasStore(4200, 1200) { IssuedPath = issued };
	st.AcceptPalette(new[] { "", "T:Terraria/Dirt:0" }, 5);
	st.Merge(1, Tiles((5, 80, 1)));
	st.Save(atlasFile);
	Check(st.MarkIssued(st.Rev, out _) && File.Exists(issued), "issued record written");

	var clean = AtlasStore.Load(atlasFile, 4200, 1200);
	Check(clean.CheckIssued(issued) == null && clean.AtlasId == st.AtlasId, "atlas saved after its syncs keeps its id");

	// A sync after the last save, then a crash: the file is older than what the player was told.
	st.Merge(2, Tiles((5, 80, 1)));
	st.MarkIssued(st.Rev, out _);
	var crashed = AtlasStore.Load(atlasFile, 4200, 1200);
	Check(crashed.CheckIssued(issued) != null && crashed.AtlasId != st.AtlasId && crashed.Sections[1].Data != null,
		"atlas older than the issued record takes a new id and keeps its data");

	// Crash again before the new id is saved: the record names an id the file does not have.
	crashed.Merge(3, Tiles((5, 80, 1)));
	Check(crashed.MarkIssued(crashed.Rev, out _), "issued record follows the new id");
	var again = AtlasStore.Load(atlasFile, 4200, 1200);
	Check(again.CheckIssued(issued) != null && again.AtlasId != st.AtlasId && again.AtlasId != crashed.AtlasId,
		"record of another id takes a new id again");

	File.WriteAllBytes(issued, new byte[] { 1, 2, 3 });
	var unreadable = AtlasStore.Load(atlasFile, 4200, 1200);
	Check(unreadable.CheckIssued(issued) != null && unreadable.AtlasId != st.AtlasId, "damaged issued record takes a new id");
	File.Delete(issued);
	var noRecord = AtlasStore.Load(atlasFile, 4200, 1200);
	Check(noRecord.CheckIssued(issued) == null && noRecord.AtlasId == st.AtlasId, "no record keeps the id");
	File.Delete(atlasFile);
}

// ---------------------------------------------------------------- encoded cache
{
	var st = new AtlasStore(4200, 1200);
	st.Merge(4, Random(200, 150, 0.3));
	st.Merge(5, Random(200, 150, 0.3));
	byte[] first = st.EnsureEncoded(4, out bool firstCached);
	byte[] second = st.EnsureEncoded(4, out bool secondCached);
	Check(!firstCached && secondCached && ReferenceEquals(first, second),
		"EnsureEncoded encodes once, then hits the cache");
	Check(st.EnsureEncoded(6, out _) == null, "EnsureEncoded returns null for an unknown section");
	st.Merge(4, Tiles((1, 255, 7)));
	Check(st.Sections[4].Encoded == null, "an improvement invalidates the cached bytes");

	string cachePath = Path.Combine(Path.GetTempPath(), "atlastest-cache.atlas");
	st.Save(cachePath);
	Check(st.Sections[4].Encoded != null && st.Sections[5].Encoded != null, "save fills the cache for stale sections");
	var back = AtlasStore.Load(cachePath, 4200, 1200);
	Check(Same(back.Sections[4].Data, st.Sections[4].Data) && Same(back.Sections[5].Data, st.Sections[5].Data),
		"save with stale sections round-trips");
	File.Delete(cachePath);
}

// ---------------------------------------------------------------- damaged atlas files keep what is readable
{
	var st = new AtlasStore(4200, 1200);
	st.AcceptPalette(new[] { "", "T:Terraria/Dirt:0" }, 5);
	st.Merge(2, Random(200, 150, 0.4));
	st.Merge(9, Random(200, 150, 0.4));
	string damaged = Path.Combine(Path.GetTempPath(), "atlastest-damaged.atlas");
	st.Save(damaged);
	byte[] file = File.ReadAllBytes(damaged);

	// Flip bytes inside the last section's compressed data (the end of the file).
	byte[] corrupt = (byte[])file.Clone();
	for (int k = 1; k <= 40; k++)
		corrupt[^k] ^= 0x5A;
	File.WriteAllBytes(damaged, corrupt);
	var c = AtlasStore.Load(damaged, 4200, 1200);
	Check(c.Sections[2].Data != null && c.Sections[9].Data == null, "corrupt section skipped, others kept");

	// Cut the file in the middle of the last section.
	File.WriteAllBytes(damaged, file[..(file.Length - 200)]);
	var t = AtlasStore.Load(damaged, 4200, 1200);
	Check(t.Sections[2].Data != null && t.Sections[9].Data == null, "truncated file keeps sections before the cut");

	// A broken header is still rejected (the caller then starts a new atlas).
	// Any cut in the header must read as a damaged file, never as another error the server takes for a read
	// failure (which turns shared maps off instead of starting a new atlas).
	bool allDamaged = true;
	for (int cut = 0; cut < 60; cut++) {
		File.WriteAllBytes(damaged, file[..cut]);
		try {
			AtlasStore.Load(damaged, 4200, 1200);
			allDamaged = false;
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
		catch (Exception) {
			allDamaged = false;
		}
	}
	Check(allDamaged, "broken header rejected as damaged");
	File.Delete(damaged);
}

// ---------------------------------------------------------------- section hash (stored in player files)
{
	// Type 1 is a normal tile; dim tiles (light <= 18) are not saved by the game, so they must not count.
	var rnd = new Random(7);
	var tiles = new Terraria.Map.MapTile[200 * 150];
	for (int i = 0; i < tiles.Length; i++)
		if (rnd.NextDouble() < 0.5)
			tiles[i] = Terraria.Map.MapTile.Create(1, (byte)rnd.Next(1, 256), (byte)rnd.Next(0, 31));

	// The formula used before the scan moved to the worker; saved baselines depend on it.
	ulong expected = 14695981039346656037UL;
	bool any = false;
	for (int i = 0; i < tiles.Length; i++) {
		var t = tiles[i];
		if (t.Light <= 18)
			continue;
		any = true;
		ulong v = ((ulong)(uint)i << 32) | ((ulong)t.Type << 16) | ((ulong)t.Light << 8) | t.Color;
		expected = (expected ^ v) * 1099511628211UL;
		expected ^= expected >> 29;
	}
	expected = any ? expected | 1 : 0;
	Check(SectionData.Hash(tiles, 0, 200, 150) == expected, "section hash unchanged from the saved-baseline formula");
	Check(SectionData.Hash(new Terraria.Map.MapTile[200 * 150], 0, 200, 150) == 0, "empty section hashes to 0");

	var d = SectionData.FromTiles(tiles, 0, 200, 150);
	int kept = Enumerable.Range(0, tiles.Length).Count(i => tiles[i].Light > 18);
	Check(d.Light.Count(l => l != 0) == kept && d.Light.All(l => l == 0 || l > 18),
		"snapshot keeps exactly the tiles the map file keeps");
}

// ---------------------------------------------------------------- single-pass apply
{
	var rnd = new Random(11);
	var local = new Terraria.Map.MapTile[200 * 150];
	for (int i = 0; i < local.Length; i++)
		if (rnd.NextDouble() < 0.4)
			local[i] = Terraria.Map.MapTile.Create(1, (byte)rnd.Next(1, 256), (byte)rnd.Next(0, 31));
	var shared = Random(200, 150, 0.6);
	const int percent = 70;
	const int lookupCount = 4000;

	// Old behavior: write brighter scaled tiles, then hash the result in a second pass.
	var reference = (Terraria.Map.MapTile[])local.Clone();
	int refChanged = 0;
	for (int i = 0; i < reference.Length; i++) {
		ushort type = shared.Type[i];
		if (type == 0 || type >= lookupCount)
			continue;
		byte light = MapRules.SharedLight(shared.Light[i], percent);
		if (light <= 18 || light <= (reference[i].Light <= 18 ? 0 : reference[i].Light))
			continue;
		reference[i] = Terraria.Map.MapTile.Create(type, light, (byte)(shared.Color[i] & 0x1F));
		refChanged++;
	}
	ulong refHash = SectionData.Hash(reference, 0, 200, 150);
	ulong localHash = SectionData.Hash(local, 0, 200, 150);

	var grid = new ArrayGrid(local, 150);
	var result = new SectionData(200, 150);
	int changed = MapMerge.Apply(grid, shared, 0, 0, percent, lookupCount, null, null, result, out ulong hash,
		out ulong hashBefore);
	Check(hashBefore == localHash && hashBefore != hash,
		"apply also hashes the map as it was before the write (a scan of it hashes the same)");
	Check(SectionHash.Unsynced != 0 && (SectionHash.Unsynced & 1) == 0, "the unsynced baseline is never a section hash");
	bool sameTiles = Enumerable.Range(0, local.Length).All(i =>
		local[i].Type == reference[i].Type && local[i].Light == reference[i].Light
		&& local[i].Color == reference[i].Color);
	Check(changed == refChanged && sameTiles, $"single-pass apply writes the same tiles ({changed} changed)");
	Check(hash == refHash, "single-pass apply hash equals a separate re-hash");
	bool referenceOk = Enumerable.Range(0, local.Length).All(i => {
		bool fromAtlas = shared.Type[i] != 0 && shared.Type[i] < lookupCount && shared.Light[i] > 18
			&& result.Light[i] != 0;
		ushort type = fromAtlas ? shared.Type[i] : (result.Light[i] == 0 ? (ushort)0 : local[i].Type);
		return result.Light[i] == (local[i].Light > 18 ? local[i].Light : 0) && result.Type[i] == type;
	});
	Check(referenceOk, "apply reference has the map's light and the atlas's content where the atlas has a tile");
}

// ---------------------------------------------------------------- shared brightness
Check(MapRules.SharedLight(255, 70) == 178 && MapRules.SharedLight(238, 70) == 166
	&& MapRules.SharedLight(100, 70) == 70, "shared light is scaled, not capped");
Check(MapRules.SharedLight(20, 70) == 19 && MapRules.SharedLight(19, 10) == 19,
	"a dim shared tile stays explored after scaling");
Check(MapRules.SharedLight(0, 70) == 0 && MapRules.SharedLight(18, 70) == 18 && MapRules.SharedLight(200, 100) == 200,
	"unexplored light is left alone; 100 % keeps the atlas's light");

// ---------------------------------------------------------------- map save rules for types and paint
// Layout like the game's: sky 1000..1255, cave background 1256..1767, underworld 1768; surface at row 300.
MapRules.SetLayout(1000, 1256, 1768, 300.0);
{
	Check(MapRules.PersistedType(1000 + 254, 299) == 1255, "sky type is recomputed like the map loader does");
	Check(MapRules.PersistedType(1768, 500) == 1768 && MapRules.PersistedType(1100, 500) == 1768,
		"background below the surface reloads as underworld");
	Check(MapRules.PersistedType(1300, 500) == 1300 && MapRules.PersistedType(42, 10) == 42,
		"cave background and normal tiles keep their type");
	Check(MapRules.PersistedColor(0x25) == 0x05, "only 5 bits of paint are kept");
	Check(MapRules.SameContent(1010, 0, 1700, 0) && !MapRules.SameContent(1010, 0, 42, 0)
		&& !MapRules.SameContent(42, 1, 42, 2), "background types count as the same content, paint does not");

	// A section with sky as the game draws it vs. as it comes back after a relog: same hash, same snapshot.
	var drawn = new Terraria.Map.MapTile[200 * 150];
	var reloaded = new Terraria.Map.MapTile[200 * 150];
	for (int x = 0; x < 200; x++) {
		for (int y = 0; y < 150; y++) {
			int row = 150 + y;
			ushort game = (ushort)(1000 + (byte)(255.0 * (row / 300.0)));
			ushort loader = (ushort)(1000 + (ushort)(256 * (row / 300.0)));
			drawn[x * 150 + y] = Terraria.Map.MapTile.Create(game, 255, 0);
			reloaded[x * 150 + y] = Terraria.Map.MapTile.Create(loader, 255, 0);
		}
	}
	bool differs = Enumerable.Range(0, drawn.Length).Any(i => drawn[i].Type != reloaded[i].Type);
	Check(differs && SectionData.Hash(drawn, 150, 200, 150) == SectionData.Hash(reloaded, 150, 200, 150)
		&& Same(SectionData.FromTiles(drawn, 150, 200, 150), SectionData.FromTiles(reloaded, 150, 200, 150)),
		"sky that reloads with other types hashes and snapshots the same");
}

// ---------------------------------------------------------------- section payload
{
	byte[] section = SectionCodec.Encode(Tiles((3, 100, 7)));
	var changes = new[] { new TileChange(3, 1234), new TileChange(29999, 99) };
	byte[] packed = SectionPayload.Pack(section, changes);
	byte[] back = SectionPayload.Unpack(packed, 30000, out var got);
	Check(back.SequenceEqual(section) && got.SequenceEqual(changes), "payload roundtrip with changes");
	Check(Throws(() => SectionPayload.Unpack(packed, 20000, out _)), "payload rejects a change outside the section");
	Check(Throws(() => SectionPayload.Unpack(packed[..^3], 30000, out _)), "payload rejects truncated data");
	SectionPayload.Unpack(SectionPayload.Pack(section, null), 30000, out var none);
	Check(none.Count == 0, "payload without changes");
}

// ---------------------------------------------------------------- server merge: latest observation wins
{
	var st = new AtlasStore(4200, 1200);
	st.Merge(0, Tiles((5, 255, 10), (6, 120, 10), (7, 100, 10)));
	long rev0 = st.Rev;

	int took = st.Merge(0, Tiles((5, 60, 20)), new[] { new TileChange(5, 1000) }, 5000, out _, out _);
	var d = st.Sections[0].Data;
	Check(took == 1 && d.Type[5] == 20 && d.Light[5] == 255 && st.Rev == rev0 + 1,
		"newer claim replaces a brighter old tile, keeping the brighter light");
	Check(st.Sections[0].Changes[5] == new ChangeRecord(1000, st.Rev), "change record keeps time and revision");

	Check(st.Merge(0, Tiles((5, 200, 30)), new[] { new TileChange(5, 900) }, 5000, out _, out _) == 0
		&& d.Type[5] == 20, "older claim is ignored even when synced later");
	Check(st.Merge(0, Tiles((5, 255, 30))) == 0 && d.Type[5] == 20,
		"unclaimed different tile cannot replace a changed one");

	st.Merge(0, Tiles((6, 100, 11)), new[] { new TileChange(6, 1500) }, 5000, out _, out _);
	Check(st.Merge(0, Tiles((6, 200, 11))) == 1 && d.Light[6] == 200, "changed tile still takes a brighter same copy");

	long revBefore = st.Rev;
	Check(st.Merge(0, Tiles((5, 60, 20)), new[] { new TileChange(5, 2000) }, 5000, out _, out _) == 0
		&& st.Rev == revBefore && st.Sections[0].Changes[5].Time == 2000,
		"seeing the same change again updates its time, not the revision");

	st.Merge(0, Tiles((7, 50, 12)), new[] { new TileChange(7, long.MaxValue) }, 3000, out _, out _);
	Check(st.Sections[0].Changes[7].Time == 3000, "claim times from the future are clamped to the server clock");
	Check(st.Merge(0, Tiles((7, 50, 13)), new[] { new TileChange(7, 3500) }, 5000, out _, out _) == 1,
		"a clamped claim does not block later real changes");

	var since = st.ChangesSince(0, rev0 + 1).Select(c => c.Index).OrderBy(i => i).ToArray();
	Check(since.SequenceEqual(new[] { 6, 7 }), "change list holds only changes after the known revision");
	Check(st.ChangesSince(0, 0).Count == 3 && st.ChangesSince(1, 0).Count == 0, "full change list for a new client");
	byte[] withChanges = st.EnsureEncoded(0, rev0 + 1, out _, out var together);
	Check(withChanges != null && Same(SectionCodec.Decode(withChanges, 200, 150), d)
		&& together.Select(c => c.Index).OrderBy(i => i).SequenceEqual(since),
		"encoded section and its change list come together");
	st.EnsureEncoded(0, -1, out bool cachedNow, out var skipped);
	Check(cachedNow && skipped == null, "no change list asked, none taken");

	string file = Path.Combine(Path.GetTempPath(), "atlas-changes-test.atlas");
	st.Save(file);
	var loadedChanges = AtlasStore.Load(file, 4200, 1200).Sections[0].Changes;
	Check(loadedChanges.Count == 3 && loadedChanges[7] == st.Sections[0].Changes[7], "change records saved and loaded");

	var plain = new AtlasStore(4200, 1200);
	plain.Merge(2, Tiles((1, 100, 1)));
	plain.Save(file);
	File.WriteAllBytes(file, File.ReadAllBytes(file)[..^4]); // drop the (empty) change block
	var old = AtlasStore.Load(file, 4200, 1200);
	Check(old.Sections[2].Data != null && old.Sections[2].Changes == null, "file without change records still loads");
	File.Delete(file);
}

// ---------------------------------------------------------------- reference fixes for the uploader
{
	var st = new AtlasStore(4200, 1200);
	st.Merge(0, Tiles((1, 255, 10), (2, 100, 11)));
	var fixes = new System.Collections.Generic.List<RefFix>();
	// Upload: tile 1 dimmer with other content (atlas keeps its own), tile 2 same, tile 3 new.
	st.Merge(0, Tiles((1, 120, 50), (2, 150, 11), (3, 100, 12)), null, 0, out _, out _, fixes);
	Check(fixes.Count == 1 && fixes[0] == new RefFix(1, 10, 0), "uploader learns only the tiles the atlas kept");
	var back = SectionPayload.UnpackFixes(SectionPayload.PackFixes(fixes), 30000);
	Check(back.SequenceEqual(fixes), "reference fix list roundtrip");
	Check(Throws(() => SectionPayload.UnpackFixes(SectionPayload.PackFixes(fixes), 1)),
		"reference fix list rejects tiles outside the section");
}

// ---------------------------------------------------------------- client apply with changes and own changes
{
	Terraria.Map.MapTile[] Local()
	{
		var t = new Terraria.Map.MapTile[200 * 150];
		t[1] = Terraria.Map.MapTile.Create(10, 255, 0);
		t[2] = Terraria.Map.MapTile.Create(10, 255, 0);
		t[3] = Terraria.Map.MapTile.Create(10, 255, 0);
		t[4] = Terraria.Map.MapTile.Create(10, 60, 0);
		return t;
	}
	var shared = Tiles((1, 50, 20), (2, 50, 20), (3, 50, 20), (4, 200, 21));
	var changes = new System.Collections.Generic.Dictionary<int, long> { [1] = 1000, [2] = 1000, [3] = 1000 };
	var mine = new System.Collections.Generic.Dictionary<int, PendingChange> {
		[2] = new PendingChange(2000, 10, 0), [3] = new PendingChange(500, 10, 0), [4] = new PendingChange(1, 10, 0),
	};
	var local = Local();
	var result = new SectionData(200, 150);
	int changed = MapMerge.Apply(new ArrayGrid(local, 150), shared, 0, 0, 100, 4000, changes, mine, result,
		out ulong hash, out _);
	Check(local[1].Type == 20 && local[1].Light == 255, "changed tile is applied over a brighter one");
	Check(local[2].Type == 10, "own newer change is kept");
	Check(local[3].Type == 20, "own older change gives way to the newer one");
	Check(local[4].Type == 10, "own change is not overwritten by a brighter old view");
	var after = SectionData.FromTiles(local, 0, 200, 150);
	Check(changed == 2 && after.Hash() == hash, "hash describes the map after the apply");
	Check(result.Type[1] == 20 && result.Type[2] == 20 && local[2].Type == 10,
		"reference takes the atlas's content where the map kept its own, so that counts as a change later");
}

// ---------------------------------------------------------------- change watcher: diff against the reference
{
	// Section 0 of a 4200x1200 world covers x 0..199, y 0..149.
	var refData = Tiles((Grid.LocalIndex(10, 20, 4200, 1200), 100, 42),
		(Grid.LocalIndex(11, 20, 4200, 1200), 100, 1100),
		(Grid.LocalIndex(12, 20, 4200, 1200), 100, 42));
	byte[] refEnc = SectionCodec.Encode(refData);
	// Copied area x 5..24, y 15..34 (20x20), column-major.
	var area = new Terraria.Map.MapTile[20 * 20];
	void Put(int x, int y, ushort type) => area[(x - 5) * 20 + (y - 15)] = Terraria.Map.MapTile.Create(type, 120, 0);
	Put(10, 20, 43);   // block replaced
	Put(11, 20, 1200); // background drawn with another tint
	Put(12, 20, 42);   // unchanged
	Put(13, 20, 50);   // newly explored
	var watched = new System.Collections.Generic.List<(int, bool, byte[])> { (0, true, refEnc) };
	var found = ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, watched);
	Check(found.Count == 1 && found[0] == new ChangeWatcher.Candidate(10, 20, 43, 0, 42),
		"only explored tiles showing other content are changes");
	var off = new System.Collections.Generic.List<(int, bool, byte[])> { (0, false, refEnc) };
	Check(ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, off).Count == 0, "unwatched sections give nothing");

	// Seeding: unexplored reference tiles take the map's tile; the section is re-encoded.
	var seeded = new System.Collections.Generic.List<ChangeWatcher.Seeded>();
	var found2 = ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, watched, seeded);
	Check(found2.Count == 1 && seeded.Count == 1 && seeded[0].Index == 0 && seeded[0].Before == refEnc,
		"seeding still reports changes and lists the re-encoded section");
	var after = SectionCodec.Decode(seeded[0].After, 200, 150);
	int li13 = Grid.LocalIndex(13, 20, 4200, 1200);
	Check(after.Type[li13] == 50 && after.Light[li13] != 0 && after.Type[Grid.LocalIndex(10, 20, 4200, 1200)] == 42,
		"newly explored tile taken into the reference; changed tiles keep the old content");
	var again = new System.Collections.Generic.List<ChangeWatcher.Seeded>();
	var watchedAfter = new System.Collections.Generic.List<(int, bool, byte[])> { (0, true, seeded[0].After) };
	ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, watchedAfter, again);
	Check(again.Count == 0, "nothing new to seed on the next pass");

	// A section with no reference at all starts one from the map.
	var none = new System.Collections.Generic.List<(int, bool, byte[])> { (0, true, null) };
	var fresh = new System.Collections.Generic.List<ChangeWatcher.Seeded>();
	Check(ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, none, fresh).Count == 0 && fresh.Count == 1
		&& fresh[0].Before == null, "section without reference is seeded, nothing claimed");
	var sameArea = new System.Collections.Generic.List<(int, bool, byte[])> { (0, true, fresh[0].After) };
	area[(10 - 5) * 20 + (20 - 15)] = Terraria.Map.MapTile.Create(44, 120, 0);
	var later = ChangeWatcher.Diff(area, 5, 15, 20, 20, 4200, 1200, sameArea,
		new System.Collections.Generic.List<ChangeWatcher.Seeded>());
	Check(later.Count == 1 && later[0] == new ChangeWatcher.Candidate(10, 20, 44, 0, 43),
		"a change after seeding is found against the seeded tile");
}

// ---------------------------------------------------------------- change watcher: side file
{
	var atlasId = Guid.NewGuid();
	int count = Grid.Count(4200, 1200);
	var good = Tiles((1, 100, 5));
	var refs = new System.Collections.Generic.Dictionary<int, ChangeWatcher.Reference> {
		[0] = new(SectionCodec.Encode(good)), [1] = new(new byte[] { 1, 2, 3 }), // section 1 does not decode
	};
	var pend = new System.Collections.Generic.Dictionary<int,
		System.Collections.Generic.Dictionary<int, PendingChange>> {
		[0] = new() { [1] = new PendingChange(100, 9, 0) },
		[1] = new() { [2] = new PendingChange(100, 9, 0) },
	};
	byte[] file = ChangeWatcher.SideFile.Write(atlasId, 0xABCDUL, null, count, refs, pend);
	var c = ChangeWatcher.SideFile.Read(file, 4200, 1200, out string problem);
	Check(c != null && problem == null && c.Atlas == atlasId && c.Palette == 0xABCDUL && c.PaletteKeys == null,
		"side file keeps atlas and palette");
	Check(c.Valid[0] && !c.Valid[1] && c.Valid[2], "reference valid if it decodes; no reference = nothing explored");
	Check(c.Refs.ContainsKey(0) && !c.Refs.ContainsKey(1) && c.Pending.ContainsKey(0) && !c.Pending.ContainsKey(1),
		"pending changes of sections without a valid reference are dropped");

	var flipped = (byte[])file.Clone();
	flipped[40] ^= 1;
	Check(ChangeWatcher.SideFile.Read(flipped, 4200, 1200, out problem) == null && problem != null,
		"damaged side file is discarded");
	Check(ChangeWatcher.SideFile.Read(file, 6400, 1800, out _) == null,
		"side file for another world size is discarded");
	Check(ChangeWatcher.SideFile.Read(file[..10], 4200, 1200, out _) == null,
		"truncated side file is discarded");
}

// ---------------------------------------------------------------- change watcher: side file on another mod list
{
	string[] oldKeys = { "", "T:Terraria/Dirt:0", "T:Mod/A:0", "W:Terraria/Stone:0" };
	string[] newKeys = { "", "W:Terraria/Stone:0", "T:Other/B:0", "T:Terraria/Dirt:0" };
	ulong oldHash = Palette.Hash(oldKeys), newHash = Palette.Hash(newKeys);
	int count = Grid.Count(4200, 1200);
	var refs = new System.Collections.Generic.Dictionary<int, ChangeWatcher.Reference> {
		[0] = new(SectionCodec.Encode(Tiles((0, 100, 1), (1, 100, 2), (2, 100, 3)))),
	};
	var pend = new System.Collections.Generic.Dictionary<int,
		System.Collections.Generic.Dictionary<int, PendingChange>> {
		[0] = new() { [5] = new PendingChange(100, 3, 2), [6] = new PendingChange(101, 2, 0) },
		[2] = new() { [7] = new PendingChange(102, 2, 0) },
	};
	byte[] file = ChangeWatcher.SideFile.Write(Guid.NewGuid(), oldHash, Palette.Serialize(oldKeys), count, refs, pend);
	var c = ChangeWatcher.SideFile.Read(file, 4200, 1200, out string problem);
	Check(c != null && problem == null && c.PaletteKeys != null && c.PaletteKeys.Length == 4
		&& c.PaletteKeys[2] == "T:Mod/A:0", "side file keeps the palette keys");

	ChangeWatcher.SideFile.Remap(c, newKeys, newHash, 4200, 1200, out int tiles, out int changes);
	var d = SectionCodec.Decode(c.Refs[0].Encoded, 200, 150);
	Check(c.Palette == newHash && d.Type[0] == 3 && d.Type[2] == 1 && d.Light[0] == 100 && d.Light[2] == 100,
		"remap keeps reference tiles by key");
	Check(d.Light[1] == 0 && d.Type[1] == 0 && tiles == 1, "reference tiles of removed content become unexplored");
	Check(c.Pending[0].Count == 1 && c.Pending[0][5] == new PendingChange(100, 1, 2) && changes == 2
		&& !c.Pending.ContainsKey(2), "pending changes keep time and paint; those of removed content are dropped");

	byte[] wrongKeys = ChangeWatcher.SideFile.Write(Guid.NewGuid(), 0x1234UL, Palette.Serialize(oldKeys), count,
		refs, pend);
	Check(ChangeWatcher.SideFile.Read(wrongKeys, 4200, 1200, out _)?.PaletteKeys == null,
		"keys that do not match the stored hash are ignored");
}
MapRules.SetLayout(0, 0, 0, 0); // back to "unknown layout" for the remaining checks

// ---------------------------------------------------------------- codec speed (worst case: fully explored)
{
	var rnd = new Random(1);
	var full = new SectionData(200, 150);
	for (int i = 0; i < full.Light.Length; i++) {
		full.Light[i] = (byte)rnd.Next(19, 256);
		full.Type[i] = (ushort)rnd.Next(1, 3000);
		full.Color[i] = (byte)rnd.Next(0, 31);
	}
	const int rounds = 20;
	var sw = Stopwatch.StartNew();
	byte[] fullEnc = null;
	for (int k = 0; k < rounds; k++)
		fullEnc = SectionCodec.Encode(full);
	double encMs = sw.Elapsed.TotalMilliseconds / rounds;
	sw.Restart();
	SectionData back = null;
	for (int k = 0; k < rounds; k++)
		back = SectionCodec.Decode(fullEnc, 200, 150);
	double decMs = sw.Elapsed.TotalMilliseconds / rounds;
	Console.WriteLine(
		$"codec full section: {fullEnc.Length / 1024.0:F1} KB, encode {encMs:F2} ms, decode {decMs:F2} ms");
	Check(Same(back, full), "full section roundtrip");
	Check(decMs < 5, "decode under 5 ms per full section");
}

Console.WriteLine(fails == 0 ? "ALL PASSED" : $"{fails} FAILED");
return fails;

/// <summary>Column-major tile array (index x * h + y) standing in for the game map.</summary>
readonly struct ArrayGrid : ITileGrid
{
	private readonly Terraria.Map.MapTile[] tiles;
	private readonly int h;

	public ArrayGrid(Terraria.Map.MapTile[] tiles, int h)
	{
		this.tiles = tiles;
		this.h = h;
	}

	public Terraria.Map.MapTile Get(int x, int y) => tiles[x * h + y];

	public void Set(int x, int y, Terraria.Map.MapTile tile) => tiles[x * h + y] = tile;
}
