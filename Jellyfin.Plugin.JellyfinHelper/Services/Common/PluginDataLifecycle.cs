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
    private int _writers;
    private bool _closed;

    internal IDisposable Enter()
    {
        lock (_gate)
        {
            if (_closed)
            {
                throw new IOException("Plugin data writes are closed for uninstall.");
            }

            _writers++;
            return new Lease(this);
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

    private void Release()
    {
        lock (_gate)
        {
            _writers--;
            if (_closed && _writers == 0)
            {
                _drained.TrySetResult();
            }
        }
    }

    private sealed class Lease(PluginDataLifecycle owner) : IDisposable
    {
        private PluginDataLifecycle? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
