using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Vts;

/// <summary>The NDI settings VTube Studio reports (resolution is not tracked).</summary>
internal sealed record NdiConfig(bool Active, bool UseNdi5, bool UseCustomResolution);

/// <summary>
/// The last NDIConfigResponse. Read when the service becomes connected and after a failed press (VTube Studio
/// has no NDI event), set from the response of a press, cleared whenever the service is not connected. A failed
/// read leaves the state as it was (unknown after connect). Readers only ever see the cached value.
/// </summary>
internal sealed class NdiState : IDisposable
{
    private readonly VtsService _service;
    private readonly IPluginHost _host;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();

    private NdiConfig? _config;
    private bool _running;
    private bool _pending;
    private int _generation;
    private bool _disposed;

    internal NdiState(VtsService service, IPluginHost host)
    {
        _service = service;
        _host = host;
        service.StatusChanged += OnStatusChanged;
    }

    /// <summary>Raised when the cached state actually changed, never while a lock is held.</summary>
    internal event Action? Changed;

    /// <summary>The last known state, null while unknown.</summary>
    internal NdiConfig? Config
    {
        get { lock (_lock) return _config; }
    }

    /// <summary>Reads the config and caches it. Throws like <see cref="VtsService.RequestAsync"/>.</summary>
    internal Task<NdiConfig> ReadAsync(CancellationToken ct) =>
        SendAsync(new { setNewConfig = false, ndiActive = false, useNDI5 = false, useCustomResolution = false,
            customWidthNDI = -1, customHeightNDI = -1 }, ct);

    /// <summary>Sets <c>ndiActive</c>, keeping the other flags of <paramref name="current"/>, and caches the answer.</summary>
    internal Task<NdiConfig> SetActiveAsync(NdiConfig current, bool active, CancellationToken ct) =>
        SendAsync(new { setNewConfig = true, ndiActive = active, useNDI5 = current.UseNdi5,
            useCustomResolution = current.UseCustomResolution, customWidthNDI = -1, customHeightNDI = -1 }, ct);

    /// <summary>Starts a read in the background. Requests during a running read collapse into one more read.</summary>
    internal void RequestRefresh()
    {
        lock (_lock)
        {
            if (_disposed) return;
            if (_running)
            {
                _pending = true;
                return;
            }
            _running = true;
        }
        _ = Task.Run(RefreshLoopAsync);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _service.StatusChanged -= OnStatusChanged;
        _cts.Cancel();
    }

    private void OnStatusChanged()
    {
        if (_service.Status == VtsStatus.Connected) RequestRefresh();
        else Clear();
    }

    private void Clear()
    {
        bool changed;
        lock (_lock)
        {
            _generation++;
            changed = _config is not null;
            _config = null;
        }
        if (changed) RaiseChanged();
    }

    private async Task RefreshLoopAsync()
    {
        while (true)
        {
            try
            {
                if (_service.Status != VtsStatus.Connected) Clear();
                else await ReadAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    _host.Logger.Warn($"VTube Studio: NDI state not read ({ex.Message})");
            }

            lock (_lock)
            {
                if (!_pending || _disposed)
                {
                    _pending = false;
                    _running = false;
                    return;
                }
                _pending = false;
            }
        }
    }

    private async Task<NdiConfig> SendAsync(object request, CancellationToken ct)
    {
        int generation;
        lock (_lock) generation = _generation;
        var data = await _service.RequestAsync("NDIConfigRequest", request, ct).ConfigureAwait(false);
        var config = Parse(data) ?? throw new InvalidOperationException("VTube Studio sent no NDI config");

        bool changed;
        lock (_lock)
        {
            // Dropped to not-connected while the request ran: the result is stale.
            if (generation != _generation || _disposed) return config;
            changed = _config != config;
            _config = config;
        }
        if (changed) RaiseChanged();
        return config;
    }

    private static NdiConfig? Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("ndiActive", out var active)
            || active.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        bool Flag(string name) => data.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
        return new NdiConfig(active.GetBoolean(), Flag("useNDI5"), Flag("useCustomResolution"));
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("VTube Studio: NDI change handler failed", ex);
        }
    }
}
