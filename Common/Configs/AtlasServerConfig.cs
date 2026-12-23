using System.ComponentModel;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace AtlasTable.Common.Configs;

public class AtlasServerConfig : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ServerSide;

	/// <summary>
	/// Shared map tiles are shown at this percent of the atlas's brightness. The atlas keeps the brightest view
	/// anyone had (often torch-lit); 70 % makes synced areas about as bright as a player's own exploration
	/// (measured on a played map: median 93 vs. 98).
	/// </summary>
	[Range(10, 100)]
	[DefaultValue(70)]
	[Slider]
	public int SharedBrightnessPercent;

	public static int BrightnessPercent =>
		System.Math.Clamp(ModContent.GetInstance<AtlasServerConfig>()?.SharedBrightnessPercent ?? 70, 10, 100);
}
