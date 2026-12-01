using AAEmu.Commons.Network;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Network.Login;

namespace AAEmu.Game.Core.Packets.L2G;

public class LGSessionCheckResultPacket() : LoginPacket(LGOffsets.LGSessionCheckResultPacket)
{
    internal static SessionCheckResult ReadBody(PacketStream stream)
    {
        if (stream.LeftBytes != 13)
            throw new InvalidDataException("Session check result must contain exactly 13 bytes.");
        var requestId = stream.ReadUInt64();
        var accountId = stream.ReadUInt32();
        var status = (SessionCheckStatus)stream.ReadByte();
        if (requestId == 0 || accountId == 0 || !Enum.IsDefined(status) || stream.Pos != stream.Count)
            throw new InvalidDataException("Invalid session check result.");
        return new SessionCheckResult(requestId, accountId, status);
    }

    public override void Read(PacketStream stream)
        => SessionCheckManager.Instance.CompleteRequest(ReadBody(stream));
}
