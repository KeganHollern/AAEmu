using AAEmu.Commons.Network;
using AAEmu.Game.Core.Network.Login;

namespace AAEmu.Game.Core.Packets.G2L;

public class GLSessionCheckPacket(ulong requestId, uint accountId) : LoginPacket(GLOffsets.GLSessionCheckPacket)
{
    public override PacketStream Write(PacketStream stream)
    {
        if (requestId == 0 || accountId == 0)
            throw new InvalidDataException("Invalid session check request.");
        stream.Write(requestId);
        stream.Write(accountId);
        return stream;
    }
}
