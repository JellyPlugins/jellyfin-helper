using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Uninstall-only write admission/drain; normal operation never prunes historical data.</summary>
internal sealed class PluginDataLifecycle
{
    private readonly Lock _gate = new();
    private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly AsyncLocal<Lease?> _flow = new();
    private int _writers;
    private bool _closed;

    internal IDisposable Enter()
    {
        lock (_gate)
        {
            var parent = ActiveLease(_flow.Value);
            if (_closed && parent is null)
            {
                throw new IOException("Plugin data writes are closed for uninstall.");
            }

            _writers++;
            var lease = new Lease(this, parent);
            _flow.Value = lease;
            return lease;
        }
    }

    internal Task CloseAndDrainAsync()
    {
        lock (_gate)
        {
            _closed = true;
            if (_writers == 0)
            {
                _drained.TrySetResult();
            }

            return _drained.Task;
        }
    }

    private Lease? ActiveLease(Lease? lease)
    {
        while (lease is not null && !lease.IsActiveFor(this))
        {
            lease = lease.Parent;
        }

        return lease;
    }

    private void Release(Lease lease)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_flow.Value, lease))
            {
                _flow.Value = ActiveLease(lease.Parent);
            }

            _writers--;
            if (_closed && _writers == 0)
            {
                _drained.TrySetResult();
            }
        }
    }

    private sealed class Lease(PluginDataLifecycle owner, Lease? parent) : IDisposable
    {
        private PluginDataLifecycle? _owner = owner;

        internal Lease? Parent { get; } = parent;

        internal bool IsActiveFor(PluginDataLifecycle lifecycle) => ReferenceEquals(Volatile.Read(ref _owner), lifecycle);

        // Captured child execution contexts share this revocable lease, not a copied
        // admission count. After disposal they cannot reopen a completed drain.
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(this);
    }
}
