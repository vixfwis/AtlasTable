using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Net;
using AtlasTable.Content.Tiles;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace AtlasTable.Common.Sync;

/// <summary>
/// Server half of a sync. One session per player:
///   Hello → Welcome → [palette] → uploads → UploadDone → SyncInfo → downloads → SyncDone.
/// Incoming work is pushed through <see cref="Worker"/> so it is processed strictly in arrival order.
/// </summary>
public static class ServerSync
{
	private const float MaxTableDistance = 20 * 16; // pixels
	private const int MaxSectionBytes = 1 << 20;
	private const int MaxPaletteBytes = 8 << 20;
	private const int SendBudgetPerTick = 96 * 1024;
	private static readonly TimeSpan SessionTimeout = TimeSpan.FromSeconds(90);

	private sealed class Session
	{
		public int Id;
		public int Player;
		/// <summary>The palette hash the client said it has; a palette it sends must match it.</summary>
		public ulong PaletteHash;
		/// <summary>Sections this sync merged into, with their revisions around its merges.</summary>
		public readonly Dictionary<int, MergeSpan> Uploaded = new();
		public readonly Assembler Sections = new(MaxSectionBytes);
		public readonly Assembler PaletteParts = new(MaxPaletteBytes);
		public int Improved;
		public int Claims;
		public DateTime LastActivity = DateTime.UtcNow;
		public readonly SyncProfile T = new();
	}

	/// <summary>Reports waiting for a player's outbox to drain, so the log includes real send time.</summary>
	private static readonly SyncProfile[] pendingReports = new SyncProfile[Main.maxPlayers];

	public static AtlasStore Store;
	private static readonly Session[] sessions = new Session[Main.maxPlayers];
	private static readonly Outbox[] outboxes = new Outbox[Main.maxPlayers];

	/// <summary>A reference request waiting for the client's palette (the atlas used another one).</summary>
	private sealed class RefWait
	{
		public int FetchId;
		public Guid Known;
		public ulong PaletteHash;
		public readonly Assembler Parts = new(MaxPaletteBytes);
	}

	private static readonly RefWait[] refWaits = new RefWait[Main.maxPlayers];

	public static void Reset()
	{
		Array.Clear(sessions);
		Array.Clear(refWaits);
		foreach (var o in outboxes)
			o?.Clear();
	}

	public static void Drop(int player)
	{
		if (player < 0 || player >= sessions.Length)
			return;
		sessions[player] = null;
		outboxes[player]?.Clear();
		pendingReports[player] = null;
	}

	private static Outbox Box(int player) => outboxes[player] ??= new Outbox();

	private static bool IsCurrent(Session s) => sessions[s.Player] == s;

	public static void Update()
	{
		var now = DateTime.UtcNow;
		for (int i = 0; i < sessions.Length; i++) {
			if (sessions[i] != null && (!Main.player[i].active || now - sessions[i].LastActivity > SessionTimeout))
				Drop(i);
			if (refWaits[i] != null && !Main.player[i].active)
				refWaits[i] = null;
			if (outboxes[i]?.Count > 0) {
				if (!Netplay.Clients[i].IsConnected())
					outboxes[i].Clear();
				else
					outboxes[i].Pump(i, SendBudgetPerTick);
			}
			if (pendingReports[i] != null && (outboxes[i] == null || outboxes[i].Count == 0)) {
				var t = pendingReports[i];
				pendingReports[i] = null;
				t.Mark("sent");
				t.Log("server, " + Main.player[i].name);
			}
		}
	}

	public static void Handle(Msg msg, BinaryReader r, int from)
	{
		switch (msg) {
			case Msg.Hello:
				OnHello(r, from);
				break;
			case Msg.PaletteFrag:
				OnPaletteFrag(Packets.ReadFragment(r), from);
				break;
			case Msg.UploadFrag:
				OnUploadFrag(Packets.ReadFragment(r), from);
				break;
			case Msg.UploadDone:
				OnUploadDone(r.ReadInt32(), r.ReadInt64(), r.ReadInt32(), from);
				break;
			case Msg.RefRequest:
				OnRefRequest(r.ReadInt32(), new Guid(r.ReadBytes(16)), r.ReadUInt64(), from);
				break;
			case Msg.RefPalette:
				OnRefPalette(Packets.ReadFragment(r), from);
				break;
			case Msg.ClockRequest: {
				var p = Packets.Create(Msg.Clock);
				p.Write(ServerClock.Now);
				p.Send(from);
				break;
			}
		}
	}

