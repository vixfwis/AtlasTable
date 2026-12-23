using System;
using System.Collections.Generic;
using Terraria;
using Terraria.Map;

namespace AtlasTable.Common.Atlas;

/// <summary>Read/write access to map tiles by world coordinates.</summary>
public interface ITileGrid
{
	MapTile Get(int x, int y);
	void Set(int x, int y, MapTile tile);
}

/// <summary>The local client map. Main thread only.</summary>
public readonly struct LiveMap : ITileGrid
{
	public MapTile Get(int x, int y) => Main.Map[x, y];

	public void Set(int x, int y, MapTile tile) => Main.Map.SetTile(x, y, ref tile);
}

public static class MapMerge
{
	/// <summary>
	/// Writes a downloaded section into the map in one pass and hashes the result as it goes, so the new baseline
	/// needs no second pass. Per tile:
	/// - a tile in <paramref name="changes"/> (changed in the world after this client's last sync) is written
	///   whatever its brightness, unless the player saw that tile change later themselves;
	/// - a tile with an own pending change is kept (it is newer than anything brightness can tell);
	/// - otherwise the shared tile replaces the local one only if it is brighter after the brightness scaling and
	///   the map save rules.
	/// <para>Generic over a struct grid so the JIT compiles a specialized copy: no interface calls in the game.</para>
	/// </summary>
	/// <param name="brightnessPercent">Shared light is shown at this percent (see <see cref="MapRules.SharedLight"/>).
	/// </param>
	/// <param name="lookupCount">Number of map color entries; larger types are ignored.</param>
	/// <param name="changes">Changed tiles with their times (section-local index), or null.</param>
	/// <param name="pending">The player's own unsynced changes in this section (local index), or null.</param>
	/// <param name="result">
	/// If not null, receives the change-watch reference: the section after the write (saved form), but with the
	/// shared content wherever the shared section has a tile, so a local tile the atlas does not have counts as a
	/// change once the player sees it again.
	/// </param>
	/// <param name="hash">Hash of the map section after the write (what the player file stores).</param>
	/// <param name="hashBefore">Hash of the map section before the write, to tell whether it changed since a scan.
	/// </param>
	/// <returns>Tiles changed.</returns>
	public static int Apply<TGrid>(TGrid grid, SectionData d, int x0, int y0, int brightnessPercent, int lookupCount,
		IReadOnlyDictionary<int, long> changes, IReadOnlyDictionary<int, PendingChange> pending,
		SectionData result, out ulong hash, out ulong hashBefore) where TGrid : struct, ITileGrid
	{
		var sectionHash = SectionHash.Create();
		var beforeHash = SectionHash.Create();
		int changed = 0;
		for (int x = 0; x < d.W; x++) {
			for (int y = 0; y < d.H; y++) {
				int i = x * d.H + y;
				MapTile local = grid.Get(x0 + x, y0 + y);
				MapRules.Persist(local, y0 + y, out ushort outType, out byte outLight, out byte outColor);
				beforeHash.Add(i, outType, outLight, outColor);

				ushort type = d.Type[i];
				bool shared = type != 0 && type < lookupCount && d.Light[i] >= MapRules.MinSavedLight;
				if (shared) {
					// Scale first, then the save rules: sky always ends up full bright, very dim tiles are never kept.
					byte light = MapRules.Persisted(type, MapRules.SharedLight(d.Light[i], brightnessPercent));
					byte color = MapRules.PersistedColor(d.Color[i]);
					bool own = pending != null && pending.ContainsKey(i);
					bool forced = changes != null && changes.TryGetValue(i, out long when)
						&& !(own && pending[i].Time > when);
					bool write;
					if (forced) {
						light = Math.Max(light, outLight);
						write = light != 0 && (light != outLight || type != outType || color != outColor);
					}
					else {
						write = !own && light > outLight;
					}
					if (write) {
						grid.Set(x0 + x, y0 + y, MapTile.Create(type, light, color));
						outType = type;
						outLight = light;
						outColor = color;
						changed++;
					}
				}
				sectionHash.Add(i, outType, outLight, outColor);
				if (result != null) {
					bool atlasContent = shared && outLight != 0;
					result.Type[i] = atlasContent ? type : outType;
					result.Light[i] = outLight;
					result.Color[i] = atlasContent ? MapRules.PersistedColor(d.Color[i]) : outColor;
				}
			}
		}
		hash = sectionHash.Value;
		hashBefore = beforeHash.Value;
		return changed;
	}
}
