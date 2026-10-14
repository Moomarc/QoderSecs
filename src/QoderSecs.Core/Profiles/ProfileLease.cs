using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace QoderSecs.Core.Profiles;

public sealed class ProfileLease : IDisposable
{
    private static readonly ConcurrentDictionary<string, byte> HeldByCurrentProcess = new();

    private readonly string _semaphoreName;
    private Semaphore? _semaphore;

    private ProfileLease(string semaphoreName, Semaphore semaphore)
    {
        _semaphoreName = semaphoreName;
        _semaphore = semaphore;
    }

    public static bool TryAcquire(
        string profileId,
        [NotNullWhen(true)] out ProfileLease? lease)
    {
        if (!Guid.TryParseExact(profileId, "N", out _))
        {
            throw new ArgumentException("配置 ID 无效。", nameof(profileId));
        }

        var semaphoreName = $"Local\\QoderSecs.Profile.{profileId}";
        if (!HeldByCurrentProcess.TryAdd(semaphoreName, 0))
        {
            lease = null;
            return false;
        }

        var semaphore = new Semaphore(1, 1, semaphoreName);
        try
        {
            if (!semaphore.WaitOne(0))
            {
                semaphore.Dispose();
                HeldByCurrentProcess.TryRemove(semaphoreName, out _);
                lease = null;
                return false;
            }

            lease = new ProfileLease(semaphoreName, semaphore);
            return true;
        }
        catch
        {
            semaphore.Dispose();
            HeldByCurrentProcess.TryRemove(semaphoreName, out _);
            throw;
        }
    }

    public static bool IsAvailable(string profileId)
    {
        if (!TryAcquire(profileId, out var lease))
        {
            return false;
        }

        lease.Dispose();
        return true;
    }

    public void Dispose()
    {
        var semaphore = Interlocked.Exchange(ref _semaphore, null);
        if (semaphore is null)
        {
            return;
        }

        semaphore.Release();
        semaphore.Dispose();
        HeldByCurrentProcess.TryRemove(_semaphoreName, out _);
    }
}
