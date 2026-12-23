using System;
using System.Buffers;
using System.IO;
using System.IO.Compression;
using Terraria;
using Terraria.Map;

namespace AtlasTable.Common.Atlas;

/// <summary>The world is split into fixed 200x150 tile sections; sync and storage work per section.</summary>
public static class Grid
{
	private const int SectionWidth = 200;
	private const int SectionHeight = 150;

	public static int CountX(int tilesX) => (tilesX + SectionWidth - 1) / SectionWidth;
	public static int CountY(int tilesY) => (tilesY + SectionHeight - 1) / SectionHeight;
	public static int Count(int tilesX, int tilesY) => CountX(tilesX) * CountY(tilesY);

	/// <summary>First tile column of the next section to the right of column x.</summary>
	public static int NextSectionX(int x) => (x / SectionWidth + 1) * SectionWidth;

	/// <summary>First tile row of the next section below row y.</summary>
	public static int NextSectionY(int y) => (y / SectionHeight + 1) * SectionHeight;

	/// <summary>Index of the section containing tile (x, y).</summary>
	public static int IndexAt(int x, int y, int tilesY) => x / SectionWidth * CountY(tilesY) + y / SectionHeight;

	/// <summary>Index of a tile within its section (x * h + y, like <see cref="SectionData"/>).</summary>
	public static int LocalIndex(int x, int y, int tilesX, int tilesY)
	{
		int x0 = x / SectionWidth * SectionWidth, y0 = y / SectionHeight * SectionHeight;
		int h = Math.Min(SectionHeight, tilesY - y0);
		return (x - x0) * h + (y - y0);
	}

	public static void Bounds(int index, int tilesX, int tilesY, out int x0, out int y0, out int w, out int h)
	{
		int cy = CountY(tilesY);
		int sx = index / cy, sy = index % cy;
		x0 = sx * SectionWidth;
		y0 = sy * SectionHeight;
		w = Math.Min(SectionWidth, tilesX - x0);
		h = Math.Min(SectionHeight, tilesY - y0);
	}
}

/// <summary>Raw tile data of one section, stored as separate planes. Index = x * H + y.</summary>
public sealed class SectionData
{
	public readonly int W, H;
	public readonly ushort[] Type;
	public readonly byte[] Light;
	public readonly byte[] Color;

	public SectionData(int w, int h)
	{
		W = w;
		H = h;
		Type = new ushort[w * h];
		Light = new byte[w * h];
		Color = new byte[w * h];
	}

	public SectionData Clone()
	{
		var c = new SectionData(W, H);
		Array.Copy(Type, c.Type, Type.Length);
		Array.Copy(Light, c.Light, Light.Length);
		Array.Copy(Color, c.Color, Color.Length);
		return c;
	}

	public bool IsEmpty()
	{
		foreach (byte l in Light)
			if (l != 0)
				return false;
		return true;
	}

	/// <summary>
	/// Copies a client map section's raw tiles into a pooled buffer (index x * h + y). Main thread only;
	/// the copy can then be analyzed on the worker. Give it back with <see cref="ReturnCopy"/>.
	/// </summary>
	public static MapTile[] CopyMap(int x0, int y0, int w, int h)
	{
		var tiles = ArrayPool<MapTile>.Shared.Rent(w * h);
		for (int x = 0; x < w; x++)
			for (int y = 0; y < h; y++)
				tiles[x * h + y] = Main.Map[x0 + x, y0 + y];
		return tiles;
	}

	public static void ReturnCopy(MapTile[] tiles) => ArrayPool<MapTile>.Shared.Return(tiles);

	/// <summary>
	/// Builds section data from a <see cref="CopyMap"/> copy of a section starting at row y0, keeping only what
	/// the map file keeps (<see cref="MapRules.Persist"/>).
	/// </summary>
	public static SectionData FromTiles(MapTile[] tiles, int y0, int w, int h)
	{
		var d = new SectionData(w, h);
		for (int i = 0; i < w * h; i++) {
			MapRules.Persist(tiles[i], y0 + i % h, out d.Type[i], out d.Light[i], out d.Color[i]);
		}
		return d;
	}

	/// <summary>Hash of a <see cref="CopyMap"/> copy starting at row y0; see <see cref="SectionHash"/>.</summary>
	public static ulong Hash(MapTile[] tiles, int y0, int w, int h)
	{
		var hash = SectionHash.Create();
		for (int i = 0; i < w * h; i++) {
			MapRules.Persist(tiles[i], y0 + i % h, out ushort type, out byte light, out byte color);
			hash.Add(i, type, light, color);
		}
		return hash.Value;
	}

	/// <summary>Hash of data already in saved form (from <see cref="FromTiles"/> or a merge result).</summary>
	public ulong Hash()
	{
		var hash = SectionHash.Create();
		for (int i = 0; i < Light.Length; i++)
			hash.Add(i, Type[i], Light[i], Color[i]);
		return hash.Value;
	}
}

