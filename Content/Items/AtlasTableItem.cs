using AtlasTable.Content.Tiles;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AtlasTable.Content.Items;

public class AtlasTableItem : ModItem
{
	public override void SetDefaults()
	{
		Item.DefaultToPlaceableTile(ModContent.TileType<AtlasTableTile>());
		Item.width = 32;
		Item.height = 26;
		Item.value = Item.sellPrice(silver: 20);
	}

	public override void AddRecipes()
	{
		CreateRecipe()
			.AddRecipeGroup(RecipeGroupID.Wood, 10)
			.AddIngredient(ItemID.Silk, 2)
			.AddIngredient(ItemID.Lens)
			.AddRecipeGroup(RecipeGroupID.IronBar, 2)
			.AddTile(TileID.Sawmill)
			.Register();
	}
}
