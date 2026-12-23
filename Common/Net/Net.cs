using System;
using System.Collections.Generic;
using System.IO;
using Terraria;
using Terraria.ModLoader;

namespace AtlasTable.Common.Net;

public enum Msg : byte
{
	// client -> server
	Hello = 1,          // int session, short tableX, short tableY, ulong paletteHash
	PaletteFrag = 2,    // fragment (index = -1)
	UploadFrag = 3,     // fragment (index = section), payload: SectionPayload
	UploadDone = 4,     // int session, long knownRev, int uploadCount
	ClockRequest = 5,   // (empty) sent when entering a world
	RefRequest = 6,     // int fetchId, Guid knownAtlas, ulong paletteHash
	RefPalette = 7,     // fragment (session = fetch id, index = -1), payload: Palette.Serialize; after NeedPalette

	// server -> client
	Welcome = 10,       // int session, Guid atlasId, long rev, int tilesX, int tilesY, bool needPalette
	Reject = 11,        // int session, byte reason
	SyncInfo = 12,      // int session, int sectionCount
	DownloadFrag = 13,  // fragment (index = section), payload: SectionPayload
	SyncDone = 14,      // int session, Guid atlasId, long rev, int improvedTiles, int uploadedSections
	Clock = 15,         // long serverTimeMs
	RefFix = 16,        // fragment (index = section), payload: SectionPayload.PackFixes
	RefData = 17,       // fragment (session = fetch id, index = section), payload: encoded section
	RefDone = 18,       // int fetchId, byte RefResult, Guid atlasId
}

public enum RefResult : byte
{
	Unavailable = 0, // no atlas, or the palette the client sent did not match its request
	Current = 1,     // the client's references are for this atlas already
	Sent = 2,        // every explored section was sent as RefData
	NeedPalette = 3, // the atlas uses another palette: the client sends RefPalette, then the request is answered
}

public enum RejectReason : byte
{
	TooFar = 1,
	NoTable = 2,
	NoAtlas = 3,
	Error = 4,
}

public static class Packets
{
	public const int FragmentSize = 60_000; // ModPacket limit is 65535 incl. headers

	public static ModPacket Create(Msg msg)
	{
		var p = AtlasTable.Instance.GetPacket();
		p.Write((byte)msg);
		return p;
	}

	/// <summary>Splits a payload into fragment packets (main thread: creates ModPackets).</summary>
	public static void EnqueueFragments(Outbox box, Msg msg, int session, int index, byte[] data)
	{
		int count = Math.Max(1, (data.Length + FragmentSize - 1) / FragmentSize);
		for (int i = 0; i < count; i++) {
			int offset = i * FragmentSize;
			int len = Math.Min(FragmentSize, data.Length - offset);
			var p = Create(msg);
			p.Write(session);
			p.Write(index);
			p.Write((ushort)i);
			p.Write((ushort)count);
			p.Write(len);
			p.Write(data, offset, len);
			box.Enqueue(p);
		}
	}

	public struct Fragment
	{
		public int Session, Index, Part, Parts;
		public byte[] Bytes;
	}

	public static Fragment ReadFragment(BinaryReader r)
	{
		var f = new Fragment {
			Session = r.ReadInt32(),
			Index = r.ReadInt32(),
			Part = r.ReadUInt16(),
			Parts = r.ReadUInt16(),
		};
		int len = r.ReadInt32();
		if (len < 0 || len > FragmentSize)
			throw new InvalidDataException("Bad fragment length");
		f.Bytes = r.ReadBytes(len);
		return f;
	}
}

/// <summary>Reassembles fragmented payloads, keyed by index. Rejects anything larger than maxBytes.</summary>
public sealed class Assembler
{
	private sealed class Pending
	{
		public byte[][] Parts;
		public int Received;
		public int Bytes;
	}

	private readonly Dictionary<int, Pending> pending = new();
	private readonly int maxBytes;

	public Assembler(int maxBytes) => this.maxBytes = maxBytes;

	public void Clear() => pending.Clear();

	/// <summary>Returns the full payload when the last fragment arrives, else null.</summary>
	public byte[] Add(in Packets.Fragment f)
	{
		if (f.Parts <= 0 || f.Part >= f.Parts || (long)f.Parts * Packets.FragmentSize > maxBytes + Packets.FragmentSize)
			throw new InvalidDataException("Bad fragment header");
		if (!pending.TryGetValue(f.Index, out var p) || p.Parts.Length != f.Parts) {
			p = new Pending { Parts = new byte[f.Parts][] };
			pending[f.Index] = p;
		}
		if (p.Parts[f.Part] == null) {
			p.Parts[f.Part] = f.Bytes;
			p.Received++;
			p.Bytes += f.Bytes.Length;
			if (p.Bytes > maxBytes)
				throw new InvalidDataException("Payload too large");
		}
		if (p.Received < p.Parts.Length)
			return null;
		pending.Remove(f.Index);
		var result = new byte[p.Bytes];
		int o = 0;
		foreach (var part in p.Parts) {
			Buffer.BlockCopy(part, 0, result, o, part.Length);
			o += part.Length;
		}
		return result;
	}
}

/// <summary>
/// Queue of outgoing packets, sent at a limited rate from the main thread
/// so a big sync never floods the connection.
/// </summary>
public sealed class Outbox
{
	private readonly Queue<ModPacket> queue = new();
	public int Count => queue.Count;

	public void Enqueue(ModPacket p) => queue.Enqueue(p);
	public void Clear() => queue.Clear();

	/// <param name="toClient">Server: target client. Client: ignored (always the server).</param>
	public void Pump(int toClient, int byteBudget)
	{
		int sent = 0;
		while (queue.Count > 0 && sent < byteBudget) {
			var p = queue.Dequeue();
			sent += (int)p.BaseStream.Length;
			if (Main.netMode == Terraria.ID.NetmodeID.Server)
				p.Send(toClient);
			else
				p.Send();
		}
	}
}
