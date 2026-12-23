using System;
using System.Collections.Generic;
using System.IO;

namespace AtlasTable.Common.Atlas;

/// <summary>
/// Server-side merged map of one world. Sections are allocated lazily.
/// Mutated on the main thread; world saving may run on another thread, so every access
/// that touches section data goes through <see cref="Sync"/>.
/// </summary>
public sealed class AtlasStore
{
	public sealed class Section
	{
		public SectionData Data;   // null = nothing known yet
		public long Rev;           // store revision of the last change
		public byte[] Encoded;     // cached SectionCodec output, null if stale
		/// <summary>
		/// Tiles a player saw change, by local index: when that was last observed and the revision that
		/// wrote it. Null until the first change. Only changed tiles are listed, so it stays small.
		/// </summary>
		public Dictionary<int, ChangeRecord> Changes;
	}

	public readonly object Sync = new();
	public readonly int TilesX, TilesY, SectionCount;
	public readonly Section[] Sections;
	public Guid AtlasId { get; private set; }
	public long Rev { get; private set; }
	/// <summary>
	/// What each stored type means: the palette of the clients' mod set, then possibly keys only stored tiles still
	/// use (content of a mod that was removed; see <see cref="AcceptPalette"/>).
	/// </summary>
	public string[] PaletteKeys { get; private set; }
	/// <summary>Hash of the clients' palette: the start of <see cref="PaletteKeys"/> they were accepted from.</summary>
	public ulong PaletteHash { get; private set; }
	/// <summary>True once a client in this server session confirmed (or supplied) the palette.</summary>
	public bool PaletteVerified { get; private set; }

	public AtlasStore(int tilesX, int tilesY)
	{
		TilesX = tilesX;
		TilesY = tilesY;
		SectionCount = Grid.Count(tilesX, tilesY);
		Sections = new Section[SectionCount];
		for (int i = 0; i < SectionCount; i++)
			Sections[i] = new Section();
		AtlasId = Guid.NewGuid();
	}

	public void Bounds(int index, out int x0, out int y0, out int w, out int h) =>
		Grid.Bounds(index, TilesX, TilesY, out x0, out y0, out w, out h);

	/// <summary>
	/// Merges uploaded data (see <see cref="MergeLocked"/>). Returns the number of tiles improved.
	/// <paramref name="revBefore"/> and <paramref name="revAfter"/> are the section's revision around the merge.
	/// </summary>
	/// <param name="claims">Tiles the uploader saw change, with observation times (server clock ms), or null.</param>
	/// <param name="now">Server clock ms; later claim times are clamped to it.</param>
	/// <param name="differences">
	/// If not null, receives the tiles the uploader explored where the atlas holds other content after the merge.
	/// </param>
	public int Merge(int index, SectionData incoming, IReadOnlyList<TileChange> claims, long now,
		out long revBefore, out long revAfter, List<RefFix> differences = null)
	{
		lock (Sync) {
			var s = Sections[index];
			revBefore = s.Rev;
			int improved = MergeLocked(s, incoming, claims, now);
			revAfter = s.Rev;
			if (differences != null) {
				var d = s.Data;
				for (int i = 0; i < incoming.Light.Length; i++) {
					if (incoming.Light[i] == 0 || d.Light[i] == 0)
						continue;
					if (d.Type[i] != incoming.Type[i] || d.Color[i] != incoming.Color[i])
						differences.Add(new RefFix(i, d.Type[i], d.Color[i]));
				}
			}
			return improved;
		}
	}

	public int Merge(int index, SectionData incoming, out long revBefore, out long revAfter) =>
		Merge(index, incoming, null, 0, out revBefore, out revAfter);

	public int Merge(int index, SectionData incoming) => Merge(index, incoming, null, 0, out _, out _);

	/// <summary>
	/// Changed tiles of a section written after <paramref name="knownRev"/>, with their observation times,
	/// for a client that last synced at that revision. Any thread.
	/// </summary>
	public List<TileChange> ChangesSince(int index, long knownRev)
	{
		lock (Sync)
			return ChangesSinceLocked(Sections[index], knownRev);
	}

