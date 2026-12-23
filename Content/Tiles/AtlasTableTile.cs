using AtlasTable.Content.Items;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameContent.ObjectInteractions;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace AtlasTable.Content.Tiles;

public class AtlasTableTile : ModTile
{
	public override void SetStaticDefaults()
	{
		Main.tileFrameImportant[Type] = true;
		Main.tileNoAttach[Type] = true;
		Main.tileLavaDeath[Type] = true;
		TileID.Sets.HasOutlines[Type] = true;      // uses AtlasTableTile_Highlight.png
		TileID.Sets.DisableSmartCursor[Type] = true;
		AddToArray(ref TileID.Sets.RoomNeeds.CountsAsTable);

		TileObjectData.newTile.CopyFrom(TileObjectData.Style3x2);
		TileObjectData.newTile.CoordinateHeights = [16, 18]; // legs sink 2px into the ground
		TileObjectData.addTile(Type);

		DustType = DustID.WoodFurniture;
		AddMapEntry(new Color(140, 100, 60), CreateMapEntryName());
	}

	public override bool HasSmartInteract(int i, int j, SmartInteractScanSettings settings) => true;

	public override void NumDust(int i, int j, bool fail, ref int num) => num = fail ? 1 : 3;

	public override void MouseOver(int i, int j)
	{
		Player player = Main.LocalPlayer;
		player.noThrow = 2;
		player.cursorItemIconEnabled = true;
		player.cursorItemIconID = ModContent.ItemType<AtlasTableItem>();
	}

	public override bool RightClick(int i, int j)
	{
		Common.Sync.ClientSync.Begin(i, j);
		return true;
	}
}
