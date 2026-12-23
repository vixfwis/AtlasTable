using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;

namespace AtlasTable.Common.Atlas;

/// <summary>
/// Map tile "types" are indices into the map color table, which depends on the loaded mods.
/// A palette gives each index a stable name, e.g. "T:Terraria/Dirt:0", "W:CalamityMod/AbyssGravelWall:0",
/// or "V:1234" for vanilla-only entries (liquids, sky, rock gradients). The server stores the palette
/// with the atlas and remaps saved data when the mod list changes.
/// The dedicated server never builds the color table, so palettes are always built by a client.
/// </summary>
public static class Palette
{
	private static string[] cached;
	private static ulong cachedHash;

	/// <summary>Client only: the palette of the current mod set.</summary>
	public static string[] Current
	{
		get {
			if (cached == null) {
				cached = Build();
				cachedHash = Hash(cached);
			}
			return cached;
		}
	}

	public static ulong CurrentHash
	{
		get {
			_ = Current;
			return cachedHash;
		}
	}

	private static byte[] cachedBytes;

	/// <summary>Client only: <see cref="Current"/> as <see cref="Serialize"/> writes it, built once.</summary>
	public static byte[] CurrentSerialized => cachedBytes ??= Serialize(Current);

	public static void Unload()
	{
		cached = null;
		cachedHash = 0;
		cachedBytes = null;
	}

	private static string[] Build()
	{
		int n = MapHelper.LookupCount();
		var keys = new string[n];
		for (int i = 0; i < n; i++)
			keys[i] = "V:" + i;
		keys[0] = "";

		// Modded entries are packed after vanilla ones; their option count is the gap to the next entry.
		int modStart = GetModPosition(n);
		var moddedBases = new List<int> { n };
		for (int t = TileID.Count; t < MapHelper.tileLookup.Length; t++)
			if (MapHelper.tileLookup[t] >= modStart)
				moddedBases.Add(MapHelper.tileLookup[t]);
		for (int w = WallID.Count; w < MapHelper.wallLookup.Length; w++)
			if (MapHelper.wallLookup[w] >= modStart)
				moddedBases.Add(MapHelper.wallLookup[w]);
		moddedBases.Sort();
		// Options of a modded entry: the gap to the next entry. A base missing from the list (the modPosition field
		// read by reflection gone or wrong) still finds the next entry instead of indexing out of range.
		int ModdedOptions(int b)
		{
			int k = moddedBases.BinarySearch(b);
			int next = k >= 0 ? k + 1 : ~k;
			return next < moddedBases.Count ? moddedBases[next] - b : 0;
		}

		for (int t = 0; t < MapHelper.tileLookup.Length; t++) {
			int b = MapHelper.tileLookup[t];
			if (b == 0)
				continue;
			bool vanilla = t < TileID.Count;
			int options = vanilla ? MapHelper.tileOptionCounts[t] : ModdedOptions(b);
			string name = vanilla ? "Terraria/" + TileID.Search.GetName(t) : TileLoader.GetTile(t)?.FullName;
			if (name == null)
				continue;
			for (int o = 0; o < options && b + o < n; o++)
				keys[b + o] = $"T:{name}:{o}";
		}
		for (int w = 0; w < MapHelper.wallLookup.Length; w++) {
			int b = MapHelper.wallLookup[w];
			if (b == 0)
				continue;
			bool vanilla = w < WallID.Count;
			int options = vanilla ? MapHelper.wallOptionCounts[w] : ModdedOptions(b);
			string name = vanilla ? "Terraria/" + WallID.Search.GetName(w) : WallLoader.GetWall(w)?.FullName;
			if (name == null)
				continue;
			for (int o = 0; o < options && b + o < n; o++)
				keys[b + o] = $"W:{name}:{o}";
		}
		return keys;
	}

	private static int GetModPosition(int fallback)
	{
		var field = typeof(MapHelper).GetField("modPosition", BindingFlags.NonPublic | BindingFlags.Static);
		if (field?.GetValue(null) is ushort pos && pos > 0)
			return pos;
		return fallback;
	}

	/// <summary>
	/// Identifies a palette: FNV-1a over every key's characters, with 0xFF after each key as a separator.
	/// Stored in .atlas files.
	/// </summary>
	public static ulong Hash(string[] keys)
	{
		var h = Fnv1a64.Create();
		foreach (string k in keys) {
			foreach (char c in k)
				h.Add(c);
			h.Add(0xFF);
		}
		return h.Value;
	}

	public static byte[] Serialize(string[] keys)
	{
		using var ms = new MemoryStream();
		using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
		using (var bw = new BinaryWriter(z)) {
			bw.Write(keys.Length);
			foreach (string k in keys)
				bw.Write(k);
		}
		return ms.ToArray();
	}

	public const int MaxEntries = 1 << 16; // map types are ushort

	public static string[] Deserialize(byte[] data)
	{
		using var br = new BinaryReader(new DeflateStream(new MemoryStream(data), CompressionMode.Decompress));
		int n = br.ReadInt32();
		if (n < 1 || n > MaxEntries)
			throw new InvalidDataException("Bad palette size " + n);
		var keys = new string[n];
		for (int i = 0; i < n; i++) {
			keys[i] = br.ReadString();
			if (keys[i].Length > 256)
				throw new InvalidDataException("Palette key too long");
		}
		return keys;
	}

	/// <summary>
	/// Translates a section's types with a <see cref="BuildRemap"/> table. Tiles whose content is gone become
	/// unexplored. Returns how many were dropped.
	/// </summary>
	public static int RemapSection(SectionData d, ushort[] map)
	{
		int dropped = 0;
		for (int i = 0; i < d.Light.Length; i++) {
			if (d.Light[i] == 0)
				continue;
			ushort t = d.Type[i] < map.Length ? map[d.Type[i]] : (ushort)0;
			if (t == 0) {
				d.Light[i] = 0;
				d.Color[i] = 0;
				dropped++;
			}
			d.Type[i] = t;
		}
		return dropped;
	}

	/// <summary>
	/// <paramref name="newKeys"/> followed by every key of <paramref name="oldKeys"/> that stored data still uses
	/// (<paramref name="used"/>, by old index) and <paramref name="newKeys"/> lacks, so a remap drops nothing.
	/// Null if the result would have more than <see cref="MaxEntries"/> entries.
	/// </summary>
	public static string[] Extend(string[] newKeys, string[] oldKeys, bool[] used)
	{
		var present = new HashSet<string>(newKeys);
		var keys = new List<string>(newKeys);
		for (int i = 1; i < oldKeys.Length && i < used.Length; i++) {
			string k = oldKeys[i];
			if (used[i] && !string.IsNullOrEmpty(k) && present.Add(k))
				keys.Add(k);
		}
		return keys.Count <= MaxEntries ? keys.ToArray() : null;
	}

	/// <summary>Builds old-index → new-index translation; unknown entries map to 0 (dropped).</summary>
	public static ushort[] BuildRemap(string[] oldKeys, string[] newKeys)
	{
		var lookup = new Dictionary<string, int>(newKeys.Length);
		for (int i = 1; i < newKeys.Length; i++)
			if (!string.IsNullOrEmpty(newKeys[i]))
				lookup.TryAdd(newKeys[i], i);
		var map = new ushort[Math.Max(oldKeys.Length, 1)];
		for (int i = 1; i < oldKeys.Length; i++)
			map[i] = lookup.TryGetValue(oldKeys[i] ?? "", out int ni) ? (ushort)ni : (ushort)0;
		return map;
	}
}
