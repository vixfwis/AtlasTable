using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Configs;
using AtlasTable.Common.Net;
using Terraria;
using Terraria.Map;

namespace AtlasTable.Common.Sync;

/// <summary>
/// Client only. Watches the map around the player for tiles that changed in the world (blocks placed or mined,
/// torches, liquids) since the last sync, and remembers when each change was first seen. The next sync sends
/// these as claims, so the atlas can let the latest observation win instead of the brightest one.
/// <para>
/// Compares against the reference: what the atlas knows of each section, one encoded section each. It is
/// fetched from the server on joining if the side file has none for this atlas (it never touches the visible
/// map), replaced by the atlas's content at each sync, and takes the map's tile wherever it has none yet, so
/// even an area first explored after the last sync is watched from the moment it is seen.
/// </para>
/// <para>
/// Reference and pending changes are kept in a side file next to the character's map file. Both are only a
/// cache: if they are lost or damaged, unsynced changes are lost, nothing else. A change is only recorded if the
/// live world shows it, so even a wrong or old reference can only ever claim what is really there.
/// </para>
/// </summary>
public static class ChangeWatcher
{
	// Area around the player that is watched: the NPC spawn safe zone, larger than a typical screen.
	private const int HalfWidth = 84, HalfHeight = 46;
	private const int PassTicks = 15;
	private const int MaxPending = 100_000;
	private const int MaxCandidatesPerPass = 2048;
	private const int MaxSectionBytes = 1 << 20;

	private enum State { Off, Loading, Fetching, Ready }

	private static State state;
	private static int token; // bumped whenever the reference is replaced; stale worker results are ignored
	private static bool entered;
	private static string path;
	private static Guid atlas;
	private static ulong palette; // map palette the references are written in
	private static readonly Dictionary<int, Reference> refs = new(); // section -> reference; missing = nothing explored
	private static bool[] refValid;
	private static readonly Dictionary<int, Dictionary<int, PendingChange>> pending = new();
	private static int pendingCount;
	private static bool passInFlight;
	private static int ticks;
	private static int fetchId = Environment.TickCount;
	private static readonly Dictionary<int, byte[]> fetched = new();
	private static readonly Assembler fetchParts = new(MaxSectionBytes);

	public static int PendingCount => pendingCount;

	/// <summary>
	/// What a section looks like as far as the atlas knows: the atlas's content, then the map's tile wherever
	/// the atlas had nothing (so the player's own version counts as a change once they see it again).
	/// Encoded null = nothing explored.
	/// </summary>
	public readonly record struct Reference(byte[] Encoded);

	/// <summary>Local player entered a multiplayer world.</summary>
	public static void OnEnterWorld()
	{
		Clear();
		path = SideFilePath();
		entered = true; // loaded on the first update, once the world is running
	}

	/// <summary>Leaving the world: saves what is pending so it survives a relog.</summary>
	public static void OnLeaveWorld()
	{
		if (state == State.Ready && path != null) {
			try {
				WriteFile(path, Serialize());
			}
			catch (Exception e) {
				AtlasTable.Instance.Logger.Warn($"Could not save {path}: {e.Message}");
			}
		}
		Clear();
		entered = false;
		path = null;
	}

	private static void Clear()
	{
		token++;
		state = State.Off;
		atlas = Guid.Empty;
		palette = 0;
		refs.Clear();
		refValid = null;
		pending.Clear();
		pendingCount = 0;
		passInFlight = false;
		fetched.Clear();
		fetchParts.Clear();
	}

	/// <summary>
	/// The side file sits next to the map file the game writes for this character and world;
	/// null for cloud saves (kept in memory only).
	/// </summary>
	private static string SideFilePath()
	{
		var player = Main.ActivePlayerFileData;
		var world = Main.ActiveWorldFileData;
		if (player == null || player.IsCloudSave || world == null || string.IsNullOrEmpty(Main.playerPathName))
			return null;
		string dir = Main.playerPathName[..^4];
		string name = world.UseGuidAsMapName ? world.UniqueId.ToString() : Main.worldID.ToString();
		return Path.Combine(dir, name + ".atlasref");
	}

