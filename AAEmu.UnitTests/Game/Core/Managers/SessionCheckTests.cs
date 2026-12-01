using System.Net;
using System.Net.Sockets;
using System.Reflection;

using AAEmu.Commons.Network;
using AAEmu.Commons.Network.Core;
using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Network.Game;
using AAEmu.Game.Core.Packets.C2G;
using AAEmu.Game.Core.Packets.G2L;
using AAEmu.Game.Core.Packets.L2G;
using AAEmu.Game.Models.StaticValues;
using AAEmu.UnitTests.Utils.Mocks;

namespace AAEmu.UnitTests.Game.Core.Managers;

[NotInParallel]
public sealed class SessionCheckTests
{
    private readonly List<(FieldInfo Field, object Previous)> _singletons = [];

    [After(Test)]
    public void TearDown()
    {
        foreach (var (field, previous) in _singletons.AsEnumerable().Reverse())
            field.SetValue(null, previous);
        _singletons.Clear();
    }

    [Test]
    public async Task WireFormat_MatchesLoginGoGoldenFixtures()
    {
        // Matches server/internal/login/gameproto/session_check_test.go:
        // RequestID = 0x0102030405060708, AccountID = 0x11223344
        var requestPacket = new GLSessionCheckPacket(0x0102030405060708UL, 0x11223344U);
        var stream = new PacketStream();
        requestPacket.Write(stream);
        var expectedRequest = Convert.FromHexString("080706050403020144332211");
        await Assert.That(stream.GetBytes()).IsEquivalentTo(expectedRequest);

        // Result: RequestID = 0x0102030405060708, AccountID = 0x11223344, Status = Denied (1)
        var resultBytes = Convert.FromHexString("08070605040302014433221101");
        var result = LGSessionCheckResultPacket.ReadBody(new PacketStream(resultBytes));
        await Assert.That(result.RequestId).IsEqualTo(0x0102030405060708UL);
        await Assert.That(result.AccountId).IsEqualTo(0x11223344U);
        await Assert.That(result.Status).IsEqualTo(SessionCheckStatus.Denied);
    }

    [Test]
    [Arguments(0)]
    [Arguments(12)]
    [Arguments(14)]
    public async Task ResultPacket_RejectsWrongBodyLength(int length)
    {
        var bytes = new byte[length];
        await Assert.That(() => LGSessionCheckResultPacket.ReadBody(new PacketStream(bytes)))
            .Throws<InvalidDataException>();
    }