	private static Session Get(int from, int sessionId)
	{
		var s = sessions[from];
		if (s == null || s.Id != sessionId)
			return null;
		s.LastActivity = DateTime.UtcNow;
		return s;
	}

	private static void Reject(int to, int sessionId, RejectReason reason)
	{
		var p = Packets.Create(Msg.Reject);
		p.Write(sessionId);
		p.Write((byte)reason);
		p.Send(to);
	}

	private static void OnHello(BinaryReader r, int from)
	{
		int sessionId = r.ReadInt32();
		int tx = r.ReadInt16(), ty = r.ReadInt16();
		ulong paletteHash = r.ReadUInt64();

		Drop(from);
		if (Store == null) {
			Reject(from, sessionId, RejectReason.NoAtlas);
			return;
		}
		bool isTable = WorldGen.InWorld(tx, ty)
			&& Main.tile[tx, ty].HasTile
			&& Main.tile[tx, ty].TileType == ModContent.TileType<AtlasTableTile>();
		if (!isTable) {
			Reject(from, sessionId, RejectReason.NoTable);
			return;
		}
		if (Vector2.Distance(Main.player[from].Center, new Vector2(tx * 16 + 8, ty * 16 + 8)) > MaxTableDistance) {
			Reject(from, sessionId, RejectReason.TooFar);
			return;
		}

		sessions[from] = new Session { Id = sessionId, Player = from, PaletteHash = paletteHash };
		bool paletteOk = Store.TryVerifyPalette(paletteHash);

		var p = Packets.Create(Msg.Welcome);
		p.Write(sessionId);
		p.Write(Store.AtlasId.ToByteArray());
		p.Write(Store.Rev);
		p.Write(Store.TilesX);
		p.Write(Store.TilesY);
		p.Write(!paletteOk);
		p.Send(from);
	}

	private static void OnPaletteFrag(Packets.Fragment f, int from)
	{
		var s = Get(from, f.Session);
		if (s == null)
			return;
		byte[] data;
		try {
			data = s.PaletteParts.Add(f);
		}
		catch (InvalidDataException e) {
			Fail(s, "bad palette: " + e.Message);
			return;
		}
		s.T.Count("paletteBytes", f.Bytes.Length);
		if (data == null)
			return;
		Worker.Run(() => {
			string[] keys;
			try {
				keys = Palette.Deserialize(data);
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException or FormatException) {
				return () => Fail(s, "bad palette: " + e.Message);
			}
			ulong hash = Palette.Hash(keys);
			return () => {
				if (!IsCurrent(s) || Store == null)
					return;
				if (hash != s.PaletteHash)
					Fail(s, "palette does not match the one announced");
				else if (!Store.AcceptPalette(keys, hash))
					Fail(s, "palette refused");
			};
		});
	}

	private static void OnUploadFrag(Packets.Fragment f, int from)
	{
		var s = Get(from, f.Session);
		if (s == null || Store == null)
			return;
		if (f.Index < 0 || f.Index >= Store.SectionCount) {
			Fail(s, "section index out of range");
			return;
		}
		byte[] data;
		try {
			data = s.Sections.Add(f);
		}
		catch (InvalidDataException e) {
			Fail(s, e.Message);
			return;
		}
		s.T.Mark("firstUpload");
		s.T.Count("upBytes", f.Bytes.Length);
		if (data == null)
			return;
		var store = Store;
		int index = f.Index;
		store.Bounds(index, out _, out _, out int w, out int h);
		Worker.Run(() => {
			SectionData d;
			List<TileChange> claims;
			long d0 = Timing.Start();
			try {
				d = SectionCodec.Decode(SectionPayload.Unpack(data, w * h, out claims), w, h);
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
				return () => Fail(s, "bad section data: " + e.Message);
			}
			double decMs = Timing.Stop(d0);
			return () => {
				if (!IsCurrent(s) || Store != store)
					return;
				if (!store.PaletteVerified) {
					Fail(s, "upload before palette");
					return;
				}
				long m0 = Timing.Start();
				var fixes = new List<RefFix>();
				s.Improved += store.Merge(index, d, claims, ServerClock.Now, out long revBefore, out long revAfter,
					fixes);
				if (fixes.Count > 0) {
					// The uploader's own tiles the atlas did not take: its change-watch reference gets the atlas's.
					Packets.EnqueueFragments(Box(s.Player), Msg.RefFix, s.Id, index, SectionPayload.PackFixes(fixes));
					s.T.Count("refFixes", fixes.Count);
				}
				s.Claims += claims.Count;
				if (s.Uploaded.TryGetValue(index, out var span))
					revBefore = span.RevBefore; // keep the revision from before this sync's first merge
				s.Uploaded[index] = new MergeSpan(revBefore, revAfter);
				s.T.AddMs("decode", decMs);
				s.T.AddSince("mergeMain", m0);
			};
		});
	}