	public static void Update(bool syncBusy)
	{
		if (state == State.Off && entered && !syncBusy && Main.LocalPlayer.active)
			StartLoad();
		if (state != State.Ready || refValid == null || syncBusy || passInFlight || ++ticks % PassTicks != 0)
			return;
		var player = Main.LocalPlayer;
		if (!player.active)
			return;
		Pass((int)(player.Center.X / 16), (int)(player.Center.Y / 16));
	}

	// ---------------------------------------------------------------- watching

	private static void Pass(int cx, int cy)
	{
		int tilesX = Main.maxTilesX, tilesY = Main.maxTilesY;
		int rx0 = Math.Max(0, cx - HalfWidth), rx1 = Math.Min(tilesX, cx + HalfWidth);
		int ry0 = Math.Max(0, cy - HalfHeight), ry1 = Math.Min(tilesY, cy + HalfHeight);
		int rw = rx1 - rx0, rh = ry1 - ry0;
		if (rw <= 0 || rh <= 0)
			return;

		// Reference of each section the area touches; sections without a valid reference are not watched.
		var sections = new List<(int index, bool watched, byte[] encoded)>();
		for (int x = rx0; x < rx1; x = Grid.NextSectionX(x)) {
			for (int y = ry0; y < ry1; y = Grid.NextSectionY(y)) {
				int index = Grid.IndexAt(x, y, tilesY);
				bool watched = index < refValid.Length && refValid[index];
				sections.Add((index, watched, watched ? refs.GetValueOrDefault(index).Encoded : null));
			}
		}

		var tiles = ArrayPool<MapTile>.Shared.Rent(rw * rh);
		for (int x = 0; x < rw; x++)
			for (int y = 0; y < rh; y++)
				tiles[x * rh + y] = Main.Map[rx0 + x, ry0 + y];

		int t = token;
		passInFlight = true;
		Worker.Run(() => {
			var seeded = new List<Seeded>();
			List<Candidate> found;
			try {
				found = Diff(tiles, rx0, ry0, rw, rh, tilesX, tilesY, sections, seeded);
			}
			finally {
				ArrayPool<MapTile>.Shared.Return(tiles);
			}
			return () => {
				if (t != token)
					return;
				passInFlight = false;
				foreach (var (index, before, after) in seeded)
					if (refs.GetValueOrDefault(index).Encoded == before)
						refs[index] = new Reference(after);
				Record(found);
			};
		});
	}

	/// <summary>A tile showing Type/Color where the reference had RefType.</summary>
	public readonly record struct Candidate(int X, int Y, ushort Type, byte Color, ushort RefType = 0);

	/// <summary>A section's reference that took tiles from the map: its bytes before and after.</summary>
	public readonly record struct Seeded(int Index, byte[] Before, byte[] After);

	// Decoded references, used only on the worker thread. Keyed by section; replaced when the bytes change.
	private static readonly Dictionary<int, (byte[] encoded, SectionData data)> decoded = new();

