using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Configs;
using AtlasTable.Common.Net;
using AtlasTable.Common.Players;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.Map;

namespace AtlasTable.Common.Sync;

/// <summary>
/// Client half of a sync, started by right-clicking an Atlas Table.
/// Finds the sections whose hash changed since the last sync, uploads them, then applies
/// whatever the server sends back (new sections from others + the merged versions of ours).
/// </summary>
public static class ClientSync
{
	private const int MaxSectionBytes = 1 << 20;
	private const int SendBudgetPerTick = 96 * 1024;
	private const double ScanBudgetMs = 2.5;
	// Copies waiting for the worker; caps memory (~120 KB each) when the worker falls behind the scan.
	private const int MaxCopiesInFlight = 48;
	private static int copiesInFlight;
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

	private enum Phase { AwaitWelcome, Scanning, AwaitDownloads }

	private sealed class Session
	{
		public int Id;
		public Phase Phase;
		public DateTime LastActivity = DateTime.UtcNow;
		public AtlasPlayer.Baseline Baseline;
		public int TilesX, TilesY, SectionCount;
		public int ScanIndex;
		public readonly Dictionary<int, ulong> UploadedHashes = new();
		/// <summary>Each section's hash when it was scanned, uploaded or not.</summary>
		public readonly Dictionary<int, ulong> ScannedHashes = new();
		public readonly HashSet<int> Downloaded = new();
		public readonly Assembler Assembler = new(MaxSectionBytes);
		public int Learned;
		/// <summary>
		/// A section explored at the last sync is now empty: the local map file was lost or replaced
		/// (explored tiles never disappear in play). The client then asks for everything again.
		/// </summary>
		public bool MapLost;
		public Guid AtlasId;
		/// <summary>Sections needing a new change-watch reference even if unchanged; null = all.</summary>
		public bool[] NeedRef;
		/// <summary>New change-watch references by section (null value = nothing explored).</summary>
		public readonly Dictionary<int, ChangeWatcher.Reference> RefUpdates = new();
		public readonly Assembler FixAssembler = new(MaxSectionBytes);
		public int Claims;
		public readonly SyncProfile T = new();
		public bool UploadDoneQueued;
	}

	private static Session current;
	private static Session finishing; // sync done, waiting for its last change-watch references
	private static readonly Outbox outbox = new();
	private static int nextId = Environment.TickCount;

	public static bool Busy => current != null || finishing != null;

	public static void Reset()
	{
		current = null;
		finishing = null;
		outbox.Clear();
	}

	private static void Say(string key, Color color, params object[] args) =>
		Main.NewText(Language.GetTextValue("Mods.AtlasTable.Messages." + key, args), color);

	public static void Begin(int tableX, int tableY)
	{
		if (Main.netMode != NetmodeID.MultiplayerClient) {
			Say("MultiplayerOnly", Color.Orange);
			return;
		}
		if (Busy) { // also while the last sync commits its change-watch references, or that commit would land mid-sync
			Say("Busy", Color.Orange);
			return;
		}
		if (ChangeWatcher.Preparing) {
			// Its unsynced changes are not loaded yet; a sync now would send none and then drop them.
			Say("Preparing", Color.Orange);
			return;
		}
		ulong paletteHash;
		try {
			paletteHash = Palette.CurrentHash;
		}
		catch (Exception e) {
			AtlasTable.Instance.Logger.Error("Could not read the map color table", e);
			Say("RejectError", Color.OrangeRed);
			return;
		}
		current = new Session { Id = ++nextId, Phase = Phase.AwaitWelcome };
		var p = Packets.Create(Msg.Hello);
		p.Write(current.Id);
		p.Write((short)tableX);
		p.Write((short)tableY);
		p.Write(paletteHash);
		p.Send();
		Say("Started", Color.LightGray);
	}

	public static void Update()
	{
		if (outbox.Count > 0)
			outbox.Pump(-1, SendBudgetPerTick);
		var s = current;
		if (s == null)
			return;
		if (s.UploadDoneQueued && outbox.Count == 0)
			s.T.Mark("uploadSent");
		if (DateTime.UtcNow - s.LastActivity > Timeout) {
			Abort("TimedOut");
			return;
		}
		if (s.Phase == Phase.Scanning)
			ScanStep(s);
	}

