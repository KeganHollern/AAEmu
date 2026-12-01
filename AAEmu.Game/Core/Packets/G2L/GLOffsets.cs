namespace AAEmu.Game.Core.Packets.G2L;

public static class GLOffsets
{
    // All opcodes here are updated for version client_12_r208022
    public const ushort GLRegisterGameServerPacket = 0x000;
    public const ushort GLPlayerEnterPacket = 0x001;
    public const ushort GLPlayerReconnectPacket = 0x002;
    public const ushort GLRequestInfoPacket = 0x003;
    public const ushort GLGameServerLoadPacket = 0x004;
    // Cluster-private Login/Game extension, not an r208022 client opcode.
    public const ushort GLModerationRequestPacket = 0x005;
    public const ushort GLSessionCheckPacket = 0x007;
}
