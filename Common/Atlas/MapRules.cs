using System;
using System.Reflection;
using Terraria;
using Terraria.Map;

namespace AtlasTable.Common.Atlas;

/// <summary>
/// Mirrors how Terraria persists the local map (MapHelper.InternalSaveMap / LoadMapVersion2), so what we hash,
/// upload and apply survives a relog unchanged:
/// - tiles with Light &lt;= 18 are not saved at all, so they count as unexplored;
/// - sky tiles are saved without light and always reload at full brightness, so they count as 255;
/// - sky and underworld background tiles are saved without their type, which the loader recomputes from the row
///   as skyPosition + skyCount * y / worldSurface (the game itself uses 255 * y / worldSurface, so the type
///   usually differs after a reload) or as the underworld type below the surface;
/// - only 5 bits of paint are saved.
/// Without this, every relog changes section hashes and re-uploads everything.
/// Client only (the server never initializes MapHelper).
/// </summary>
public static class MapRules
{
	public const byte MinSavedLight = 19;
	private const byte SavedColorMask = 0x1F;

	private static bool initialized;
	private static int skyStart, skyEnd, hell;
	private static double worldSurface;

	public static void Unload() => initialized = false;

	/// <summary>
	/// Reads the map layout and the world's surface level on the main thread, so the worker can use these rules
	/// afterwards. Call once a world is loaded (the surface level differs per world).
	/// </summary>
	public static void Prepare()
	{
		SetLayout(GetPosition("skyPosition"), GetPosition("dirtPosition"), GetPosition("hellPosition"),
			Main.worldSurface);
	}

	/// <summary>Sets the map layout directly (tests; <see cref="Prepare"/> in the game).</summary>
	public static void SetLayout(int sky, int dirt, int hellPosition, double surface)
	{
		skyStart = sky;
		skyEnd = dirt;
		hell = hellPosition;
		if (skyStart <= 0 || skyEnd <= skyStart || hell < skyEnd)
			skyStart = skyEnd = hell = 0; // unknown layout: no background rules
		worldSurface = surface;
		initialized = true;
	}

	private static int GetPosition(string field)
	{
		var f = typeof(MapHelper).GetField(field, BindingFlags.NonPublic | BindingFlags.Static);
		return f?.GetValue(null) is ushort v ? v : 0;
	}

	private static void EnsureInit()
	{
		if (!initialized)
			SetLayout(GetPosition("skyPosition"), GetPosition("dirtPosition"), GetPosition("hellPosition"), 0);
	}

	public static bool IsSky(ushort type)
	{
		EnsureInit();
		return type >= skyStart && type < skyEnd;
	}

	/// <summary>
	/// Sky, cave background or underworld: a tile with no block, wall or liquid. Its exact type depends on depth
	/// and on nearby snow at the moment it was seen, so two background types never mean the world changed.
	/// </summary>
	public static bool IsBackground(ushort type)
	{
		EnsureInit();
		return skyEnd > 0 && type >= skyStart && type <= hell;
	}

	/// <summary>
	/// A shared tile's light as a download shows it: scaled to <paramref name="percent"/> so synced areas look like
	/// natural exploration rather than like the brightest view anyone had, but never so dim that the map would drop
	/// a tile the atlas knows.
	/// </summary>
	public static byte SharedLight(byte light, int percent)
	{
		if (light < MinSavedLight)
			return light;
		return (byte)Math.Clamp(light * percent / 100, MinSavedLight, byte.MaxValue);
	}

	/// <summary>The light this tile will have after the game saves and reloads the map (0 = not saved).</summary>
	public static byte Persisted(ushort type, byte light)
	{
		if (light < MinSavedLight || type == 0)
			return 0;
		return IsSky(type) ? byte.MaxValue : light;
	}

	/// <summary>The type this tile will have after the game saves and reloads the map, at row y.</summary>
	public static ushort PersistedType(ushort type, int y)
	{
		EnsureInit();
		bool recomputed = skyEnd > 0 && (type >= skyStart && type < skyEnd || type == hell);
		if (!recomputed)
			return type;
		if (y < worldSurface)
			return (ushort)(skyStart + (ushort)((skyEnd - skyStart) * (y / worldSurface)));
		return (ushort)hell;
	}

	public static byte PersistedColor(byte color) => (byte)(color & SavedColorMask);

	/// <summary>A map tile at row y as it will be after a save and reload; light 0 = not kept.</summary>
	public static void Persist(MapTile t, int y, out ushort type, out byte light, out byte color)
	{
		light = Persisted(t.Type, t.Light);
		if (light == 0) {
			type = 0;
			color = 0;
			return;
		}
		type = PersistedType(t.Type, y);
		color = PersistedColor(t.Color);
	}

	/// <summary>
	/// True if two explored tiles show the same thing in the world: same type and paint, or both background.
	/// </summary>
	public static bool SameContent(ushort typeA, byte colorA, ushort typeB, byte colorB)
	{
		if (IsBackground(typeA))
			return IsBackground(typeB);
		return typeA == typeB && colorA == colorB;
	}
}