	private static List<TileChange> ChangesSinceLocked(Section s, long knownRev)
	{
		var list = new List<TileChange>();
		if (s.Changes == null)
			return list;
		foreach (var (i, c) in s.Changes)
			if (c.Rev > knownRev)
				list.Add(new TileChange(i, c.Time));
		return list;
	}

	/// <summary>
	/// Whether a client needs a section at the end of its sync.
	/// </summary>
	/// <param name="sectionRev">The section's current revision.</param>
	/// <param name="knownRev">The store revision the client had after its previous sync.</param>
	/// <param name="merged">This sync's merges into the section, if it uploaded it.</param>
	public static bool ShouldSend(long sectionRev, long knownRev, MergeSpan? merged)
	{
		if (merged is not { } m)
			return sectionRev > knownRev;
		// Uploaded by this client: everything up to RevBefore it already had if RevBefore <= knownRev, and the
		// changes from RevBefore to RevAfter are its own. Send only if someone else merged after this sync did,
		// or the section held changes the client had not seen yet.
		return sectionRev != m.RevAfter || m.RevBefore > knownRev;
	}

	/// <summary>
	/// Merges one upload; bumps the section revision if anything improved. Caller holds the lock.
	/// - Claimed tiles (seen changed by the uploader): the latest observation wins. A claim newer than the
	///   tile's change record replaces the tile whatever its brightness (keeping the brighter light, which only
	///   says how well the spot was seen); an older claim is ignored.
	/// - Other tiles: the brighter tile wins, except that a tile with a change record only takes a brighter copy
	///   of the same content: an unclaimed different tile is an older view or an unverified change.
	/// </summary>
	private int MergeLocked(Section s, SectionData incoming, IReadOnlyList<TileChange> claims, long now)
	{
		var d = s.Data ??= new SectionData(incoming.W, incoming.H);
		long rev = Rev + 1; // the revision this merge will have if it improves anything
		int improved = 0;
		HashSet<int> claimed = null;
		if (claims != null && claims.Count > 0) {
			claimed = new HashSet<int>();
			foreach (var claim in claims) {
				int i = claim.Index;
				if (i < 0 || i >= d.Light.Length || !claimed.Add(i))
					continue;
				byte l = incoming.Light[i];
				if (l < MapRules.MinSavedLight || incoming.Type[i] == 0)
					continue;
				long time = Math.Min(claim.Time, now);
				s.Changes ??= new Dictionary<int, ChangeRecord>();
				bool known = s.Changes.TryGetValue(i, out var record);
				if (known && time <= record.Time)
					continue; // an older observation than the one the atlas has
				bool same = d.Light[i] != 0 && d.Type[i] == incoming.Type[i] && d.Color[i] == incoming.Color[i];
				if (same && l <= d.Light[i]) {
					s.Changes[i] = new ChangeRecord(time, known ? record.Rev : 0); // seen again, nothing new
					continue;
				}
				d.Type[i] = incoming.Type[i];
				d.Color[i] = incoming.Color[i];
				d.Light[i] = Math.Max(l, d.Light[i]);
				s.Changes[i] = new ChangeRecord(time, rev);
				improved++;
			}
		}
		for (int i = 0; i < incoming.Light.Length; i++) {
			byte l = incoming.Light[i];
			if (l < MapRules.MinSavedLight || l <= d.Light[i] || incoming.Type[i] == 0)
				continue;
			if (claimed != null && claimed.Contains(i))
				continue;
			bool sameContent = d.Type[i] == incoming.Type[i] && d.Color[i] == incoming.Color[i];
			if (!sameContent && s.Changes != null && s.Changes.ContainsKey(i))
				continue;
			d.Light[i] = l;
			d.Type[i] = incoming.Type[i];
			d.Color[i] = incoming.Color[i];
			improved++;
		}
		if (improved > 0) {
			Rev = rev;
			s.Rev = rev;
			s.Encoded = null;
		}
		return improved;
	}