/// <summary>
/// Hash of a client map section as it will be saved (see <see cref="MapRules"/>), built tile by tile.
/// Every place that hashes a section goes through this, so their results always match.
/// <para>
/// Hashes one 64-bit word per explored tile (position, type, light, paint) with <see cref="Fnv1a64.AddWord"/>.
/// 0 means "nothing explored". Stored in the player file: changing what is hashed invalidates saved
/// baselines and causes one full re-upload.
/// </para>
/// </summary>
public struct SectionHash
{
	private Fnv1a64 hash;
	private bool any;

	public static SectionHash Create() => new() { hash = Fnv1a64.Create() };

	/// <summary>
	/// A baseline value no section ever hashes to (those are 0 or odd): the section holds something not uploaded
	/// yet, so the next sync uploads it whatever it looks like then.
	/// </summary>
	public const ulong Unsynced = 2;

	/// <param name="light">Light as it will be saved (<see cref="MapRules.Persisted"/>); 0 = unexplored.</param>
	public void Add(int index, ushort type, byte light, byte color)
	{
		if (light == 0)
			return;
		any = true;
		hash.AddWord(((ulong)(uint)index << 32) | ((ulong)type << 16) | ((ulong)light << 8) | color);
	}

	public ulong Value => any ? (hash.Value | 1) : 0; // low bit forced on so an explored section never hashes to 0
}

/// <summary>
/// Wire/disk format for one section (all inside one Deflate stream):
/// byte version, ushort w, ushort h, byte[w*h] light,
/// then for every tile with light &gt; 0, in index order: ushort type; then for those same tiles: byte color.
/// </summary>
public static class SectionCodec
{
	private const byte Version = 1;

	// Layout (inside one deflate stream, unchanged from v1):
	//   byte version, ushort w, ushort h, byte light[w*h], ushort type[lit], byte color[lit]
	// "lit" = tiles with light != 0, in index order. Built and parsed as flat arrays:
	// per-value calls into DeflateStream were ~25 ms per section.
	public static byte[] Encode(SectionData d)
	{
		int n = d.Light.Length, lit = 0;
		for (int i = 0; i < n; i++)
			if (d.Light[i] != 0)
				lit++;
		var raw = new byte[5 + n + lit * 3];
		raw[0] = Version;
		raw[1] = (byte)d.W; raw[2] = (byte)(d.W >> 8);
		raw[3] = (byte)d.H; raw[4] = (byte)(d.H >> 8);
		Buffer.BlockCopy(d.Light, 0, raw, 5, n);
		int t = 5 + n, c = t + lit * 2;
		for (int i = 0; i < n; i++) {
			if (d.Light[i] == 0)
				continue;
			ushort type = d.Type[i];
			raw[t++] = (byte)type;
			raw[t++] = (byte)(type >> 8);
			raw[c++] = d.Color[i];
		}
		using var ms = new MemoryStream();
		using (var z = new DeflateStream(ms, CompressionLevel.Optimal, leaveOpen: true))
			z.Write(raw, 0, raw.Length);
		return ms.ToArray();
	}

	/// <summary>
	/// Decodes and validates a section. Reads only as many bytes as the expected size allows,
	/// so oversized or malicious payloads cannot inflate without bound.
	/// </summary>
	public static SectionData Decode(byte[] data, int expectW, int expectH)
	{
		using var z = new DeflateStream(new MemoryStream(data), CompressionMode.Decompress);
		var header = new byte[5];
		ReadExactly(z, header, 5);
		if (header[0] != Version)
			throw new InvalidDataException("Unknown section format");
		int w = header[1] | header[2] << 8, h = header[3] | header[4] << 8;
		if (w != expectW || h != expectH)
			throw new InvalidDataException($"Section size {w}x{h}, expected {expectW}x{expectH}");
		var d = new SectionData(w, h);
		int n = d.Light.Length;
		ReadExactly(z, d.Light, n);
		int lit = 0;
		for (int i = 0; i < n; i++)
			if (d.Light[i] != 0)
				lit++;
		var rest = new byte[lit * 3];
		ReadExactly(z, rest, rest.Length);
		if (z.ReadByte() != -1)
			throw new InvalidDataException("Trailing data in section");
		int t = 0, c = lit * 2;
		for (int i = 0; i < n; i++) {
			if (d.Light[i] == 0)
				continue;
			d.Type[i] = (ushort)(rest[t] | rest[t + 1] << 8);
			t += 2;
			d.Color[i] = (byte)(rest[c++] & 0x7F);
		}
		return d;
	}

	private static void ReadExactly(Stream s, byte[] buffer, int count)
	{
		int read = 0;
		while (read < count) {
			int k = s.Read(buffer, read, count - read);
			if (k <= 0)
				throw new EndOfStreamException();
			read += k;
		}
	}
}
