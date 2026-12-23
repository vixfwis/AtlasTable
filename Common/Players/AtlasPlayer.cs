using System;
using System.Collections.Generic;
using System.Linq;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Net;
using AtlasTable.Common.Sync;
using Terraria.ID;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AtlasTable.Common.Players;

/// <summary>
/// Remembers, per server atlas, what this character's map looked like at the last sync
/// (one hash per section) and which atlas revision it has seen. Saved with the player.
/// </summary>
public class AtlasPlayer : ModPlayer
{
	public sealed class Baseline
	{
		public Guid Atlas;
		public long Rev;
		public ulong[] Hashes;
		public long LastUsed;
	}

	private const int MaxBaselines = 16;
	/// <summary>
	/// Never changed in place, only replaced by a new dictionary: the game saves characters from a thread-pool
	/// thread (periodically in multiplayer, and on save and quit), which must never see it mid-change.
	/// </summary>
	private volatile Dictionary<Guid, Baseline> baselines = new();

	/// <summary>Main thread.</summary>
	public Baseline GetBaseline(Guid atlas, int sectionCount)
	{
		if (!baselines.TryGetValue(atlas, out var b) || b.Hashes.Length != sectionCount) {
			b = new Baseline { Atlas = atlas, Hashes = new ulong[sectionCount] };
			baselines = new Dictionary<Guid, Baseline>(baselines) { [atlas] = b };
		}
		b.LastUsed = DateTime.UtcNow.Ticks;
		return b;
	}

	public override void SaveData(TagCompound tag)
	{
		// A sync may still write single hashes meanwhile; a save catching some of them only causes one extra upload
		// or download of those sections.
		var list = baselines.Values
			.OrderByDescending(b => b.LastUsed)
			.Take(MaxBaselines)
			.Select(b => {
				var bytes = new byte[b.Hashes.Length * 8];
				Buffer.BlockCopy(b.Hashes, 0, bytes, 0, bytes.Length);
				return new TagCompound {
					["atlas"] = b.Atlas.ToString(),
					["rev"] = b.Rev,
					["used"] = b.LastUsed,
					["hashes"] = bytes,
				};
			})
			.ToList();
		tag["baselines"] = list;
	}

	public override void LoadData(TagCompound tag)
	{
		// Baselines are only a cache: if they are unreadable, start empty (one full re-upload)
		// instead of throwing, which would make tModLoader refuse to load the whole character.
		var read = new Dictionary<Guid, Baseline>();
		try {
			foreach (var t in tag.GetList<TagCompound>("baselines")) {
				if (!Guid.TryParse(t.GetString("atlas"), out var id))
					continue;
				byte[] bytes = t.GetByteArray("hashes");
				var hashes = new ulong[bytes.Length / 8];
				Buffer.BlockCopy(bytes, 0, hashes, 0, hashes.Length * 8);
				read[id] = new Baseline {
					Atlas = id, Rev = t.GetLong("rev"), LastUsed = t.GetLong("used"), Hashes = hashes,
				};
			}
		}
		catch (Exception e) {
			read.Clear();
			Mod.Logger.Warn("Atlas sync records in the player file are unreadable; starting fresh", e);
		}
		baselines = read;
	}

	public override void OnEnterWorld()
	{
		ClientSync.Reset();
		if (Main.netMode != NetmodeID.MultiplayerClient)
			return;
		MapRules.Prepare();
		ChangeWatcher.OnEnterWorld();
		Packets.Create(Msg.ClockRequest).Send();
	}

	public override void PlayerDisconnect()
	{
		if (Main.netMode == NetmodeID.Server)
			ServerSync.Drop(Player.whoAmI);
	}
}