	/// <summary>
	/// Called when a client reports its palette (<paramref name="hash"/> must be computed from
	/// <paramref name="keys"/> by the caller). If the mod set changed, stored data is remapped by key. Nothing is
	/// dropped: keys that stored tiles use and the new palette lacks (content of a removed mod) are kept after the
	/// client's entries, so those tiles come back if the mod does. Clients ignore types past their own palette.
	/// </summary>
	/// <returns>False, with nothing changed, if the kept keys would not fit in a palette.</returns>
	public bool AcceptPalette(string[] keys, ulong hash)
	{
		lock (Sync) {
			if (PaletteKeys == null) {
				PaletteKeys = keys;
			}
			else if (PaletteHash != hash) {
				string[] extended = Palette.Extend(keys, PaletteKeys, UsedTypesLocked());
				if (extended == null) {
					AtlasTable.Instance?.Logger.Warn(
						"Palette refused: the stored map content would not fit next to it in one palette");
					return false;
				}
				ushort[] map = Palette.BuildRemap(PaletteKeys, extended);
				int dropped = 0;
				foreach (var s in Sections) {
					if (s.Data == null)
						continue;
					dropped += Palette.RemapSection(s.Data, map);
					s.Encoded = null;
				}
				AtlasTable.Instance?.Logger.Info(
					$"Mod set changed: remapped atlas palette ({extended.Length - keys.Length} entries of " +
					$"content no longer loaded kept for later, {dropped} tiles dropped)");
				PaletteKeys = extended;
			}
			// Same hash: the stored palette starts with these keys already; any kept entries stay.
			PaletteHash = hash;
			PaletteVerified = true;
			return true;
		}
	}

	/// <summary>Which stored types some explored tile uses, by index into <see cref="PaletteKeys"/>.</summary>
	private bool[] UsedTypesLocked()
	{
		var used = new bool[PaletteKeys.Length];
		foreach (var s in Sections) {
			var d = s.Data;
			if (d == null)
				continue;
			for (int i = 0; i < d.Light.Length; i++)
				if (d.Light[i] != 0 && d.Type[i] < used.Length)
					used[d.Type[i]] = true;
		}
		return used;
	}

	/// <summary>Marks the stored palette as valid when a client reports the same hash.</summary>
	public bool TryVerifyPalette(ulong clientHash)
	{
		lock (Sync) {
			if (PaletteKeys != null && PaletteHash == clientHash)
				PaletteVerified = true;
			return PaletteVerified && PaletteHash == clientHash;
		}
	}

	/// <summary>
	/// Returns a section's encoded bytes, encoding and caching them if the cache is stale. Any thread: the lock
	/// is held only to copy the data and to store the result, never while encoding.
	/// </summary>
	/// <param name="wasCached">True if the bytes came straight from the cache.</param>
	/// <returns>The encoded section, or null if nothing is known about it.</returns>
	public byte[] EnsureEncoded(int index, out bool wasCached) => EnsureEncoded(index, -1, out wasCached, out _);

	/// <summary>
	/// <see cref="EnsureEncoded(int, out bool)"/>, plus the section's changes since <paramref name="knownRev"/>
	/// (see <see cref="ChangesSince"/>) taken under the same lock, so they describe exactly the encoded content: a
	/// merge in between would otherwise send a change record with older content, which the client forces onto its
	/// map. A negative <paramref name="knownRev"/> skips the changes (null).
	/// </summary>
	public byte[] EnsureEncoded(int index, long knownRev, out bool wasCached, out List<TileChange> changes)
	{
		SectionData snapshot;
		long rev;
		lock (Sync) {
			var s = Sections[index];
			changes = knownRev >= 0 ? ChangesSinceLocked(s, knownRev) : null;
			wasCached = s.Encoded != null;
			if (s.Encoded != null || s.Data == null)
				return s.Encoded;
			snapshot = s.Data.Clone();
			rev = s.Rev;
		}
		byte[] encoded = SectionCodec.Encode(snapshot);
		CacheEncoded(index, rev, encoded);
		return encoded;
	}

