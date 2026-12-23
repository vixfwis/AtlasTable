using System.ComponentModel;
using Terraria.ModLoader;
using Terraria.ModLoader.Config;

namespace AtlasTable.Common.Configs;

public class AtlasClientConfig : ModConfig
{
	public override ConfigScope Mode => ConfigScope.ClientSide;

	/// <summary>Testing aid: logs every map change the change watch records (position, old -> new map entry).</summary>
	[DefaultValue(false)]
	public bool LogChanges;

	public static bool LogChangesEnabled => ModContent.GetInstance<AtlasClientConfig>()?.LogChanges ?? false;
}
