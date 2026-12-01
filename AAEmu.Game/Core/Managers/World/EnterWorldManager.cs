using System.Collections.Concurrent;
using System.Net;

using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Managers.UnitManagers;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Core.Network.Connections;
using AAEmu.Game.Core.Network.Login;
using AAEmu.Game.Core.Packets.G2C;
using AAEmu.Game.Core.Packets.G2L;
using AAEmu.Game.Core.Packets.Proxy;
using AAEmu.Game.Models.Account;
using AAEmu.Game.Models.Game;
using AAEmu.Game.Models.Game.Char;
using AAEmu.Game.Models.Game.Chat;
using AAEmu.Game.Models.Game.Team;
using AAEmu.Game.Models.StaticValues;
using AAEmu.Game.Models;
using AAEmu.Game.Services.Security;
using NLog;

namespace AAEmu.Game.Core.Managers.World;

public class EnterWorldManager(
    IAccountManager accountManager,
    IStreamManager streamManager,
    IQuestManager questManager,
    IChatManager chatManager,
    IFamilyManager familyManager,
    IWorldManager worldManager,
    IModerationManager moderationManager = null,
    WorldConfig startupWorld = null) : Singleton<EnterWorldManager>, IEnterWorldManager
{
    private static Logger Logger { get; } = LogManager.GetCurrentClassLogger();

    private readonly WorldAccessMode _accessMode = startupWorld?.AccessMode ?? WorldAccessMode.Open;
    private readonly PendingWorldAdmissions _pending = new();
    private readonly ConcurrentDictionary<uint, long> _admissionRequests = new();
    private long _nextAdmission;
    private readonly object[] _admissionLocks = Enumerable.Range(0, 256).Select(_ => new object()).ToArray();

    public void AddAccount(uint accountId, uint connectionId, uint token, ulong patronStart, ulong patronEnd, IPAddress address,
        ushort populationCap = 0, bool permitReservation = true)
    {
        if (!AccountPayment.ValidPeriod(patronStart, patronEnd))
            return;
        long request = 0;
        if (permitReservation)
        {
            lock (_admissionLocks[accountId % (uint)_admissionLocks.Length])
            {
                request = Interlocked.Increment(ref _nextAdmission);
                _admissionRequests[accountId] = request;
            }
        }
        _ = AddAccountAsync(accountId, connectionId, token, new AccountPayment(patronStart, patronEnd),
            address, request, populationCap, permitReservation);
    }

    private async Task AddAccountAsync(uint accountId, uint connectionId, uint token, AccountPayment payment, IPAddress address,
        long request, ushort populationCap, bool permitReservation)
    {
        var loginConnection = LoginNetwork.Instance.GetConnection();
        var gsId = AppConfiguration.Instance.Id;
        try
        {
            if (loginConnection == null)
                return;
            var moderation = moderationManager ?? ModerationManager.Instance;
            if (accountId == 0 || !await moderation.RefreshAccountAsync(accountId))
            {
                loginConnection.SendPacket(new GLPlayerEnterPacket(connectionId, gsId, 1));
                return;
            }

            lock (_admissionLocks[accountId % (uint)_admissionLocks.Length])
            {
                var status = WorldAdmissionStatus.Denied;
                if (!permitReservation || _admissionRequests.GetValueOrDefault(accountId) == request)
                    status = PrepareAdmission(accountId, token, payment, address, moderation, populationCap, permitReservation);
                loginConnection.SendPacket(new GLPlayerEnterPacket(connectionId, gsId, (byte)status));
            }
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Could not authorize world-entry request {ConnectionId}", connectionId);
            loginConnection?.SendPacket(new GLPlayerEnterPacket(connectionId, gsId, 1));
        }
        finally
        {
            if (permitReservation)
                ((ICollection<KeyValuePair<uint, long>>)_admissionRequests).Remove(new(accountId, request));
        }
    }

    internal bool PreparePendingAccount(uint accountId, uint token, AccountPayment payment, IPAddress address,
        IModerationManager moderation) =>
        PrepareAdmission(accountId, token, payment, address, moderation, 0, true) == WorldAdmissionStatus.Reserved;

    internal WorldAdmissionStatus PrepareAdmission(uint accountId, uint token, AccountPayment payment, IPAddress address,
        IModerationManager moderation, ushort populationCap, bool permitReservation)
    {
        lock (_admissionLocks[accountId % (uint)_admissionLocks.Length])
        {
            if (!CanEnterWorld(accountId))
                return WorldAdmissionStatus.Denied;

            var status = WorldAdmissionStatus.Waiting;
            if (!moderation.TryAdmit(accountId, () =>
                {
                    if (permitReservation)
                        status = _pending.Reserve(token, accountId, payment, address, populationCap, accountManager);
                }))
                return WorldAdmissionStatus.Denied;
            if (status != WorldAdmissionStatus.Reserved)
                return status;

            // The admission lock prevents cookie consumption until the old save completes.
            try
            {
                var previous = accountManager.GetConnection(accountId);
                if (previous == null || previous.KickDuplicate())
                    return WorldAdmissionStatus.Reserved;
                _pending.Remove(token);
                return WorldAdmissionStatus.Denied;
            }
            catch
            {
                _pending.Remove(token);
                throw;
            }
        }
    }

    internal bool SetPendingAccount(uint token, uint accountId, AccountPayment payment = null) =>
        _pending.TryAdd(token, accountId, payment, IPAddress.Loopback);

    internal void RemovePendingAccount(uint token) => _pending.Remove(token);

    internal PendingWorldAccountResult ConsumePendingAccount(uint token, uint accountId) => ConsumePendingAccount(token, accountId, out _);

    internal PendingWorldAccountResult ConsumePendingAccount(uint token, uint accountId, out AccountPayment payment) =>
        _pending.Consume(token, accountId, IPAddress.Loopback, true, out payment);

    private bool CanEnterWorld(uint accountId) => _accessMode switch
    {
        WorldAccessMode.Open => true,
        WorldAccessMode.AdminsOnly => accountManager.TryGetAccountRole(accountId, out var role) && role == AccountRole.Admin,
        _ => false
    };

    public void Login(GameConnection connection, uint accountId, uint token)
    {
        if (accountId == 0 || connection.AccountId != 0 || connection.IsAuthenticated || connection.IsClosed ||
            connection.State != GameState.Connected || connection.ActiveChar != null)
        {
            GameSecurityTelemetry.TokenFailure(SecurityTokenKind.WorldCookie, SecurityTokenFailure.InvalidState,
                connection.TokenFailureEvents.TryConsume(), connection.Id, connection.Ip, connection.SecurityMetrics);
            connection.Shutdown(SecurityDisconnectReason.InvalidState);
            return;
        }
        lock (_admissionLocks[accountId % (uint)_admissionLocks.Length])
        {
            var result = _pending.Consume(token, accountId, connection.Ip,
                AppConfiguration.Instance.Network.ValidateWorldCookieAddress, out var payment, beginLogin: true);
            if (result != PendingWorldAccountResult.Consumed)
            {
                var reason = result switch
                {
                    PendingWorldAccountResult.AccountMismatch => SecurityTokenFailure.AccountMismatch,
                    PendingWorldAccountResult.Expired => SecurityTokenFailure.Expired,
                    PendingWorldAccountResult.AddressMismatch => SecurityTokenFailure.AddressMismatch,
                    PendingWorldAccountResult.AddressBlocked => SecurityTokenFailure.AddressBlocked,
                    _ => SecurityTokenFailure.NotFound
                };
                GameSecurityTelemetry.TokenFailure(SecurityTokenKind.WorldCookie, reason,
                    connection.TokenFailureEvents.TryConsume(), connection.Id, connection.Ip, connection.SecurityMetrics);
                connection.Shutdown(SecurityDisconnectReason.AuthenticationRejected);
                return;
            }

            var streamToken = 0u;
            try
            {
                var registered = false;
                var moderation = moderationManager ?? ModerationManager.Instance;
                if (CanEnterWorld(accountId))
                    moderation.TryAdmit(accountId, () =>
                    {
                        if (accountManager.Contains(accountId) || !connection.TryAuthenticate(accountId))
                            return;
                        connection.Payment = payment;
                        registered = accountManager.TryRegister(connection);
                    });

                if (registered)
                {
                    // Account registration is visible before database work starts.
                    accountManager.ApplyLoginRewards(connection);
                    if (accountManager.IsCurrent(connection) && !connection.IsClosed)
                        streamToken = streamManager.AddToken(connection);
                }
            }
            finally
            {
                _pending.FinishLogin(accountId);
            }
            if (connection.IsClosed || streamToken == 0)
            {
                GameSecurityTelemetry.TokenFailure(SecurityTokenKind.WorldCookie, SecurityTokenFailure.AdmissionDenied,
                    connection.TokenFailureEvents.TryConsume(), connection.Id, connection.Ip, connection.SecurityMetrics);
                connection.Shutdown(SecurityDisconnectReason.AuthenticationRejected);
                return;
            }

            var port = AppConfiguration.Instance.StreamNetwork.Port;
            var gm = connection.GetAttribute("gmFlag") != null;
            connection.SendPacket(new X2EnterWorldResponsePacket(0, gm, streamToken, port));
            connection.SendPacket(new ChangeStatePacket(0));
        }
    }

    /// <summary>
    /// Start a leave world task
    /// Delay is also calculated
    /// </summary>
    /// <param name="connection"></param>
    /// <param name="leaveWorldTargetType"></param>
    public void Leave(GameConnection connection, LeaveWorldTargetType leaveWorldTargetType)
    {
        switch (leaveWorldTargetType)
        {
            case LeaveWorldTargetType.QuitGame: // выход из игры, quit game
            case LeaveWorldTargetType.CharacterSelect: // выход к списку персонажей, go to character select
                if (connection.State == GameState.World)
                {

                    if (connection.LeaveTask != null)
                    {
                        break;
                    }

                    // Say goodbye if player is quitting (but not going to character select)
                    if (leaveWorldTargetType == 0)
                        connection.ActiveChar?.SendMessage(ChatType.System, AppConfiguration.Instance.World.LogoutMessage);

                    var logoutTime = 10000; // in ms

                    // Make it 5 minutes if you're still in combat
                    if (connection.ActiveChar?.IsInBattle ?? false)
                        logoutTime *= 30;

                    // Add 10 minutes if you have a Slave Active
                    if (connection.ActiveChar?.ParentWorld?.SlaveManager.GetActiveSlaveByOwnerObjId(connection.ActiveChar.ObjId) != null)
                        logoutTime += 1000 * 60 * 10;

                    connection.SendPacket(new SCPrepareLeaveWorldPacket(logoutTime, leaveWorldTargetType, false));

                    connection.CancelTokenSource = new CancellationTokenSource();
                    var token = connection.CancelTokenSource.Token;
                    var leavingCharacter = connection.ActiveChar;
                    connection.LeaveTask = Task.Run(async () =>
                    {
                        await Task.Delay(logoutTime, token);
                        lock (connection.SessionSyncRoot)
                        {
                            if (!token.IsCancellationRequested)
                                LeaveWorldTask(connection, leaveWorldTargetType, leavingCharacter);
                        }
                    }, token);
                }

                break;
            case LeaveWorldTargetType.ServerSelect: // выбор сервера, server select
                if (connection.State == GameState.Lobby)
                {
                    var gsId = AppConfiguration.Instance.Id;
                    LoginNetwork
                        .Instance
                        .GetConnection()
                        .SendPacket(new GLPlayerReconnectPacket(gsId, connection.AccountId, ReconnectTokenManager.Instance.Issue(connection)));
                }

                break;
            default:
                Logger.Warn($"[Leave] Unknown type: {leaveWorldTargetType}");
                break;
        }
    }

    /// <summary>
    /// Actually leave the game world and return connection to lobby state
    /// Also despawns all owned mounts/pet/vehicles still in the world
    /// </summary>
    /// <param name="connection"></param>
    /// <param name="leaveWorldTarget"></param>
    /// <param name="activeChar"></param>
    public void LeaveWorldTask(GameConnection connection, LeaveWorldTargetType leaveWorldTarget, Character activeChar)
    {
        if (connection == null)
        {
            LeaveWorldCore(null, leaveWorldTarget, activeChar);
            return;
        }
        lock (connection.SessionSyncRoot)
        {
            if (connection.IsClosed || connection.State != GameState.World || !ReferenceEquals(connection.ActiveChar, activeChar))
                return;
            LeaveWorldCore(connection, leaveWorldTarget, activeChar);
        }
    }

    private void LeaveWorldCore(GameConnection connection, LeaveWorldTargetType leaveWorldTarget, Character activeChar)
    {
        if (activeChar != null)
        {
            GameConnection.RunDisconnectStep(() => activeChar.Quests?.PrepareEscortQuestsForDisconnect());
            GameConnection.RunDisconnectStep(() => AreaTriggerManager.Instance.EvictUnit(activeChar));
            GameConnection.RunDisconnectStep(() => TradeManager.Instance.CancelTrade(activeChar, 0));
            GameConnection.RunDisconnectStep(() => TrialManager.Instance.HandlePlayerDisconnect(activeChar));
            activeChar.DisabledSetPosition = true;
            GameConnection.RunDisconnectStep(() => activeChar.IsOnline = false);
            activeChar.LeaveTime = DateTime.UtcNow;
            GameConnection.RunDisconnectStep(() => questManager.RemoveQuestTimer(activeChar.Id, 0));
            GameConnection.RunDisconnectStep(() => activeChar.ParentWorld?.MateManager?.RemoveAndDespawnAllActiveOwnedMates(activeChar));
            GameConnection.RunDisconnectStep(() => activeChar.ParentWorld?.SlaveManager?.RemoveAndDespawnAllActiveOwnedSlaves(activeChar));
            GameConnection.RunDisconnectStep(() => DoodadManager.Instance.CloseCoffersOpenedBy(activeChar));
            GameConnection.RunDisconnectStep(() => activeChar.ForceDismount());
            GameConnection.RunDisconnectStep(() => chatManager.LeaveAllChannels(activeChar));
            if (activeChar.Family > 0)
                GameConnection.RunDisconnectStep(() => familyManager.OnCharacterLogout(activeChar));
            GameConnection.RunDisconnectStep(() => activeChar.Expedition?.OnCharacterLogout(activeChar));
            GameConnection.RunDisconnectStep(() => activeChar.BuyBackItems.Wipe());
            foreach (var subscriber in activeChar.Subscribers.ToArray())
                GameConnection.RunDisconnectStep(subscriber.Dispose);
            GameConnection.RunDisconnectStep(() => activeChar.Events?.OnDisconnect(this, new OnDisconnectArgs { Player = activeChar }));
        }

        try { GameConnection.SaveAndRemoveFromWorld(activeChar); }
        catch (Exception exception)
        {
            Logger.Error(exception, "Could not save character {CharacterId} on return to lobby", activeChar?.Id);
            connection?.Shutdown();
            return;
        }
        if (connection != null)
        {
            connection.ReturnToLobby(leaveWorldTarget);
            connection.LeaveTask = null;
            connection.SendPacket(new SCLeaveWorldGrantedPacket(leaveWorldTarget));
            connection.SendPacket(new ChangeStatePacket(0));
        }
    }
}
