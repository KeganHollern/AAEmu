using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;

using AAEmu.Commons.Utils;
using AAEmu.Game.Core.Network.Login;
using AAEmu.Game.Core.Packets.G2L;
using NLog;

namespace AAEmu.Game.Core.Managers;

public enum SessionCheckStatus : byte
{
    Allowed = 0,
    Denied = 1,
    Unavailable = 2
}

public readonly record struct SessionCheckRequest(ulong RequestId, uint AccountId);

public readonly record struct SessionCheckResult(ulong RequestId, uint AccountId, SessionCheckStatus Status);

public class SessionCheckManager : Singleton<SessionCheckManager>
{
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    private readonly Func<SessionCheckRequest, bool> _send;
    private readonly TimeSpan _timeout;
    private readonly ConcurrentDictionary<ulong, PendingRequest> _pending = new();

    private sealed record PendingRequest(uint AccountId, TaskCompletionSource<SessionCheckStatus> Completion);

    public SessionCheckManager()
        : this(SendToLogin, TimeSpan.FromSeconds(10))
    {
    }

    internal SessionCheckManager(Func<SessionCheckRequest, bool> send, TimeSpan timeout)
    {
        _send = send;
        _timeout = timeout;
    }

    private static bool SendToLogin(SessionCheckRequest request)
    {
        var connection = LoginNetwork.Instance.GetConnection();
        if (connection is not { IsRegistered: true, Block: false })
            return false;
        connection.SendPacket(new GLSessionCheckPacket(request.RequestId, request.AccountId));
        return true;
    }

    public async Task<SessionCheckStatus> VerifySessionAsync(uint accountId)
    {
        if (accountId == 0)
            return SessionCheckStatus.Denied;

        var request = new SessionCheckRequest(NewRequestId(), accountId);
        var completion = new TaskCompletionSource<SessionCheckStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(request.RequestId, new PendingRequest(accountId, completion)))
            return SessionCheckStatus.Unavailable;

        try
        {
            if (!_send(request))
                return SessionCheckStatus.Unavailable;
            return await completion.Task.WaitAsync(_timeout);
        }
        catch (TimeoutException)
        {
            Logger.Warn("Session check {RequestId} timed out for account {AccountId}", request.RequestId, accountId);
            return SessionCheckStatus.Unavailable;
        }
        catch (Exception exception)
        {
            Logger.Error(exception, "Session check {RequestId} failed for account {AccountId}", request.RequestId, accountId);
            return SessionCheckStatus.Unavailable;
        }
        finally
        {
            _pending.TryRemove(request.RequestId, out _);
        }
    }

    public void CompleteRequest(SessionCheckResult result)
    {
        if (result.RequestId == 0 || result.AccountId == 0)
            return;
        if (!_pending.TryGetValue(result.RequestId, out var pending) || pending.AccountId != result.AccountId)
            return;
        pending.Completion.TrySetResult(result.Status);
    }

    public void FailAllPending()
    {
        foreach (var entry in _pending.ToArray())
        {
            if (_pending.TryRemove(entry.Key, out var pending))
                pending.Completion.TrySetResult(SessionCheckStatus.Unavailable);
        }
    }

    private static ulong NewRequestId()
    {
        Span<byte> bytes = stackalloc byte[8];
        ulong value;
        do
        {
            RandomNumberGenerator.Fill(bytes);
            value = BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        } while (value == 0);
        return value;
    }
}
