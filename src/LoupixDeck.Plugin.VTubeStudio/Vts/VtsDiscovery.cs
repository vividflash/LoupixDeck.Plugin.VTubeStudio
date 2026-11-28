using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Vts;

/// <summary>
/// Listens for the UDP broadcasts VTube Studio sends every 2 seconds and remembers the newest one per
/// instance, so the connect loop can find the API port when the configured one does not answer.
/// </summary>
internal sealed class VtsDiscovery : IDisposable
{
    internal const int DefaultPort = 47779;
    internal const string BroadcastType = "VTubeStudioAPIStateBroadcast";
    internal const string PreferredTitle = "VTube Studio";

    private static readonly TimeSpan MaxAge = TimeSpan.FromSeconds(10);

    private sealed record Broadcast(int Port, bool Active, string WindowTitle, IPAddress Sender, DateTimeOffset Received);

    private readonly int _port;
    private readonly Func<DateTimeOffset> _clock;
    private readonly IPluginLogger? _logger;
    private readonly object _lock = new();
    private readonly Dictionary<string, Broadcast> _instances = [];
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task _loop = Task.CompletedTask;
    private bool _started;
    private bool _disposed;

    internal VtsDiscovery(int port = DefaultPort, Func<DateTimeOffset>? clock = null, IPluginLogger? logger = null)
    {
        _port = port;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _logger = logger;
    }

    /// <summary>Binds the socket and starts listening. A bind failure is logged once and leaves discovery off.</summary>
    internal void Start()
    {
        lock (_lock)
        {
            if (_started || _disposed) return;
            _started = true;
        }

        UdpClient udp;
        try
        {
            udp = new UdpClient(AddressFamily.InterNetwork);
            try
            {
                udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                udp.Client.Bind(new IPEndPoint(IPAddress.Any, _port));
            }
            catch
            {
                udp.Dispose();
                throw;
            }
        }
        catch (Exception ex)
        {
            _logger?.Warn($"VTube Studio: port discovery is off, UDP {_port} could not be opened ({ex.Message})");
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                udp.Dispose();
                return;
            }
            _udp = udp;
        }
        var ct = _cts.Token;
        _loop = Task.Run(() => ReceiveLoopAsync(udp, ct));
    }

    /// <summary>Number of instances heard so far, whatever their age (for tests).</summary>
    internal int KnownInstances
    {
        get { lock (_lock) return _instances.Count; }
    }

    /// <summary>The API port of the best recent broadcast from this machine.</summary>
    internal bool TryGetPort(out int port)
    {
        var now = _clock();
        Broadcast? best = null;
        List<Broadcast> recent;
        lock (_lock) recent = _instances.Values.Where(b => now - b.Received <= MaxAge).ToList();
        foreach (var b in recent.Where(b => IsLocal(b.Sender)))
        {
            if (best is null)
            {
                best = b;
                continue;
            }
            var bestPreferred = best.WindowTitle == PreferredTitle;
            var preferred = b.WindowTitle == PreferredTitle;
            if (preferred != bestPreferred ? preferred : b.Received > best.Received) best = b;
        }
        port = best?.Port ?? 0;
        return best is not null;
    }

    public void Dispose()
    {
        UdpClient? udp;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            udp = _udp;
            _udp = null;
        }
        _cts.Cancel();
        udp?.Dispose();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // The loop ends through the closed socket.
        }
        _cts.Dispose();
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                // Windows reports ICMP "port unreachable" for UDP as an error; keep listening.
                try
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                continue;
            }

            Handle(result.Buffer, result.RemoteEndPoint.Address);
        }
    }

    private void Handle(byte[] datagram, IPAddress sender)
    {
        try
        {
            using var doc = JsonDocument.Parse(datagram);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("messageType", out var type) || type.ValueKind != JsonValueKind.String
                || type.GetString() != BroadcastType
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("port", out var portElement) || portElement.ValueKind != JsonValueKind.Number
                || !portElement.TryGetInt32(out var port)
                || port is <= 0 or > 65535)
                return;

            var id = data.TryGetProperty("instanceID", out var idElement) && idElement.ValueKind == JsonValueKind.String
                ? idElement.GetString() ?? "" : "";
            var active = data.TryGetProperty("active", out var a) && a.ValueKind == JsonValueKind.True;
            var title = data.TryGetProperty("windowTitle", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? "" : "";
            var broadcast = new Broadcast(port, active, title, sender, _clock());
            lock (_lock) _instances[id] = broadcast;
        }
        catch (Exception)
        {
            // Not a VTube Studio broadcast; one bad datagram must never stop the listener.
        }
    }

    private static bool IsLocal(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address)) return true;
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Any(u => u.Address.Equals(address));
        }
        catch (NetworkInformationException)
        {
            return false;
        }
    }
}