	public static void Handle(Msg msg, BinaryReader r)
	{
		switch (msg) {
			case Msg.Welcome:
				OnWelcome(r);
				break;
			case Msg.Reject: {
				int id = r.ReadInt32();
				var reason = (RejectReason)r.ReadByte();
				if (current?.Id == id)
					Abort("Reject" + reason);
				break;
			}
			case Msg.SyncInfo: {
				int id = r.ReadInt32();
				int count = r.ReadInt32();
				if (current?.Id == id) {
					current.LastActivity = DateTime.UtcNow;
					current.T.Mark("syncInfo");
					current.T.Count("toDownload", count);
				}
				break;
			}
			case Msg.DownloadFrag:
				OnDownloadFrag(Packets.ReadFragment(r));
				break;
			case Msg.SyncDone:
				OnSyncDone(r);
				break;
			case Msg.Clock:
				ServerClock.SetServerTime(r.ReadInt64());
				break;
			case Msg.RefFix:
				OnRefFix(Packets.ReadFragment(r));
				break;
			case Msg.RefData:
				ChangeWatcher.OnRefData(Packets.ReadFragment(r));
				break;
			case Msg.RefDone:
				ChangeWatcher.OnRefDone(r);
				break;
		}
	}

	private static void Abort(string key)
	{
		Say(key, Color.OrangeRed);
		Reset();
	}

	private static void OnWelcome(BinaryReader r)
	{
		int id = r.ReadInt32();
		var atlasId = new Guid(r.ReadBytes(16));
		r.ReadInt64(); // server revision (informational)
		int tilesX = r.ReadInt32(), tilesY = r.ReadInt32();
		bool needPalette = r.ReadBoolean();
		var s = current;
		if (s == null || s.Id != id || s.Phase != Phase.AwaitWelcome)
			return;
		if (tilesX != Main.maxTilesX || tilesY != Main.maxTilesY) {
			Abort("RejectError");
			return;
		}
		s.TilesX = tilesX;
		s.TilesY = tilesY;
		s.SectionCount = Grid.Count(tilesX, tilesY);
		s.Baseline = Main.LocalPlayer.GetModPlayer<AtlasPlayer>().GetBaseline(atlasId, s.SectionCount);
		s.AtlasId = atlasId;
		s.NeedRef = ChangeWatcher.BeginSync(atlasId, s.SectionCount);
		s.LastActivity = DateTime.UtcNow;
		s.T.Mark("welcome");
		MapRules.Prepare();

		if (needPalette) {
			string[] keys = Palette.Current;
			int sid = s.Id;
			Worker.Run(() => {
				byte[] data = Palette.Serialize(keys);
				return () => {
					if (current?.Id != sid)
						return;
					current.T.Count("paletteBytes", data.Length);
					Packets.EnqueueFragments(outbox, Msg.PaletteFrag, sid, -1, data);
				};
			});
		}
		s.Phase = Phase.Scanning;
	}

