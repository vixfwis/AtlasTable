using System;
using System.Collections.Generic;
using System.IO;

namespace AtlasTable.Common.Atlas;

/// <summary>A tile (index within its section) seen changed at <see cref="Time"/> (server clock, ms).</summary>
public readonly record struct TileChange(int Index, long Time);

/// <summary>
/// A change the local player saw and has not synced yet: the tile at this spot now shows Type and Color
/// (saved form), first seen at Time (server clock, ms).
/// </summary>
public readonly record struct PendingChange(long Time, ushort Type, byte Color);

/// <summary>
/// A tile (index within its section) where the atlas holds other content than the uploader sent: Type and Color
/// are the atlas's. The uploader puts these into its change-watch reference.
/// </summary>
public readonly record struct RefFix(int Index, ushort Type, byte Color);

/// <summary>
/// What a section upload or download carries: the encoded section (<see cref="SectionCodec"/>), then the tiles
/// that changed with their observation times.
/// Layout: int encodedLength, byte[] encoded, int count, count x (ushort index, long time).
/// </summary>
public static class SectionPayload
{
	public static byte[] Pack(byte[] encoded, IReadOnlyList<TileChange> changes)
	{
		int count = changes?.Count ?? 0;
		using var ms = new MemoryStream(8 + encoded.Length + count * 10);
		using (var w = new BinaryWriter(ms)) {
			w.Write(encoded.Length);
			w.Write(encoded);
			w.Write(count);
			for (int k = 0; k < count; k++) {
				w.Write((ushort)changes[k].Index);
				w.Write(changes[k].Time);
			}
		}
		return ms.ToArray();
	}

	/// <summary>Layout: int count, count x (ushort index, ushort type, byte color).</summary>
	public static byte[] PackFixes(IReadOnlyList<RefFix> fixes)
	{
		using var ms = new MemoryStream(4 + fixes.Count * 5);
		using (var w = new BinaryWriter(ms)) {
			w.Write(fixes.Count);
			foreach (var f in fixes) {
				w.Write((ushort)f.Index);
				w.Write(f.Type);
				w.Write(f.Color);
			}
		}
		return ms.ToArray();
	}

	public static List<RefFix> UnpackFixes(byte[] data, int tileCount)
	{
		using var r = new BinaryReader(new MemoryStream(data));
		int count = r.ReadInt32();
		if (count < 0 || count > tileCount || (long)count * 5 != data.Length - 4)
			throw new InvalidDataException("Bad reference fix list");
		var fixes = new List<RefFix>(count);
		for (int k = 0; k < count; k++) {
			int index = r.ReadUInt16();
			if (index >= tileCount)
				throw new InvalidDataException("Reference fix outside the section");
			fixes.Add(new RefFix(index, r.ReadUInt16(), r.ReadByte()));
		}
		return fixes;
	}

	/// <summary>Splits a payload; rejects anything malformed or with tile indices outside the section.</summary>
	public static byte[] Unpack(byte[] data, int tileCount, out List<TileChange> changes)
	{
		using var r = new BinaryReader(new MemoryStream(data));
		int len = r.ReadInt32();
		if (len < 0 || len > data.Length - 8)
			throw new InvalidDataException("Bad section payload length");
		byte[] encoded = r.ReadBytes(len);
		int count = r.ReadInt32();
		if (count < 0 || count > tileCount || (long)count * 10 != data.Length - 8 - len)
			throw new InvalidDataException("Bad change list in section payload");
		changes = new List<TileChange>(count);
		for (int k = 0; k < count; k++) {
			int index = r.ReadUInt16();
			long time = r.ReadInt64();
			if (index >= tileCount)
				throw new InvalidDataException("Change outside the section");
			changes.Add(new TileChange(index, time));
		}
		return encoded;
	}
}

/// <summary>
/// Milliseconds on the server's UTC clock. Clients learn the offset at join (<see cref="SetServerTime"/>),
/// so observation times from different PCs compare correctly whatever their own clocks say.
/// </summary>
public static class ServerClock
{
	private static long offsetMs;

	private static long LocalMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

	public static long Now => LocalMs + offsetMs;

	public static void SetServerTime(long serverMs) => offsetMs = serverMs - LocalMs;

	public static void Reset() => offsetMs = 0;
}
