using System.Diagnostics.Metrics;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
using UrlShortener.Application.Abstractions;
using UrlShortener.Application.Common;
using UrlShortener.Domain.Codes;

namespace UrlShortener.Infrastructure.Postgres;

/// <summary>
/// Range allocation. Each instance leases blocks of BlockSize IDs from its region slot with one
/// atomic UPDATE ... RETURNING. Properties:
///  * Restart-safe: a leased block is never handed out again; unused IDs in it are simply skipped.
///  * No clock or worker-ID dependency.
///  * Failover-safe: on a higher write-lease epoch the slot's counter jumps by FailoverGap once, so IDs
///    issued before an asynchronous-replica failover cannot be reissued.
///  * Prefetches the next block in the background so creation latency is not tied to SQL latency.
/// </summary>
internal sealed class PgIdAllocator : IIdAllocator
{
    private readonly NpgsqlDataSource _ds;
    private readonly IWriteLease _lease;
    private readonly IdAllocationOptions _o;
    private readonly ILogger<PgIdAllocator> _logger;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _fetchLock = new(1, 1);
    private Block? _current;
    private Block? _queued;
    private Task? _prefetch;
    private long _lastNextId = -1;

    public PgIdAllocator(NpgsqlDataSource ds, IWriteLease lease, IOptions<IdAllocationOptions> options, AppMetrics metrics, ILogger<PgIdAllocator> logger)
    {
        _ds = ds;
        _lease = lease;
        _o = options.Value;
        _logger = logger;
        metrics.Meter.CreateObservableGauge("urlshortener.id_allocator.slot_used_ratio", () =>
        {
            var next = Interlocked.Read(ref _lastNextId);
            return next < 0 ? 0 : (double)((ulong)next - IdSpace.SlotStart(_o.RegionSlot)) / IdSpace.SlotSize;
        }, description: "Fraction of this region's ID slot consumed (alert at 0.7)");
        metrics.Meter.CreateObservableGauge("urlshortener.id_allocator.block_remaining", () =>
        {
            lock (_gate)
            {
                return (long)((_current?.Remaining ?? 0) + (_queued?.Remaining ?? 0));
            }
        });
    }

    public async ValueTask<ulong> NextAsync(CancellationToken ct)
    {
        while (true)
        {
            lock (_gate)
            {
                if (_current is not null && _current.TryTake(out var id))
                {
                    if (_queued is null && _prefetch is null && _current.Remaining < _o.BlockSize * _o.PrefetchRatio)
                    {
                        _prefetch = Task.Run(PrefetchAsync, CancellationToken.None);
                    }

                    return id;
                }

                if (_queued is not null)
                {
                    _current = _queued;
                    _queued = null;
                    continue;
                }
            }

            await FillQueueAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task PrefetchAsync()
    {
        try
        {
            await FillQueueAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "ID block prefetch failed; will retry on demand");
        }
        finally
        {
            lock (_gate)
            {
                _prefetch = null;
            }
        }
    }

    private async Task FillQueueAsync(CancellationToken ct)
    {
        await _fetchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                if (_queued is not null)
                {
                    return;
                }
            }

            var block = await LeaseBlockAsync(ct).ConfigureAwait(false);
            lock (_gate)
            {
                _queued = block;
            }
        }
        finally
        {
            _fetchLock.Release();
        }
    }

    private async Task<Block> LeaseBlockAsync(CancellationToken ct)
    {
        WriteLeaseState lease;
        try
        {
            lease = await _lease.GetAsync(ct).ConfigureAwait(false);
        }
        catch (DataStoreUnavailableException ex)
        {
            throw new IdAllocationUnavailableException("write lease unavailable", ex);
        }

        try
        {
            await using var conn = await _ds.OpenConnectionAsync(ct).ConfigureAwait(false);
            var gapped = await conn.ExecuteAsync("""
                UPDATE id_allocator
                   SET next_id = LEAST(next_id + @gap, slot_end), epoch = @epoch, updated_at = now()
                 WHERE slot = @slot AND epoch < @epoch
                """, new { gap = _o.FailoverGap, epoch = lease.Epoch, slot = _o.RegionSlot }).ConfigureAwait(false);
            if (gapped > 0)
            {
                _logger.LogWarning("New write-lease epoch {Epoch}: advanced slot {Slot} by the failover gap", lease.Epoch, _o.RegionSlot);
            }

            var start = await conn.QuerySingleOrDefaultAsync<long?>("""
                UPDATE id_allocator
                   SET next_id = next_id + @block, updated_at = now()
                 WHERE slot = @slot AND next_id + @block <= slot_end
                RETURNING next_id - @block
                """, new { block = (long)_o.BlockSize, slot = _o.RegionSlot }).ConfigureAwait(false);
            if (start is null)
            {
                throw new IdAllocationUnavailableException($"ID slot {_o.RegionSlot} is exhausted or not provisioned");
            }

            Interlocked.Exchange(ref _lastNextId, start.Value + _o.BlockSize);
            return new Block((ulong)start.Value, (ulong)(start.Value + _o.BlockSize));
        }
        catch (Exception ex) when (ex is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException)
        {
            throw new IdAllocationUnavailableException("ID allocator database unavailable", ex);
        }
    }

    private sealed class Block(ulong next, ulong end)
    {
        private ulong _next = next;

        public ulong Remaining => end - _next;

        public bool TryTake(out ulong id)
        {
            if (_next < end)
            {
                id = _next++;
                return true;
            }

            id = 0;
            return false;
        }
    }
}