	/// <summary>
	/// Copies a few sections' raw tiles per tick (~0.1 ms each); the worker hashes each copy, compares it with
	/// the baseline and encodes it only if it changed. Changes the watcher saw in a changed section go along as
	/// claims, if the copy still shows them.
	/// </summary>
	private static void ScanStep(Session s)
	{
		var budget = FrameBudget.Start(ScanBudgetMs);
		long t0 = Timing.Start();
		int first = s.ScanIndex;
		for (; s.ScanIndex < s.SectionCount; s.ScanIndex++) {
			if (s.ScanIndex != first && (budget.Spent || Volatile.Read(ref copiesInFlight) >= MaxCopiesInFlight))
				break;
			int index = s.ScanIndex;
			Grid.Bounds(index, s.TilesX, s.TilesY, out int x0, out int y0, out int w, out int h);
			MapTile[] tiles = SectionData.CopyMap(x0, y0, w, h);
			ulong baseline = s.Baseline.Hashes[index];
			bool needRef = s.NeedRef == null || s.NeedRef[index];
			var mine = ChangeWatcher.PendingIn(index);
			KeyValuePair<int, PendingChange>[] seen = mine is { Count: > 0 } ? [.. mine] : null;
			Interlocked.Increment(ref copiesInFlight);
			Worker.Run(() => {
				long w0 = Timing.Start();
				ulong hash;
				byte[] enc = null, payload = null;
				int claims = 0;
				try {
					hash = SectionData.Hash(tiles, y0, w, h);
					// A section whose change-watch reference is rebuilt is uploaded even if unchanged, so the
					// server answers with the tiles the atlas holds differently (see OnRefFix).
					if (hash != baseline || (needRef && hash != 0)) {
						var d = SectionData.FromTiles(tiles, y0, w, h);
						enc = SectionCodec.Encode(d);
						var list = Claims(d, seen);
						claims = list.Count;
						payload = SectionPayload.Pack(enc, list);
					}
				}
				finally {
					SectionData.ReturnCopy(tiles);
					Interlocked.Decrement(ref copiesInFlight);
				}
				double workMs = Timing.Stop(w0);
				return () => {
					if (current != s)
						return;
					s.T.AddMs("scanWorker", workMs);
					s.ScannedHashes[index] = hash;
					if (hash == 0 && baseline != 0)
						s.MapLost = true;
					if (needRef || payload != null)
						s.RefUpdates[index] = new ChangeWatcher.Reference(hash == 0 ? null : enc);
					if (payload == null)
						return;
					s.UploadedHashes[index] = hash;
					s.Claims += claims;
					s.T.Count("upBytes", payload.Length);
					Packets.EnqueueFragments(outbox, Msg.UploadFrag, s.Id, index, payload);
				};
			});
		}
		s.T.AddSince("scanMain", t0);
		s.LastActivity = DateTime.UtcNow;
		if (s.ScanIndex < s.SectionCount)
			return;

		s.Phase = Phase.AwaitDownloads;
		s.T.Mark("scanned");
		// Runs after every scan job's result, so UploadedHashes and MapLost are final here.
		Worker.Then(() => {
			if (current != s)
				return;
			long knownRev = s.Baseline.Rev;
			if (s.MapLost) {
				knownRev = 0; // the server then sends every section it has
				AtlasTable.Instance.Logger.Info("Local map lost since the last sync; requesting the whole atlas");
			}
			int uploads = s.UploadedHashes.Count;
			s.T.Count("uploaded", uploads);
			var p = Packets.Create(Msg.UploadDone);
			p.Write(s.Id);
			p.Write(knownRev);
			p.Write(uploads);
			outbox.Enqueue(p);
			s.T.Mark("encoded");
			s.UploadDoneQueued = true;
		});
	}

	/// <summary>Pending changes the uploaded data still shows, as claims with the time each was first seen.</summary>
	private static List<TileChange> Claims(SectionData d, KeyValuePair<int, PendingChange>[] seen)
	{
		var list = new List<TileChange>();
		if (seen == null)
			return list;
		foreach (var (i, p) in seen)
			if (d.Light[i] != 0 && MapRules.SameContent(d.Type[i], d.Color[i], p.Type, p.Color))
				list.Add(new TileChange(i, p.Time));
		return list;
	}

	/// <summary>
	/// The server's content for tiles of an uploaded section it did not take: patched into the section's new
	/// change-watch reference, so the player's own version counts as a change when they see it again.
	/// </summary>
	private static void OnRefFix(Packets.Fragment f)
	{
		var s = current;
		if (s == null || s.Id != f.Session || f.Index < 0 || f.Index >= s.SectionCount)
			return;
		s.LastActivity = DateTime.UtcNow;
		byte[] data = s.FixAssembler.Add(f);
		if (data == null || !s.RefUpdates.TryGetValue(f.Index, out var before) || before.Encoded == null)
			return;
		int index = f.Index;
		Grid.Bounds(index, s.TilesX, s.TilesY, out _, out _, out int w, out int h);
		Worker.Run(() => {
			byte[] patched;
			try {
				var d = SectionCodec.Decode(before.Encoded, w, h);
				foreach (var fix in SectionPayload.UnpackFixes(data, w * h)) {
					if (d.Light[fix.Index] == 0)
						continue;
					d.Type[fix.Index] = fix.Type;
					d.Color[fix.Index] = fix.Color;
				}
				patched = SectionCodec.Encode(d);
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
				AtlasTable.Instance.Logger.Warn($"Bad reference fix for section {index}: {e.Message}");
				return null;
			}
			return () => {
				bool sameSync = current == s || finishing == s;
				// A download of the section replaces the reference with the atlas's content anyway.
				if (sameSync && s.RefUpdates.TryGetValue(index, out var now) && now.Encoded == before.Encoded)
					s.RefUpdates[index] = new ChangeWatcher.Reference(patched);
			};
		});
	}