	private static void OnUploadDone(int sessionId, long knownRev, int uploadCount, int from)
	{
		var s = Get(from, sessionId);
		if (s == null)
			return;
		s.T.Mark("uploadDone");
		// Runs after every queued decode/merge of this session.
		Worker.Then(() => {
			var store = Store;
			if (!IsCurrent(s) || store == null)
				return;
			// Everything this client merged is in revisions up to rev. Before it hears of rev, or gets back any
			// section holding its uploads, the record of revisions handed out must say so (see
			// AtlasStore.MarkIssued). Written on the worker: it waits for the disk.
			long rev = store.Rev;
			Worker.Run(() => {
				bool ok = store.MarkIssued(rev, out string error);
				return () => {
					if (!IsCurrent(s) || Store != store)
						return;
					if (ok)
						StartDownload(s, knownRev, rev);
					else
						Fail(s, "could not record the synced revision: " + error);
				};
			});
		});
	}

	/// <param name="rev">The atlas revision the client is told it has; no greater than the current one.</param>
	private static void StartDownload(Session s, long knownRev, long rev)
	{
		var store = Store;
		s.T.Mark("merged");
		var send = new List<int>();
		for (int i = 0; i < store.SectionCount; i++) {
			var sec = store.Sections[i];
			if (sec.Data == null)
				continue;
			MergeSpan? merged = s.Uploaded.TryGetValue(i, out var span) ? span : null;
			if (AtlasStore.ShouldSend(sec.Rev, knownRev, merged))
				send.Add(i);
		}

		var box = Box(s.Player);
		var info = Packets.Create(Msg.SyncInfo);
		info.Write(s.Id);
		info.Write(send.Count);
		box.Enqueue(info);

		// Sections are copied and encoded on the worker (cache hits return at once); the main thread only
		// queues the finished bytes, so even a full-map download costs it almost nothing.
		foreach (int index in send) {
			Worker.Run(() => {
				long e0 = Timing.Start();
				// The encoded section is shared by everyone; only the change list is per client.
				byte[] enc = store.EnsureEncoded(index, Math.Max(knownRev, 0), out bool wasCached, out var changes);
				double encMs = Timing.Stop(e0);
				if (enc == null)
					return null;
				byte[] payload = SectionPayload.Pack(enc, changes);
				return () => {
					if (!IsCurrent(s))
						return;
					if (wasCached)
						s.T.Count("cachedSections");
					else
						s.T.AddMs("encode", encMs);
					s.T.Count("downBytes", payload.Length);
					s.T.Count("changesSent", changes.Count);
					Packets.EnqueueFragments(box, Msg.DownloadFrag, s.Id, index, payload);
				};
			});
		}

		Worker.Then(() => {
			if (!IsCurrent(s))
				return;
			var done = Packets.Create(Msg.SyncDone);
			done.Write(s.Id);
			done.Write(store.AtlasId.ToByteArray());
			done.Write(rev);
			done.Write(s.Improved);
			done.Write(s.Uploaded.Count);
			box.Enqueue(done);
			AtlasTable.Instance.Logger.Info(
				$"Atlas sync: {Main.player[s.Player].name} uploaded {s.Uploaded.Count} sections " +
				$"({s.Improved} tiles improved, {s.Claims} changes claimed), sent {send.Count} sections; " +
				$"atlas rev {rev}");
			s.T.Mark("queued");
			s.T.Count("uploaded", s.Uploaded.Count);
			s.T.Count("sent", send.Count);
			pendingReports[s.Player] = s.T;
			sessions[s.Player] = null; // finished; outbox keeps draining
		});

		// Warm the cache for improved sections nobody is downloading yet, so the next save or download finds
		// them encoded. Queued after SyncDone so the player never waits for them.
		var sending = new HashSet<int>(send);
		foreach (int index in s.Uploaded.Keys) {
			if (sending.Contains(index))
				continue;
			Worker.Run(() => {
				store.EnsureEncoded(index, out _);
				return null;
			});
		}
	}

