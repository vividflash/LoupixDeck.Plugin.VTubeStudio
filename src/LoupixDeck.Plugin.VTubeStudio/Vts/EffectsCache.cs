using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Vts;

/// <summary>
/// Whether post-processing is on and which preset is active. Fetched when the service becomes connected,
/// kept current by PostProcessingEvent and by the responses of update requests; cleared whenever the service
/// is not connected. Readers only ever see the cached state.
/// </summary>
internal sealed class EffectsCache : IDisposable
{
    private readonly VtsService _service;
    private readonly IPluginHost _host;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _cts = new();

    private bool? _on;
    private string _activePreset = "";
    private int _generation;
    private int _stamp;
    private bool _disposed;

    internal EffectsCache(VtsService service, IPluginHost host)
    {
        _service = service;
        _host = host;
        service.StatusChanged += OnStatusChanged;
        service.EventReceived += OnEvent;
    }

    /// <summary>Raised when the cached state actually changed, never while a lock is held.</summary>
    internal event Action? Changed;

    /// <summary>Null while unknown (not connected, not fetched yet).</summary>
    internal bool? On
    {
        get { lock (_lock) return _on; }
    }

    /// <summary>Empty when no preset is active.</summary>
    internal string ActivePreset
    {
        get { lock (_lock) return _activePreset; }
    }

    /// <summary>True when the active preset is <paramref name="name"/>, case-insensitive, with or without a file extension.</summary>
    internal bool IsActivePreset(string name)
    {
        var active = ActivePreset;
        name = name.Trim();
        if (active.Length == 0 || name.Length == 0) return false;
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        return string.Equals(active, name, cmp)
               || string.Equals(StripExtension(active), name, cmp)
               || string.Equals(active, StripExtension(name), cmp);
    }

    /// <summary>The name without a file extension (a dot followed by 1 to 8 letters or digits at the end).</summary>
    internal static string StripExtension(string name)
    {
        var dot = name.LastIndexOf('.');
        if (dot <= 0 || name.Length - dot - 1 is < 1 or > 8) return name;
        for (var i = dot + 1; i < name.Length; i++)
        {
            if (!char.IsAsciiLetterOrDigit(name[i])) return name;
        }
        return name[..dot];
    }

    /// <summary>Sets the cached state from the answer of an update request, or from what was asked where the answer lacks it.</summary>
    internal void ApplyResponse(JsonElement data, bool askedOn, string? askedPreset)
    {
        var on = ReadBool(data, "postProcessingActive") ?? askedOn;
        var preset = askedPreset ?? "";
        if (ReadBool(data, "presetIsActive") is { } presetIsActive)
            preset = presetIsActive ? ReadString(data, "activePreset") ?? preset : "";
        Set(on, preset);
    }

    /// <summary>Fetches the state now and waits for it. Never throws; the state stays as it was when the fetch fails.</summary>
    internal async Task RefreshAsync()
    {
        try
        {
            await FetchOnceAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (!_cts.IsCancellationRequested)
                _host.Logger.Warn($"VTube Studio: effects state not loaded ({ex.Message})");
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
        if (_service.Status == VtsStatus.Connected) _ = Task.Run(RefreshAsync);
        else Clear();
    }

    private void OnEvent(string type, JsonElement data)
    {
        if (type != "PostProcessingEvent") return;
        if (ReadBool(data, "currentOnState") is { } on)
            Set(on, ReadString(data, "currentPreset") ?? "");
    }

    private void Set(bool on, string preset)
    {
        bool changed;
        lock (_lock)
        {
            if (_disposed) return;
            _stamp++;
            changed = _on != on || _activePreset != preset;
            _on = on;
            _activePreset = preset;
        }
        if (changed) RaiseChanged();
    }

    private void Clear()
    {
        bool changed;
        lock (_lock)
        {
            _generation++;
            _stamp++;
            changed = _on is not null || _activePreset.Length > 0;
            _on = null;
            _activePreset = "";
        }
        if (changed) RaiseChanged();
    }

    private async Task FetchOnceAsync()
    {
        int generation, stamp;
        lock (_lock)
        {
            generation = _generation;
            stamp = _stamp;
        }
        if (_service.Status != VtsStatus.Connected)
        {
            Clear();
            return;
        }

        var data = await _service.RequestAsync("PostProcessingListRequest",
            new { fillPostProcessingPresetsArray = false, fillPostProcessingEffectsArray = false }, _cts.Token)
            .ConfigureAwait(false);
        if (ReadBool(data, "postProcessingActive") is not { } on) return;
        var preset = ReadBool(data, "presetIsActive") == true ? ReadString(data, "activePreset") ?? "" : "";

        bool changed;
        lock (_lock)
        {
            // Dropped to not-connected, or newer news from an event or an update while the request ran: stale.
            if (generation != _generation || stamp != _stamp || _disposed) return;
            changed = _on != on || _activePreset != preset;
            _on = on;
            _activePreset = preset;
        }
        if (changed) RaiseChanged();
    }

    private static bool? ReadBool(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v)
        && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static string? ReadString(JsonElement data, string name) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(name, out var v)
        && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            _host.Logger.Error("VTube Studio: effects change handler failed", ex);
        }
    }
}
