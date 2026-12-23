using System;
using System.IO;
using AtlasTable.Common.Net;
using AtlasTable.Common.Sync;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace AtlasTable;

public class AtlasTable : Mod
{
	public static AtlasTable Instance { get; private set; }

	public override void Load() => Instance = this;

	public override void Unload() => Instance = null;

	public override void HandlePacket(BinaryReader reader, int whoAmI)
	{
		var msg = (Msg)reader.ReadByte();
		try {
			if (Main.netMode == NetmodeID.Server)
				ServerSync.Handle(msg, reader, whoAmI);
			else
				ClientSync.Handle(msg, reader);
		}
		catch (Exception e) {
			// Malformed data is expected from bad clients; anything else is a bug worth a stack trace.
			if (e is InvalidDataException or EndOfStreamException)
				Logger.Warn($"Dropped malformed {msg} packet from {whoAmI}: {e.Message}");
			else
				Logger.Error($"Failed to handle {msg} packet from {whoAmI}", e);
			if (Main.netMode == NetmodeID.Server)
				ServerSync.Drop(whoAmI);
			else
				ClientSync.Reset();
		}
	}
}