	private static void OnDownloadFrag(Packets.Fragment f)
	{
		var s = current;
		if (s == null || s.Id != f.Session || s.Phase != Phase.AwaitDownloads)
			return;
		if (f.Index < 0 || f.Index >= s.SectionCount) {
			Abort("RejectError");
			return;
		}
		s.LastActivity = DateTime.UtcNow;
		s.T.Mark("firstDownload");
		s.T.Count("downBytes", f.Bytes.Length);
		byte[] data = s.Assembler.Add(f);
		if (data == null)
			return;
		int index = f.Index;
		Grid.Bounds(index, s.TilesX, s.TilesY, out int x0, out int y0, out int w, out int h);
		Worker.Run(() => {
			SectionData d;
			var changes = new Dictionary<int, long>();
			long d0 = Timing.Start();
			try {
				d = SectionCodec.Decode(SectionPayload.Unpack(data, w * h, out var list), w, h);
				foreach (var c in list)
					changes[c.Index] = c.Time;
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
				AtlasTable.Instance.Logger.Warn($"Bad section {index} from server: {e.Message}");
				return null;
			}
			double decMs = Timing.Stop(d0);
			return () => {
				if (current != s)
					return;
				long a0 = Timing.Start();
				int brightness = AtlasServerConfig.BrightnessPercent;
				var result = new SectionData(w, h);
				int changed = MapMerge.Apply(new LiveMap(), d, x0, y0, brightness, MapHelper.LookupCount(), changes,
					ChangeWatcher.PendingIn(index), result, out ulong hash, out ulong hashBefore);
				if (changed > 0)
					s.Learned++;
				s.Downloaded.Add(index);
				// The new hash counts as synced only if the section is still what the scan sent (or found unchanged).
				// Anything the player explored there since went up nowhere: the next sync must upload the section.
				bool unchangedSinceScan = s.ScannedHashes.TryGetValue(index, out ulong scanned) && scanned == hashBefore;
				s.Baseline.Hashes[index] = unchangedSinceScan ? hash : SectionHash.Unsynced;
				s.T.AddMs("decode", decMs);
				s.T.AddSince("applyMain", a0);
				// The merged section becomes the change-watch reference, so what came from others never
				// counts as the player's own change.
				Worker.Run(() => {
					byte[] encoded = hash == 0 ? null : SectionCodec.Encode(result);
					return () => {
						if (current == s || finishing == s)
							s.RefUpdates[index] = new ChangeWatcher.Reference(encoded);
					};
				});
			};
		});
	}

	private static void OnSyncDone(BinaryReader r)
	{
		int id = r.ReadInt32();
		var atlasId = new Guid(r.ReadBytes(16));
		long rev = r.ReadInt64();
		r.ReadInt32(); // tiles improved on the server (logged server-side)
		int uploaded = r.ReadInt32();
		var s = current;
		if (s == null || s.Id != id)
			return;
		s.LastActivity = DateTime.UtcNow;
		s.T.Mark("syncDone");
		// Finish after every queued download has been applied.
		Worker.Then(() => {
			if (current != s)
				return;
			foreach (var (index, hash) in s.UploadedHashes)
				if (!s.Downloaded.Contains(index))
					s.Baseline.Hashes[index] = hash;
			s.Baseline.Atlas = atlasId;
			s.Baseline.Rev = rev;
			s.Baseline.LastUsed = DateTime.UtcNow.Ticks;
			Main.refreshMap = true;
			current = null;
			// Reference encodes queued by the last downloads finish behind this point.
			finishing = s;
			Worker.Then(() => {
				if (finishing != s)
					return;
				finishing = null;
				ChangeWatcher.CommitSync(s.AtlasId, s.SectionCount, s.NeedRef == null, s.RefUpdates);
			});
			s.T.Mark("applied");
			s.T.Count("learned", s.Learned);
			s.T.Count("claims", s.Claims);
			s.T.Log(Main.LocalPlayer.name);
			if (uploaded == 0 && s.Learned == 0)
				Say("NothingNew", Color.LightGray);
			else if (s.Learned == 0)
				Say("DoneRecorded", Color.LightGreen, uploaded);
			else if (uploaded == 0)
				Say("DoneLearned", Color.LightGreen, s.Learned);
			else
				Say("Done", Color.LightGreen, uploaded, s.Learned);
		});
	}
}