    [Test]
    public async Task VerifySessionAsync_ReturnsAllowedDeniedUnavailableAndFailsClosed()
    {
        // Allowed
        SessionCheckManager manager = null;
        manager = new SessionCheckManager(request =>
        {
            manager!.CompleteRequest(new SessionCheckResult(request.RequestId, request.AccountId, SessionCheckStatus.Allowed));
            return true;
        }, TimeSpan.FromSeconds(2));
        await Assert.That(await manager.VerifySessionAsync(18)).IsEqualTo(SessionCheckStatus.Allowed);

        // Denied
        manager = new SessionCheckManager(request =>
        {
            manager!.CompleteRequest(new SessionCheckResult(request.RequestId, request.AccountId, SessionCheckStatus.Denied));
            return true;
        }, TimeSpan.FromSeconds(2));
        await Assert.That(await manager.VerifySessionAsync(18)).IsEqualTo(SessionCheckStatus.Denied);

        // Mismatched account ID in reply is ignored and times out fail-closed.
        manager = new SessionCheckManager(request =>
        {
            manager!.CompleteRequest(new SessionCheckResult(request.RequestId, request.AccountId + 1, SessionCheckStatus.Allowed));
            return true;
        }, TimeSpan.FromMilliseconds(50));
        await Assert.That(await manager.VerifySessionAsync(18)).IsEqualTo(SessionCheckStatus.Unavailable);

        // Send failure fails closed immediately.
        manager = new SessionCheckManager(_ => false, TimeSpan.FromSeconds(2));
        await Assert.That(await manager.VerifySessionAsync(18)).IsEqualTo(SessionCheckStatus.Unavailable);

        // Login disconnect via FailAllPending fails pending request immediately.
        TaskCompletionSource<SessionCheckRequest> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        manager = new SessionCheckManager(request =>
        {
            sent.TrySetResult(request);
            return true;
        }, TimeSpan.FromSeconds(5));
        var pending = manager.VerifySessionAsync(18);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(2));
        manager.FailAllPending();
        await Assert.That(await pending).IsEqualTo(SessionCheckStatus.Unavailable);
    }

    [Test]
    [Arguments(SessionCheckStatus.Denied)]
    [Arguments(SessionCheckStatus.Unavailable)]
    public async Task SelectCharacter_DeniedOrUnavailableSession_KicksWithoutSelectingCharacter(SessionCheckStatus status)
    {
        SessionCheckManager manager = null;
        manager = new SessionCheckManager(request =>
        {
            manager!.CompleteRequest(new SessionCheckResult(request.RequestId, request.AccountId, status));
            return true;
        }, TimeSpan.FromSeconds(2));
        Install(manager);
        Install(new AccountManager(null, null, TimeProvider.System));

        var session = new RecordingSession();
        var connection = new GameConnection(session);
        await Assert.That(connection.TryAuthenticate(18)).IsTrue();
        var character = new CharacterMock { Id = 101, AccountId = 18 };
        connection.Characters[character.Id] = character;

        await Assert.That(connection.TryBeginCharacterSelection()).IsTrue();
        await CSSelectCharacterPacket.CompleteSelectionAsync(connection, character);

        await Assert.That(connection.IsClosed).IsTrue();
        await Assert.That(connection.ActiveChar).IsNull();
        await Assert.That(connection.State).IsEqualTo(GameState.Lobby);
        await Assert.That(connection.CharacterSelectionPending).IsFalse();
        await Assert.That(session.Closes).IsEqualTo(1);
        await Assert.That(session.PacketsSent).IsGreaterThanOrEqualTo(1);
    }

    [Test]
    public async Task PendingCharacterSelection_BlocksConcurrentLobbyPacketsUntilVerificationCompletes()
    {
        var gate = new TaskCompletionSource<SessionCheckRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var manager = new SessionCheckManager(request =>
        {
            gate.TrySetResult(request);
            return true;
        }, TimeSpan.FromSeconds(5));
        Install(manager);
        Install(new AccountManager(null, null, TimeProvider.System));

        var session = new RecordingSession();
        var connection = new GameConnection(session);
        await Assert.That(connection.TryAuthenticate(18)).IsTrue();
        var character = new CharacterMock { Id = 101, AccountId = 18 };
        connection.Characters[character.Id] = character;

        await Assert.That(connection.TryBeginCharacterSelection()).IsTrue();
        var selectionTask = CSSelectCharacterPacket.CompleteSelectionAsync(connection, character);
        var req = await gate.Task.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(connection.CharacterSelectionPending).IsTrue();
        await Assert.That(GameProtocolHandler.CanDispatch(connection, CSOffsets.CSSelectCharacterPacket, 1)).IsFalse();
        await Assert.That(GameProtocolHandler.CanDispatch(connection, CSOffsets.CSDeleteCharacterPacket, 1)).IsFalse();
        await Assert.That(GameProtocolHandler.CanDispatch(connection, CSOffsets.CSCreateCharacterPacket, 1)).IsFalse();

        manager.CompleteRequest(new SessionCheckResult(req.RequestId, req.AccountId, SessionCheckStatus.Denied));
        await selectionTask.WaitAsync(TimeSpan.FromSeconds(2));

        await Assert.That(connection.IsClosed).IsTrue();
        await Assert.That(connection.ActiveChar).IsNull();
    }

    private void Install<T>(T value) where T : class
    {
        var field = typeof(Singleton<T>).GetField("s_instance", BindingFlags.Static | BindingFlags.NonPublic)!;
        _singletons.Add((field, field.GetValue(null)));
        field.SetValue(null, value);
    }

    private sealed class RecordingSession : ISession
    {
        public int PacketsSent { get; private set; }
        public int Closes { get; private set; }
        public IPAddress Ip => IPAddress.Loopback;
        public uint SessionId => 1;
        public Socket Socket => null;

        public void SendPacket(byte[] packet) => PacketsSent++;
        public void AddAttribute(string name, object attribute) { }
        public object GetAttribute(string name) => null;
        public void ClearAttribute(string name) { }
        public void Close() => Closes++;
    }
}
