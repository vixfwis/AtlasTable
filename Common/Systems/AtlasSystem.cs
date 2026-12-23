using System;
using System.IO;
using AtlasTable.Common.Atlas;
using AtlasTable.Common.Sync;
using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace AtlasTable.Common.Systems;

/// <summary>
/// Owns the server atlas lifetime (load/save next to the world file) and pumps the sync pipeline every tick.
/// </summary>
public class AtlasSystem : ModSystem
{
	private const double WorkerBudgetMs = 3.0;

	private static string AtlasPath => Path.ChangeExtension(Main.worldPathName, ".atlas");

	/// <summary>Record of the highest atlas revision players were told of (see AtlasStore.MarkIssued).</summary>
	private static string IssuedPath => AtlasPath + ".synced";

	/// <summary>
	/// SubworldLibrary runs subworlds in child server processes started with "-subworld";
	/// the atlas lives only in the main server.
	/// </summary>
	public static readonly bool IsSubworldServer = Array.Exists(
		Environment.GetCommandLineArgs(), a => a.Equals("-subworld", StringComparison.OrdinalIgnoreCase));

	public override void Load() => Worker.Start();

	public override void Unload()
	{
		Worker.Stop();
		Palette.Unload();
		MapRules.Unload();
		ServerSync.Store = null;
	}

	public override void OnWorldLoad()
	{
		Worker.Reset();
		ServerSync.Reset();
		ClientSync.Reset();
		if (!Main.dedServ || IsSubworldServer)
			return;
		// An exception escaping here would fail the world load: the atlas is never worth that.
		try {
			ServerSync.Store = OpenAtlas();
		}
		catch (Exception e) {
			ServerSync.Store = null;
			Mod.Logger.Error("Could not open the atlas; shared maps are off until the server restarts", e);
		}
	}

	/// <summary>
	/// Loads the atlas, or starts a new one if there is none or the file is damaged (it is moved aside first).
	/// Returns null, which turns shared maps off for this session, whenever starting new could overwrite a file
	/// that may still be good: it could not be read (locked, no permission) or could not be moved aside.
	/// </summary>
	private AtlasStore OpenAtlas()
	{
		string path = AtlasPath;
		if (string.IsNullOrEmpty(path)) {
			Mod.Logger.Warn("No world path; shared maps are off");
			return null;
		}
		AtlasStore store;
		try {
			store = AtlasStore.Load(path, Main.maxTilesX, Main.maxTilesY);
		}
		catch (Exception e) when (e is InvalidDataException or EndOfStreamException) {
			string bad = $"{path}.{DateTime.Now:yyyyMMdd-HHmmss}.bad";
			try {
				File.Move(path, bad);
			}
			catch (Exception moveError) {
				Mod.Logger.Error($"Atlas {path} is damaged ({e.Message}) and could not be moved aside " +
					$"({moveError.Message}). Shared maps are off until it is moved or deleted.");
				return null;
			}
			Mod.Logger.Error($"Atlas {path} is damaged ({e.Message}); kept as {bad}, starting a new one");
			store = null;
		}
		catch (Exception e) {
			Mod.Logger.Error($"Could not read atlas {path}. Shared maps are off for this session so the file is " +
				"not overwritten; fix the cause and restart the server.", e);
			return null;
		}

		if (store != null) {
			Mod.Logger.Info($"Loaded atlas {store.AtlasId} (rev {store.Rev}) from {path}");
			string reissued = store.CheckIssued(IssuedPath);
			if (reissued != null)
				Mod.Logger.Warn($"Atlas file is older than what players synced ({reissued}): it now goes by id " +
					$"{store.AtlasId}, so every player uploads and downloads in full at their next sync");
			return store;
		}
		store = new AtlasStore(Main.maxTilesX, Main.maxTilesY) { IssuedPath = IssuedPath };
		Mod.Logger.Info($"Created new atlas {store.AtlasId} for {Main.maxTilesX}x{Main.maxTilesY} world; " +
			$"will save to {path}");
		return store;
	}

	public override void OnWorldUnload()
	{
		if (!Main.dedServ)
			ChangeWatcher.OnLeaveWorld();
		ServerClock.Reset();
		Worker.Reset();
		ServerSync.Reset();
		ClientSync.Reset();
		ServerSync.Store = null;
	}

	// Called whenever the world is saved; the atlas goes into its own file, not the .twld.
	public override void SaveWorldData(TagCompound tag)
	{
		var store = ServerSync.Store;
		if (!Main.dedServ || IsSubworldServer)
			return;
		if (store == null || string.IsNullOrEmpty(Main.worldPathName)) {
			string storeState = store == null ? "null" : "ok";
			Mod.Logger.Warn($"Atlas not saved: store={storeState}, worldPath='{Main.worldPathName}'");
			return;
		}
		try {
			long t0 = Timing.Start();
			store.Save(AtlasPath);
			string took = Timing.Enabled ? $" in {Timing.Stop(t0):F0} ms" : "";
			Mod.Logger.Info($"Saved atlas (rev {store.Rev}) to {AtlasPath}{took}");
		}
		catch (Exception e) {
			Mod.Logger.Error("Failed to save atlas", e);
		}
	}

	// tModLoader requires SaveWorldData and LoadWorldData to be overridden together.
	// Nothing is stored in the .twld; the atlas file is read in OnWorldLoad.
	public override void LoadWorldData(TagCompound tag)
	{
	}

	public override void PostUpdateEverything()
	{
		long t0 = Timing.Start();
		Worker.Drain(WorkerBudgetMs);
		if (Main.dedServ)
			ServerSync.Update();
		else if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient) {
			ClientSync.Update();
			ChangeWatcher.Update(ClientSync.Busy);
		}
		Timing.RecordFrame(t0);
	}
}
