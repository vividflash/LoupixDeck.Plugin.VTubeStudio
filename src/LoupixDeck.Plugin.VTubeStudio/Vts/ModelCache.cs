using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Vts;

/// <summary>One model VTube Studio can load.</summary>
internal sealed record ModelInfo(string Name, string Id, bool Loaded);

/// <summary>
/// The models VTube Studio can load and which one is loaded. Refetched when the service becomes
/// connected and on ModelLoadedEvent; cleared whenever the service is not connected. Readers only ever
/// see the cached list.
/// </summary>
internal sealed class ModelCache : IDisposable
{
    private readonly VtsService _service;
    private readonly IPluginHost _host;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();

    private ModelInfo[] _items = [];
    private bool _running;
    private bool _pending;
    private int _generation;
    private long _startedSeq;
    private long _appliedSeq;
    private bool _disposed;

    internal ModelCache(VtsService service, IPluginHost host)
    {
        _service = service;
        _host = host;
        service.StatusChanged += OnStatusChanged;
        service.EventReceived += OnEvent;
    }

    /// <summary>Raised when the cached list actually changed, never while a lock is held.</summary>
    internal event Action? Changed;

    internal IReadOnlyList<ModelInfo> Models
    {
        get { lock (_lock) return _items; }
    }

    /// <summary>
    /// Finds a model, case-insensitive, first match in list order for each step: exact name, exact ID,
    /// name containing the key, name containing every word of the key.
    /// </summary>
    internal ModelInfo? Find(string key)
    {
        key = key.Trim();
        if (key.Length == 0) return null;
        var items = Models;
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        var words = key.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return items.FirstOrDefault(m => string.Equals(m.Name, key, cmp))
               ?? items.FirstOrDefault(m => string.Equals(m.Id, key, cmp))
               ?? items.FirstOrDefault(m => m.Name.Contains(key, cmp))
               ?? items.FirstOrDefault(m => words.All(w => m.Name.Contains(w, cmp)));
    }

    /// <summary>Starts a refetch in the background. Requests during a running fetch collapse into one more fetch.</summary>
    internal void RequestRefetch()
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
        _ = Task.Run(FetchLoopAsync);
    }

    /// <summary>
    /// Fetches the list now and completes when the cache holds the answer. Runs next to the background
    /// loop without touching its coalescing; a result older than an already applied one is dropped. Never throws.
    /// </summary>
    internal async Task RefreshAsync(CancellationToken ct = default)
    {
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
            await FetchOnceAsync(linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested && !ct.IsCancellationRequested)
                _host.Logger.Warn($"VTube Studio: model list not loaded ({ex.Message})");
        }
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
        _cts.Cancel();
    }

    private void OnStatusChanged()
    {
        if (_service.Status == VtsStatus.Connected) RequestRefetch();
        else Clear();
    }

    private void OnEvent(string type, JsonElement data)
    {
        if (type == "ModelLoadedEvent") RequestRefetch();
    }

    private void Clear()
    {
        bool changed;
        lock (_lock)
        {
            _generation++;
            changed = _items.Length > 0;
            _items = [];
        }
        if (changed) RaiseChanged();
    }

    private async Task FetchLoopAsync()
    {
        while (true)
        {
            try
            {
                await FetchOnceAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_cts.IsCancellationRequested)
                    _host.Logger.Warn($"VTube Studio: model list not loaded ({ex.Message})");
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

    private async Task FetchOnceAsync(CancellationToken ct)
    {
        int generation;
        long seq;
        lock (_lock)
        {
            generation = _generation;
            seq = ++_startedSeq;
        }
        if (_service.Status != VtsStatus.Connected)
        {
            Clear();
            return;
        }

        var data = await _service.RequestAsync("AvailableModelsRequest", new { }, ct).ConfigureAwait(false);
        var items = Parse(data);

        bool changed;
        lock (_lock)
        {
            // Dropped to not-connected while the request ran, or a newer fetch already applied: stale.
            if (generation != _generation || _disposed || seq < _appliedSeq) return;
            _appliedSeq = seq;
            changed = !_items.SequenceEqual(items);
            if (changed) _items = items;
        }
        if (changed) RaiseChanged();
    }

    private static ModelInfo[] Parse(JsonElement data)
    {
        var list = new List<ModelInfo>();
        if (data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("availableModels", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) continue;
                var id = Str(e, "modelID");
                if (string.IsNullOrEmpty(id)) continue;
                var name = Str(e, "modelName");
                var loaded = e.TryGetProperty("modelLoaded", out var l) && l.ValueKind == JsonValueKind.True;
                list.Add(new ModelInfo(string.IsNullOrEmpty(name) ? id : name, id, loaded));
            }
        }
        return [.. list];
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("VTube Studio: model change handler failed", ex);
        }
    }
}
