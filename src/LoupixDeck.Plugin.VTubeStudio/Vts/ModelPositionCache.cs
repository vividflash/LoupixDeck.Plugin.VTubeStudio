using System.Diagnostics;
using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Vts;

/// <summary>Position, size and rotation of the loaded model as VTube Studio reports them.</summary>
internal sealed record ModelPosition(double X, double Y, double Size, double Rotation);

/// <summary>
/// The model position as last read or set by the model move commands. CurrentModelRequest is sent only
/// around a dial turn: nothing on connect or model load, and no subscription to ModelMovedEvent, which
/// fires on every frame with a change. Cleared whenever the service is not connected and on
/// ModelLoadedEvent (the value belongs to the previous model). <see cref="Changed"/> is raised at most
/// once per 100 ms. Readers only ever see the cached value.
/// </summary>
internal sealed class ModelPositionCache : IDisposable
{
    internal static readonly TimeSpan ChangedInterval = TimeSpan.FromMilliseconds(100);

    private readonly VtsService _service;
    private readonly IPluginHost _host;
    private readonly object _lock = new();

    private ModelPosition? _position;
    private int _generation;
    private long _startedSeq;
    private long _appliedSeq;
    private long _lastRaise;
    private bool _everRaised;
    private bool _scheduled;
    private bool _disposed;

    internal ModelPositionCache(VtsService service, IPluginHost host)
    {
        _service = service;
        _host = host;
        service.StatusChanged += OnStatusChanged;
        service.EventReceived += OnEvent;
    }

    /// <summary>Raised when the cached value changed, at most once per 100 ms, never while a lock is held.</summary>
    internal event Action? Changed;

    /// <summary>Null while unknown (not connected, no model, no dial turned yet).</summary>
    internal ModelPosition? Position
    {
        get { lock (_lock) return _position; }
    }

    /// <summary>
    /// Reads the position now and completes when the cache holds the answer; a result older than an already
    /// applied one is dropped. A failed read keeps the last value. Never throws.
    /// </summary>
    internal async Task RefreshAsync()
    {
        try
        {
            int generation;
            long seq;
            lock (_lock)
            {
                if (_disposed) return;
                generation = _generation;
                seq = ++_startedSeq;
            }
            if (_service.Status != VtsStatus.Connected) return;

            var data = await _service.RequestAsync("CurrentModelRequest", null, CancellationToken.None)
                .ConfigureAwait(false);
            var position = Parse(data);
            lock (_lock)
            {
                // Cleared while the request ran, or a newer value is already in: stale.
                if (_disposed || generation != _generation || seq < _appliedSeq) return;
                _appliedSeq = seq;
                if (Equals(_position, position)) return;
                _position = position;
            }
            RaiseThrottled();
        }
        catch (Exception ex)
        {
            _host.Logger.Warn($"VTube Studio: model position not read ({ex.Message})");
        }
    }

    /// <summary>Takes over values a command has just set, without asking VTube Studio. Nothing while unknown.</summary>
    internal void Assume(Func<ModelPosition, ModelPosition> change)
    {
        lock (_lock)
        {
            if (_disposed || _position is null) return;
            _appliedSeq = ++_startedSeq;
            var position = change(_position);
            if (Equals(_position, position)) return;
            _position = position;
        }
        RaiseThrottled();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _service.StatusChanged -= OnStatusChanged;
        _service.EventReceived -= OnEvent;
    }

    private void OnStatusChanged()
    {
        if (_service.Status != VtsStatus.Connected) Clear();
    }

    private void OnEvent(string type, JsonElement data)
    {
        if (type == "ModelLoadedEvent") Clear();
    }

    private static ModelPosition? Parse(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("modelLoaded", out var loaded) || loaded.ValueKind != JsonValueKind.True
            || !data.TryGetProperty("modelPosition", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        if (!Number(p, "positionX", out var x) || !Number(p, "positionY", out var y)
            || !Number(p, "size", out var size) || !Number(p, "rotation", out var rotation))
            return null;
        return new ModelPosition(x, y, size, rotation);
    }

    private static bool Number(JsonElement obj, string name, out double value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetDouble(out value);
    }

    // Also makes reads that are still running stale.
    private void Clear()
    {
        lock (_lock)
        {
            _generation++;
            if (_disposed || _position is null) return;
            _position = null;
        }
        RaiseThrottled();
    }

    // Raises now when the last raise is old enough, otherwise once after the rest of the interval.
    private void RaiseThrottled()
    {
        TimeSpan wait;
        lock (_lock)
        {
            if (_scheduled) return;
            wait = _everRaised ? ChangedInterval - Stopwatch.GetElapsedTime(_lastRaise) : TimeSpan.Zero;
            if (wait <= TimeSpan.Zero)
            {
                _everRaised = true;
                _lastRaise = Stopwatch.GetTimestamp();
            }
            else
            {
                _scheduled = true;
            }
        }

        if (wait <= TimeSpan.Zero)
        {
            RaiseChanged();
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(wait).ConfigureAwait(false);
            lock (_lock)
            {
                _scheduled = false;
                if (_disposed) return;
                _lastRaise = Stopwatch.GetTimestamp();
            }
            RaiseChanged();
        });
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("VTube Studio: model position change handler failed", ex);
        }
    }
}