	// ---------------------------------------------------------------- persistence
	private static readonly byte[] Magic = "ATLS"u8.ToArray();
	private const int FileVersion = 1;

	/// <summary>
	/// Writes the atlas to <paramref name="path"/> (via a temp file). The lock is held only to collect values and
	/// cached bytes; sections without cached bytes are encoded and the file is written outside it.
	/// </summary>
	public void Save(string path)
	{
		Guid atlasId;
		long rev;
		string[] paletteKeys;
		ulong paletteHash;
		var entries = new List<(int index, long rev, byte[] encoded, SectionData snapshot)>();
		var changeLists = new List<(int index, KeyValuePair<int, ChangeRecord>[] records)>();
		lock (Sync) {
			atlasId = AtlasId;
			rev = Rev;
			paletteKeys = PaletteKeys;
			paletteHash = PaletteHash;
			for (int i = 0; i < Sections.Length; i++) {
				var s = Sections[i];
				if (s.Data != null)
					entries.Add((i, s.Rev, s.Encoded, s.Encoded == null ? s.Data.Clone() : null));
				if (s.Changes is { Count: > 0 })
					changeLists.Add((i, [.. s.Changes]));
			}
		}

		byte[] palette = paletteKeys != null ? Palette.Serialize(paletteKeys) : Array.Empty<byte>();
		string tmp = path + ".tmp";
		using (var fs = File.Create(tmp))
		using (var bw = new BinaryWriter(fs)) {
			bw.Write(Magic);
			bw.Write(FileVersion);
			bw.Write(atlasId.ToByteArray());
			bw.Write(rev);
			bw.Write(TilesX);
			bw.Write(TilesY);
			bw.Write(paletteHash);
			bw.Write(palette.Length);
			bw.Write(palette);
			bw.Write(entries.Count);
			foreach (var (index, sectionRev, cached, snapshot) in entries) {
				byte[] encoded = cached ?? SectionCodec.Encode(snapshot);
				if (cached == null)
					CacheEncoded(index, sectionRev, encoded);
				bw.Write(index);
				bw.Write(sectionRev);
				bw.Write(encoded.Length);
				bw.Write(encoded);
			}
			bw.Write(changeLists.Count);
			foreach (var (index, records) in changeLists) {
				bw.Write(index);
				bw.Write(records.Length);
				foreach (var (i, c) in records) {
					bw.Write((ushort)i);
					bw.Write(c.Time);
					bw.Write(c.Rev);
				}
			}
			// On disk before the rename, so a power loss leaves the old atlas or the new one, never a torn file.
			bw.Flush();
			fs.Flush(flushToDisk: true);
		}
		File.Move(tmp, path, overwrite: true);
	}

	/// <summary>Caches encoded bytes only if the section has not changed since they were made.</summary>
	private void CacheEncoded(int index, long rev, byte[] encoded)
	{
		lock (Sync) {
			var s = Sections[index];
			if (s.Rev == rev && s.Encoded == null)
				s.Encoded = encoded;
		}
	}