	/// <summary>
	/// A client entering the world asks for the atlas as its change-watch reference. No session and no table
	/// needed: nothing is merged, and the client never shows it on the map.
	/// </summary>
	private static void OnRefRequest(int fetchId, Guid known, ulong paletteHash, int from)
	{
		var store = Store;
		var box = Box(from);
		refWaits[from] = null;
		void Done(RefResult result)
		{
			var p = Packets.Create(Msg.RefDone);
			p.Write(fetchId);
			p.Write((byte)result);
			p.Write((store?.AtlasId ?? Guid.Empty).ToByteArray());
			box.Enqueue(p);
		}

		if (store == null) {
			Done(RefResult.Unavailable);
			return;
		}
		if (known == store.AtlasId) {
			Done(RefResult.Current);
			return;
		}
		if (store.PaletteKeys == null) {
			Done(RefResult.Sent); // nothing stored yet: an empty reference
			AtlasTable.Instance.Logger.Info($"Atlas reference for {Main.player[from].name}: the atlas is empty");
			return;
		}
		if (!store.TryVerifyPalette(paletteHash)) {
			// The mod set changed since the atlas was saved, or the client's differs. The server cannot build a
			// palette itself, so the client sends its own; the atlas is remapped as on a sync, then answered.
			refWaits[from] = new RefWait { FetchId = fetchId, Known = known, PaletteHash = paletteHash };
			Done(RefResult.NeedPalette);
			AtlasTable.Instance.Logger.Info($"Atlas reference for {Main.player[from].name}: " +
				"the atlas uses another palette, asking for the client's");
			return;
		}
		int sections = 0;
		long bytes = 0;
		for (int i = 0; i < store.SectionCount; i++) {
			if (store.Sections[i].Data == null)
				continue;
			int index = i;
			Worker.Run(() => {
				byte[] enc = store.EnsureEncoded(index, out _);
				if (enc == null)
					return null;
				return () => {
					if (Store != store)
						return;
					sections++;
					bytes += enc.Length;
					Packets.EnqueueFragments(box, Msg.RefData, fetchId, index, enc);
				};
			});
		}
		Worker.Then(() => {
			if (Store != store)
				return;
			Done(RefResult.Sent);
			AtlasTable.Instance.Logger.Info($"Atlas reference for {Main.player[from].name}: " +
				$"{sections} sections ({bytes / 1024.0:0.#} KB)");
		});
	}

	/// <summary>
	/// The palette a client sends after NeedPalette. If it matches the hash of its request, the atlas takes it
	/// (remapping stored data, as a sync does) and the request is answered again.
	/// </summary>
	private static void OnRefPalette(Packets.Fragment f, int from)
	{
		var wait = refWaits[from];
		if (wait == null || wait.FetchId != f.Session)
			return;
		byte[] data;
		try {
			data = wait.Parts.Add(f);
		}
		catch (InvalidDataException e) {
			RefuseWait(wait, from, "bad palette: " + e.Message);
			return;
		}
		if (data == null)
			return;
		Worker.Run(() => {
			string[] keys;
			try {
				keys = Palette.Deserialize(data);
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException or FormatException) {
				return () => RefuseWait(wait, from, "bad palette: " + e.Message);
			}
			ulong hash = Palette.Hash(keys);
			return () => {
				if (refWaits[from] != wait)
					return;
				if (hash != wait.PaletteHash || Store == null) {
					RefuseWait(wait, from, "palette does not match the request");
					return;
				}
				if (!Store.AcceptPalette(keys, hash)) {
					RefuseWait(wait, from, "palette refused");
					return;
				}
				OnRefRequest(wait.FetchId, wait.Known, wait.PaletteHash, from);
			};
		});
	}

	private static void RefuseWait(RefWait wait, int from, string why)
	{
		if (refWaits[from] != wait)
			return;
		refWaits[from] = null;
		AtlasTable.Instance.Logger.Warn($"Atlas reference for {Main.player[from].name} refused: {why}");
		var p = Packets.Create(Msg.RefDone);
		p.Write(wait.FetchId);
		p.Write((byte)RefResult.Unavailable);
		p.Write((Store?.AtlasId ?? Guid.Empty).ToByteArray());
		Box(from).Enqueue(p);
	}

	private static void Fail(Session s, string why)
	{
		if (!IsCurrent(s))
			return;
		AtlasTable.Instance.Logger.Warn($"Atlas sync from {Main.player[s.Player].name} aborted: {why}");
		Drop(s.Player);
		Reject(s.Player, s.Id, RejectReason.Error);
	}
}