	/// <summary>
	/// Worker: tiles in the copied area that the reference has as explored and that now show different content.
	/// If <paramref name="seeded"/> is given, tiles the reference has as unexplored take the map's tile (the state
	/// before any later change), and each section that changed is re-encoded and listed there.
	/// </summary>
	public static List<Candidate> Diff(MapTile[] tiles, int rx0, int ry0, int rw, int rh, int tilesX, int tilesY,
		List<(int index, bool watched, byte[] encoded)> sections, List<Seeded> seeded = null)
	{
		var found = new List<Candidate>();
		foreach (var (index, watched, encoded) in sections) {
			if (!watched || (encoded == null && seeded == null))
				continue;
			Grid.Bounds(index, tilesX, tilesY, out int x0, out int y0, out int w, out int h);
			SectionData reference;
			if (encoded == null) {
				reference = new SectionData(w, h); // nothing explored there yet
			}
			else if (decoded.TryGetValue(index, out var cached) && cached.encoded == encoded) {
				reference = cached.data;
			}
			else {
				try {
					reference = SectionCodec.Decode(encoded, w, h);
				}
				catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
					continue; // unreadable reference: watch nothing there
				}
				if (decoded.Count >= 16)
					decoded.Clear();
				decoded[index] = (encoded, reference);
			}

			bool changed = false;
			int ax0 = Math.Max(x0, rx0), ax1 = Math.Min(x0 + w, rx0 + rw);
			int ay0 = Math.Max(y0, ry0), ay1 = Math.Min(y0 + h, ry0 + rh);
			for (int x = ax0; x < ax1; x++) {
				for (int y = ay0; y < ay1; y++) {
					int li = (x - x0) * h + (y - y0);
					MapRules.Persist(tiles[(x - rx0) * rh + (y - ry0)], y, out ushort type, out byte light,
						out byte color);
					if (light == 0)
						continue;
					if (reference.Light[li] == 0) {
						if (seeded != null) {
							reference.Type[li] = type;
							reference.Light[li] = light;
							reference.Color[li] = color;
							changed = true;
						}
						continue;
					}
					if (found.Count < MaxCandidatesPerPass
						&& !MapRules.SameContent(reference.Type[li], reference.Color[li], type, color))
						found.Add(new Candidate(x, y, type, color, reference.Type[li]));
				}
			}
			if (changed) {
				byte[] after = SectionCodec.Encode(reference);
				decoded[index] = (after, reference);
				seeded.Add(new Seeded(index, encoded, after));
			}
		}
		return found;
	}

	/// <summary>
	/// Main thread: keeps the candidates that the map still shows and the live world confirms, and records the
	/// time a change was first seen (an entry that already shows the same content keeps its time).
	/// </summary>
	private static void Record(List<Candidate> found)
	{
		int tilesX = Main.maxTilesX, tilesY = Main.maxTilesY;
		long now = ServerClock.Now;
		// Testing aid (client config): logs every change the first time it is seen (position, old -> new map entry).
		bool logChanges = AtlasClientConfig.LogChangesEnabled;
		foreach (var c in found) {
			MapTile m = Main.Map[c.X, c.Y];
			MapRules.Persist(m, c.Y, out ushort type, out byte light, out byte color);
			if (light == 0 || type != c.Type || color != c.Color)
				continue; // the map changed again since the copy
			MapTile live = MapHelper.CreateMapTile(c.X, c.Y, m.Light);
			MapRules.Persist(live, c.Y, out ushort liveType, out _, out byte liveColor);
			if (!MapRules.SameContent(liveType, liveColor, type, color))
				continue; // the map shows something the world does not: never claim it
			int index = Grid.IndexAt(c.X, c.Y, tilesY);
			int li = Grid.LocalIndex(c.X, c.Y, tilesX, tilesY);
			if (!pending.TryGetValue(index, out var section))
				pending[index] = section = new Dictionary<int, PendingChange>();
			if (section.TryGetValue(li, out var known)) {
				if (MapRules.SameContent(known.Type, known.Color, type, color))
					continue;
			}
			else if (pendingCount >= MaxPending) {
				continue;
			}
			else {
				pendingCount++;
			}
			section[li] = new PendingChange(now, type, color);
			if (logChanges)
				AtlasTable.Instance.Logger.Info(
					$"Atlas change seen at ({c.X}, {c.Y}): {Name(c.RefType)} -> {Name(type)}" +
					(color != 0 ? $" paint {color}" : ""));
		}
	}

	private static string Name(ushort type)
	{
		try {
			string[] keys = Palette.Current;
			return type < keys.Length ? keys[type] : type.ToString();
		}
		catch (Exception) {
			return type.ToString(); // only for a log line
		}
	}

	// ---------------------------------------------------------------- sync integration

	/// <summary>
	/// The side file has not been read yet since entering the world. A sync must wait: it would replace the side
	/// file without the unsynced changes it holds.
	/// </summary>
	public static bool Preparing => entered && state is State.Off or State.Loading;

	/// <summary>
	/// The player's unsynced changes in a section (main thread), or null. Also while the reference is still being
	/// fetched: changes loaded from the side file are real observations whatever reference comes, and a sync
	/// started meanwhile must send them, as it drops them when it commits.
	/// </summary>
	public static Dictionary<int, PendingChange> PendingIn(int index) => pending.GetValueOrDefault(index);

	/// <summary>
	/// A sync with <paramref name="atlasId"/> starts. Returns which sections need a new reference even if they did
	/// not change (null = all of them: no usable reference yet, or a different atlas).
	/// </summary>
	public static bool[] BeginSync(Guid atlasId, int sectionCount)
	{
		if (state == State.Ready && atlas == atlasId && refValid?.Length == sectionCount) {
			var need = new bool[sectionCount];
			for (int i = 0; i < sectionCount; i++)
				need[i] = !refValid[i];
			return need;
		}
		if (state is State.Loading or State.Fetching) {
			// The fetch would arrive mid-sync; this sync rebuilds every reference instead. Pending changes loaded
			// from the side file stay and go up as claims. (A sync never starts while Loading, see Preparing.)
			token++;
			state = State.Off;
		}
		return null;
	}

	/// <summary>
	/// The sync finished: replaces the references of the sections it rebuilt and drops the pending changes (every
	/// one of them was sent as a claim, or the tile no longer shows it). Then saves the side file.
	/// </summary>
	/// <param name="full">True if <see cref="BeginSync"/> returned null: every section was rebuilt.</param>
	/// <param name="updates">New references by section; null value = nothing explored.</param>
	public static void CommitSync(Guid atlasId, int sectionCount, bool full, Dictionary<int, Reference> updates)
	{
		token++;
		if (full || refValid == null || atlas != atlasId || refValid.Length != sectionCount) {
			atlas = atlasId;
			palette = Palette.CurrentHash;
			refs.Clear();
			refValid = new bool[sectionCount];
			Array.Fill(refValid, true);
		}
		foreach (var (index, reference) in updates) {
			if (reference.Encoded == null)
				refs.Remove(index);
			else
				refs[index] = reference;
			refValid[index] = true;
		}
		pending.Clear();
		pendingCount = 0;
		passInFlight = false;
		state = State.Ready;
		SaveInBackground();
	}

	// ---------------------------------------------------------------- reference from the atlas

	/// <summary>
	/// Asks the server for the atlas's sections as references, unless the side file already holds references for
	/// this atlas (<paramref name="known"/>; the server then just confirms).
	/// </summary>
	private static void RequestReference(Guid known)
	{
		ulong currentPalette;
		try {
			currentPalette = Palette.CurrentHash;
		}
		catch (Exception e) {
			AtlasTable.Instance.Logger.Warn($"Atlas change watch: could not read the map palette: {e.Message}");
			state = State.Ready;
			return;
		}
		state = State.Fetching;
		fetched.Clear();
		fetchParts.Clear();
		var p = Packets.Create(Msg.RefRequest);
		p.Write(++fetchId);
		p.Write(known.ToByteArray());
		p.Write(currentPalette);
		p.Send();
	}

	public static void OnRefData(in Packets.Fragment f)
	{
		if (state != State.Fetching || f.Session != fetchId)
			return;
		try {
			if (f.Index < 0 || f.Index >= Grid.Count(Main.maxTilesX, Main.maxTilesY))
				throw new InvalidDataException("section index out of range");
			byte[] data = fetchParts.Add(f);
			if (data != null)
				fetched[f.Index] = data;
		}
		catch (InvalidDataException e) {
			AtlasTable.Instance.Logger.Warn($"Atlas change watch: bad reference from the server: {e.Message}");
			fetched.Clear();
			fetchParts.Clear();
			state = State.Ready; // keeps whatever the side file had; the next sync rebuilds the rest
		}
	}

	/// <summary>The server's atlas uses another palette (the mod set changed): it gets ours, the one we asked
	/// with.</summary>
	private static void SendPalette(int id)
	{
		string[] keys = Palette.Current;
		AtlasTable.Instance.Logger.Info("Atlas change watch: the atlas uses another mod list; sending ours");
		Worker.Run(() => {
			byte[] data = Palette.Serialize(keys);
			return () => {
				if (state != State.Fetching || id != fetchId)
					return;
				var box = new Outbox();
				Packets.EnqueueFragments(box, Msg.RefPalette, id, -1, data);
				box.Pump(0, int.MaxValue);
			};
		});
	}

	public static void OnRefDone(BinaryReader r)
	{
		int id = r.ReadInt32();
		var result = (RefResult)r.ReadByte();
		var atlasId = new Guid(r.ReadBytes(16));
		if (state != State.Fetching || id != fetchId)
			return;
		if (result == RefResult.NeedPalette) {
			SendPalette(id);
			return; // still fetching: the server answers once it has the palette
		}
		if (result != RefResult.Sent) {
			if (result == RefResult.Unavailable)
				AtlasTable.Instance.Logger.Info("Atlas change watch: no matching atlas on the server yet; " +
					"watching what the side file has until the first sync");
			state = State.Ready;
			return;
		}
		int sectionCount = Grid.Count(Main.maxTilesX, Main.maxTilesY);
		token++;
		atlas = atlasId;
		palette = Palette.CurrentHash;
		refs.Clear();
		long bytes = 0;
		foreach (var (index, data) in fetched) {
			refs[index] = new Reference(data);
			bytes += data.Length;
		}
		refValid = new bool[sectionCount];
		Array.Fill(refValid, true);
		// Pending changes stay even if they were seen against another atlas's references (say the atlas took a new
		// id after a server crash): each is a change the live world confirmed, with its time, true for any atlas.
		passInFlight = false;
		fetched.Clear();
		fetchParts.Clear();
		state = State.Ready;
		AtlasTable.Instance.Logger.Info(
			$"Atlas change watch: reference from the atlas, {refs.Count} sections ({bytes / 1024.0:0.#} KB)");
		SaveInBackground();
	}

	private static void SaveInBackground()
	{
		if (path == null)
			return;
		string file = path;
		byte[] data = Serialize();
		Worker.Run(() => {
			try {
				WriteFile(file, data);
			}
			catch (Exception e) {
				AtlasTable.Instance?.Logger.Warn($"Could not save {file}: {e.Message}");
			}
			return null;
		});
	}

	// ---------------------------------------------------------------- side file

	/// <summary>
	/// Writes via a temp file. The character's folder only exists once the game has saved a map for it, which a
	/// fresh character may not have done yet.
	/// </summary>
	private static void WriteFile(string file, byte[] data)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(file)!);
		File.WriteAllBytes(file + ".tmp", data);
		File.Move(file + ".tmp", file, overwrite: true);
	}

	private static readonly byte[] Magic = "ATRF"u8.ToArray();
	private const int FileVersion = 2; // 2: palette keys after the hash

	private static byte[] Serialize() =>
		SideFile.Write(atlas, palette,
			palette != 0 && palette == Palette.CurrentHash ? Palette.CurrentSerialized : null,
			refValid?.Length ?? 0, refs, pending);

	private static void StartLoad()
	{
		state = State.Loading;
		int t = ++token;
		string file = path;
		int tilesX = Main.maxTilesX, tilesY = Main.maxTilesY;
		string[] currentKeys;
		ulong currentHash;
		try {
			currentKeys = Palette.Current;
			currentHash = Palette.CurrentHash;
		}
		catch (Exception e) {
			// Runs from the game's update: an exception here would crash it. Without a palette nothing can be
			// watched (and ClientSync refuses to sync), so the watch stays off for this world.
			AtlasTable.Instance.Logger.Error("Atlas change watch: could not read the map palette; watch is off", e);
			state = State.Ready; // refValid stays null: no passes
			return;
		}
		Worker.Run(() => {
			SideFile.Contents loaded = null;
			string problem = null, remapped = null;
			try {
				if (file != null && File.Exists(file))
					loaded = SideFile.Read(File.ReadAllBytes(file), tilesX, tilesY, out problem);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				problem = e.Message;
			}
			if (loaded != null && loaded.Palette != currentHash && loaded.PaletteKeys != null) {
				SideFile.Remap(loaded, currentKeys, currentHash, tilesX, tilesY, out int tiles, out int changes);
				remapped = $"{tiles} reference tiles and {changes} changes of removed content dropped";
			}
			return () => {
				if (t != token)
					return;
				if (problem != null)
					AtlasTable.Instance.Logger.Warn($"Atlas change data {file} not usable ({problem}); starting fresh");
				if (remapped != null)
					AtlasTable.Instance.Logger.Info(
						$"Atlas change data was made with another mod list; remapped ({remapped})");
				if (loaded != null && loaded.Palette != currentHash) {
					AtlasTable.Instance.Logger.Info("Atlas change data was made with another mod list; starting fresh");
					loaded = null;
				}
				if (loaded == null) {
					RequestReference(Guid.Empty);
					return;
				}
				atlas = loaded.Atlas;
				palette = loaded.Palette;
				refs.Clear();
				foreach (var (i, e) in loaded.Refs)
					refs[i] = e;
				refValid = loaded.Valid;
				pending.Clear();
				pendingCount = 0;
				foreach (var (i, p) in loaded.Pending) {
					pending[i] = p;
					pendingCount += p.Count;
				}
				RequestReference(atlas);
			};
		});
	}

	/// <summary>Side file format and its validation. Pure, so it can be tested offline.</summary>
	public static class SideFile
	{
		public sealed class Contents
		{
			public Guid Atlas;
			public ulong Palette;
			/// <summary>The keys behind <see cref="Palette"/>, if the file has them (version 2).</summary>
			public string[] PaletteKeys;
			public Dictionary<int, Reference> Refs = new();
			public bool[] Valid;
			public Dictionary<int, Dictionary<int, PendingChange>> Pending = new();
		}

		// "ATRF", int version, Guid atlas, ulong palette,
		// (version 2) int length, Palette.Serialize bytes (length 0 = none),
		// int sectionCount, int refs, refs x (int index, int length, bytes),
		// int sections with pending, each (int index, int n, n x (ushort tile, long time, ushort type, byte color)),
		// ulong FNV-1a 64 checksum of everything before it.
		public static byte[] Write(Guid atlas, ulong palette, byte[] paletteKeys, int sectionCount,
			Dictionary<int, Reference> refs, Dictionary<int, Dictionary<int, PendingChange>> pending)
		{
			using var ms = new MemoryStream();
			using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true)) {
				w.Write(Magic);
				w.Write(FileVersion);
				w.Write(atlas.ToByteArray());
				w.Write(palette);
				w.Write(paletteKeys?.Length ?? 0);
				if (paletteKeys != null)
					w.Write(paletteKeys);
				w.Write(sectionCount);
				w.Write(refs.Count);
				foreach (var (index, reference) in refs) {
					w.Write(index);
					w.Write(reference.Encoded.Length);
					w.Write(reference.Encoded);
				}
				w.Write(pending.Count);
				foreach (var (index, section) in pending) {
					w.Write(index);
					w.Write(section.Count);
					foreach (var (tile, p) in section) {
						w.Write((ushort)tile);
						w.Write(p.Time);
						w.Write(p.Type);
						w.Write(p.Color);
					}
				}
			}
			var checksum = Fnv1a64.Create();
			foreach (byte b in ms.GetBuffer().AsSpan(0, (int)ms.Length))
				checksum.Add(b);
			ms.Write(BitConverter.GetBytes(checksum.Value));
			return ms.ToArray();
		}

		/// <summary>
		/// Parses and validates a side file. A reference is used only if it decodes; a section with no reference
		/// had nothing explored. Pending changes of sections without a valid reference are dropped. Whether the
		/// atlas and palette still match is up to the caller. Returns null if the file as a whole is unusable.
		/// </summary>
		public static Contents Read(byte[] data, int tilesX, int tilesY, out string problem)
		{
			problem = null;
			try {
				if (data.Length < 8) {
					problem = "too short";
					return null;
				}
				var checksum = Fnv1a64.Create();
				foreach (byte b in data.AsSpan(0, data.Length - 8))
					checksum.Add(b);
				if (BitConverter.ToUInt64(data, data.Length - 8) != checksum.Value) {
					problem = "checksum mismatch";
					return null;
				}
				using var r = new BinaryReader(new MemoryStream(data, 0, data.Length - 8));
				int version = r.ReadBytes(4).AsSpan().SequenceEqual(Magic) ? r.ReadInt32() : 0;
				if (version is not (1 or 2)) {
					problem = "unknown format";
					return null;
				}
				var c = new Contents { Atlas = new Guid(r.ReadBytes(16)), Palette = r.ReadUInt64() };
				if (version >= 2) {
					int keyBytes = r.ReadInt32();
					if (keyBytes < 0 || keyBytes > data.Length) {
						problem = "bad palette length";
						return null;
					}
					if (keyBytes > 0) {
						byte[] keys = r.ReadBytes(keyBytes);
						try {
							c.PaletteKeys = Palette.Deserialize(keys);
							if (Palette.Hash(c.PaletteKeys) != c.Palette)
								c.PaletteKeys = null; // keys of another palette: cannot remap with them
						}
						catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
					}
				}
				int sectionCount = r.ReadInt32();
				if (sectionCount != Grid.Count(tilesX, tilesY)) {
					problem = "made for another world size";
					return null;
				}
				int refCount = r.ReadInt32();
				if (refCount < 0 || refCount > sectionCount) {
					problem = "bad reference count";
					return null;
				}
				var raw = new Dictionary<int, Reference>();
				for (int k = 0; k < refCount; k++) {
					int index = r.ReadInt32();
					int length = r.ReadInt32();
					if (index < 0 || index >= sectionCount || length < 0 || length > data.Length) {
						problem = "bad reference entry";
						return null;
					}
					raw[index] = new Reference(r.ReadBytes(length));
				}
				c.Valid = new bool[sectionCount];
				for (int i = 0; i < sectionCount; i++) {
					if (!raw.TryGetValue(i, out var reference)) {
						c.Valid[i] = true;
						continue;
					}
					Grid.Bounds(i, tilesX, tilesY, out _, out _, out int w, out int h);
					try {
						SectionCodec.Decode(reference.Encoded, w, h);
						c.Valid[i] = true;
						c.Refs[i] = reference;
					}
					catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { }
				}
				int pendingSections = r.ReadInt32();
				if (pendingSections < 0 || pendingSections > sectionCount) {
					problem = "bad pending count";
					return null;
				}
				for (int k = 0; k < pendingSections; k++) {
					int index = r.ReadInt32(), n = r.ReadInt32();
					if (index < 0 || index >= sectionCount || n < 0 || n > MaxPending) {
						problem = "bad pending entry";
						return null;
					}
					Grid.Bounds(index, tilesX, tilesY, out _, out _, out int w, out int h);
					var section = new Dictionary<int, PendingChange>();
					for (int j = 0; j < n; j++) {
						int tile = r.ReadUInt16();
						var p = new PendingChange(r.ReadInt64(), r.ReadUInt16(), r.ReadByte());
						if (tile < w * h)
							section[tile] = p;
					}
					if (c.Valid[index] && section.Count > 0)
						c.Pending[index] = section;
				}
				return c;
			}
			catch (EndOfStreamException) {
				problem = "truncated";
				return null;
			}
		}

		/// <summary>
		/// Moves a side file to another palette by key, as the server does with the atlas: references and pending
		/// changes keep their content, and whatever belongs to removed content is dropped (a reference tile becomes
		/// unexplored, so it is seeded again). Needs <see cref="Contents.PaletteKeys"/>.
		/// </summary>
		public static void Remap(Contents c, string[] newKeys, ulong newHash, int tilesX, int tilesY,
			out int droppedTiles, out int droppedChanges)
		{
			ushort[] map = Palette.BuildRemap(c.PaletteKeys, newKeys);
			droppedTiles = droppedChanges = 0;
			foreach (int index in new List<int>(c.Refs.Keys)) {
				Grid.Bounds(index, tilesX, tilesY, out _, out _, out int w, out int h);
				var d = SectionCodec.Decode(c.Refs[index].Encoded, w, h); // Read kept only those that decode
				droppedTiles += Palette.RemapSection(d, map);
				c.Refs[index] = new Reference(SectionCodec.Encode(d));
			}
			foreach (var section in c.Pending.Values) {
				foreach (var (tile, p) in new List<KeyValuePair<int, PendingChange>>(section)) {
					ushort t = p.Type < map.Length ? map[p.Type] : (ushort)0;
					if (t == 0 && p.Type != 0) {
						section.Remove(tile);
						droppedChanges++;
					}
					else {
						section[tile] = p with { Type = t };
					}
				}
			}
			foreach (int index in new List<int>(c.Pending.Keys))
				if (c.Pending[index].Count == 0)
					c.Pending.Remove(index);
			c.Palette = newHash;
			c.PaletteKeys = newKeys;
		}
	}
}