	/// <summary>
	/// Loads a saved atlas; returns null if there is no file. A damaged or foreign file (bad header or palette,
	/// another world size) throws <see cref="InvalidDataException"/> or <see cref="EndOfStreamException"/>; any
	/// other exception means the file could not be read, not that it is bad.
	/// </summary>
	public static AtlasStore Load(string path, int tilesX, int tilesY)
	{
		if (!File.Exists(path))
			return null;
		using var fs = File.OpenRead(path);
		using var br = new BinaryReader(fs);
		if (!br.ReadBytes(4).AsSpan().SequenceEqual(Magic) || br.ReadInt32() != FileVersion)
			throw new InvalidDataException("Not an atlas file or unsupported version");
		var id = new Guid(ReadExactly(br, 16));
		long rev = br.ReadInt64();
		if (br.ReadInt32() != tilesX || br.ReadInt32() != tilesY)
			throw new InvalidDataException("Atlas was saved for a different world size");
		if (rev < 0)
			throw new InvalidDataException("Bad atlas revision");
		var store = new AtlasStore(tilesX, tilesY) { AtlasId = id, Rev = rev };
		ulong paletteHash = br.ReadUInt64();
		int paletteLen = br.ReadInt32();
		if (paletteLen < 0 || paletteLen > fs.Length - fs.Position)
			throw new InvalidDataException("Bad palette length");
		if (paletteLen > 0) {
			try {
				store.PaletteKeys = Palette.Deserialize(ReadExactly(br, paletteLen));
			}
			catch (FormatException e) { // a damaged string length inside the palette
				throw new InvalidDataException("Damaged palette: " + e.Message, e);
			}
			store.PaletteHash = paletteHash;
		}
		// The header and palette must be intact (without them tile types mean nothing), but damaged
		// sections are skipped one by one: the atlas is the only copy of the shared map.
		int count = br.ReadInt32(), skipped = 0;
		bool truncated = false;
		for (int k = 0; k < count; k++) {
			int index, length;
			long srev;
			byte[] enc;
			try {
				index = br.ReadInt32();
				srev = br.ReadInt64();
				length = br.ReadInt32();
				if (length < 0 || length > fs.Length - fs.Position)
					throw new EndOfStreamException();
				enc = br.ReadBytes(length);
			}
			catch (EndOfStreamException) {
				skipped += count - k;
				truncated = true;
				break; // truncated file: keep what was read
			}
			if (index < 0 || index >= store.SectionCount || store.Sections[index].Data != null) {
				skipped++;
				continue;
			}
			store.Bounds(index, out _, out _, out int w, out int h);
			try {
				var s = store.Sections[index];
				s.Data = SectionCodec.Decode(enc, w, h);
				s.Rev = srev;
				s.Encoded = enc;
			}
			catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
				skipped++;
			}
		}
		if (skipped > 0)
			AtlasTable.Instance?.Logger.Warn($"Atlas {path}: skipped {skipped} damaged section(s), kept the rest");
		if (!truncated && fs.Position < fs.Length && !LoadChanges(br, store))
			AtlasTable.Instance?.Logger.Warn($"Atlas {path}: change records damaged, dropped");
		return store;
	}

	/// <summary>
	/// Reads the change records. They only protect newer changes from older views, so if anything is wrong they
	/// are all dropped and the sections are kept.
	/// </summary>
	private static bool LoadChanges(BinaryReader br, AtlasStore store)
	{
		var read = new Dictionary<int, Dictionary<int, ChangeRecord>>();
		try {
			int lists = br.ReadInt32();
			if (lists < 0 || lists > store.SectionCount)
				return false;
			for (int k = 0; k < lists; k++) {
				int index = br.ReadInt32(), n = br.ReadInt32();
				if (index < 0 || index >= store.SectionCount || store.Sections[index].Data == null)
					return false;
				int tiles = store.Sections[index].Data.Light.Length;
				if (n < 0 || n > tiles || read.ContainsKey(index))
					return false;
				var changes = new Dictionary<int, ChangeRecord>(n);
				for (int j = 0; j < n; j++) {
					int i = br.ReadUInt16();
					long time = br.ReadInt64(), rev = br.ReadInt64();
					if (i >= tiles || rev < 0 || rev > store.Rev)
						return false;
					changes[i] = new ChangeRecord(time, rev);
				}
				read[index] = changes;
			}
		}
		catch (EndOfStreamException) {
			return false;
		}
		foreach (var (index, changes) in read)
			store.Sections[index].Changes = changes;
		return true;
	}

	private static byte[] ReadExactly(BinaryReader br, int count)
	{
		byte[] bytes = br.ReadBytes(count);
		if (bytes.Length != count)
			throw new EndOfStreamException();
		return bytes;
	}

	// ---------------------------------------------------------------- revisions handed out
	// Clients keep the atlas id and revision of their last sync in the player file, with the hashes of the
	// sections they uploaded, and never upload an unchanged section again. The atlas only reaches disk when the
	// world is saved, so after a crash (or a restored backup) the file can be older than what clients were told,
	// and what they uploaded since would be lost for good. A small record of the highest revision handed out is
	// written (flushed to disk) before a sync sends anything back; an atlas loaded older than that record takes a
	// new id, which every client treats as a new atlas: one full upload and download, and nothing is lost.

	private static readonly byte[] IssuedMagic = "ATIS"u8.ToArray();
	private const int IssuedLength = 4 + 16 + 8 + 8;

	/// <summary>Where the record of revisions handed out is kept; null = not kept (tests).</summary>
	public string IssuedPath { get; set; }

	private readonly object issuedSync = new();
	private Guid issuedAtlas;
	private long issuedRev = -1;

	/// <summary>
	/// Makes sure the record says clients may know revision <paramref name="rev"/> of this atlas. Call before telling
	/// a client of it, or sending it anything merged up to it. Any thread; writes only when the record grows.
	/// </summary>
	/// <returns>False if the record could not be written: the sync must not go on.</returns>
	public bool MarkIssued(long rev, out string error)
	{
		error = null;
		string path = IssuedPath;
		if (path == null)
			return true;
		lock (issuedSync) {
			Guid atlas = AtlasId;
			if (atlas == issuedAtlas && rev <= issuedRev)
				return true;
			try {
				var data = new byte[IssuedLength];
				IssuedMagic.CopyTo(data, 0);
				atlas.ToByteArray().CopyTo(data, 4);
				BitConverter.TryWriteBytes(data.AsSpan(20), rev);
				BitConverter.TryWriteBytes(data.AsSpan(28), IssuedChecksum(data));
				string tmp = path + ".tmp";
				using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
					fs.Write(data);
					fs.Flush(flushToDisk: true);
				}
				File.Move(tmp, path, overwrite: true);
			}
			catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
				error = e.Message;
				return false;
			}
			issuedAtlas = atlas;
			issuedRev = rev;
			return true;
		}
	}

	private static ulong IssuedChecksum(byte[] data)
	{
		var h = Fnv1a64.Create();
		foreach (byte b in data.AsSpan(0, IssuedLength - 8))
			h.Add(b);
		return h.Value;
	}

	/// <summary>
	/// Call once after loading: compares the atlas with the record of revisions handed out. If clients were told of
	/// a newer state than the file holds, or the record is unreadable, the atlas takes a new id.
	/// </summary>
	/// <returns>Why the atlas took a new id, or null if it kept its own.</returns>
	public string CheckIssued(string issuedPath)
	{
		IssuedPath = issuedPath;
		string why = null;
		try {
			if (!File.Exists(issuedPath))
				return null; // nothing handed out since the record was introduced
			byte[] data = File.ReadAllBytes(issuedPath);
			if (data.Length != IssuedLength || !data.AsSpan(0, 4).SequenceEqual(IssuedMagic)
				|| BitConverter.ToUInt64(data, 28) != IssuedChecksum(data))
				throw new InvalidDataException("damaged");
			var atlas = new Guid(data.AsSpan(4, 16));
			long rev = BitConverter.ToInt64(data, 20);
			if (atlas != AtlasId)
				why = $"players last synced with atlas {atlas}, which this file is not";
			else if (rev > Rev)
				why = $"players were sent revision {rev}, the file only has {Rev}";
			else
				lock (issuedSync) {
					issuedAtlas = atlas;
					issuedRev = rev;
				}
		}
		catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) {
			why = $"the record of synced revisions is unreadable ({e.Message})";
		}
		if (why != null)
			AtlasId = Guid.NewGuid();
		return why;
	}
}

/// <summary>A section's revision before a sync's first merge into it and after its last one.</summary>
public record struct MergeSpan(long RevBefore, long RevAfter);

/// <summary>When a changed tile was last observed (server clock ms) and the revision that wrote it.</summary>
public readonly record struct ChangeRecord(long Time, long Rev);
