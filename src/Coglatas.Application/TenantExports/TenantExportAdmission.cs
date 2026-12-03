using System.Collections.Concurrent;

namespace Coglatas.Application.TenantExports;

/// <summary>
/// Process-wide admission control for in-memory tenant exports. Each export
/// materializes tenant-wide rows and a complete archive, so concurrency is
/// bounded per tenant and across the whole process regardless of how many
/// authorized users request an export.
/// </summary>
internal static class TenantExportAdmission
{
    private const int MaxConcurrentExportsPerTenant = 1;
    private const int MaxConcurrentExportsPerProcess = 2;

    private static readonly SemaphoreSlim ProcessGate = new(MaxConcurrentExportsPerProcess, MaxConcurrentExportsPerProcess);
    private static readonly ConcurrentDictionary<Guid, int> ActiveByTenant = new();
    private static readonly object TenantLock = new();

    public static Lease? TryAcquire(Guid tenantId)
    {
        lock (TenantLock)
        {
            ActiveByTenant.TryGetValue(tenantId, out var active);
            if (active >= MaxConcurrentExportsPerTenant)
            {
                return null;
            }

            if (!ProcessGate.Wait(0))
            {
                return null;
            }

            ActiveByTenant[tenantId] = active + 1;
        }

        return new Lease(tenantId);
    }

    internal sealed class Lease(Guid tenantId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0)
            {
                return;
            }

            lock (TenantLock)
            {
                if (ActiveByTenant.TryGetValue(tenantId, out var active) && active > 1)
                {
                    ActiveByTenant[tenantId] = active - 1;
                }
                else
                {
                    ActiveByTenant.TryRemove(tenantId, out _);
                }

                ProcessGate.Release();
            }
        }
    }
}
