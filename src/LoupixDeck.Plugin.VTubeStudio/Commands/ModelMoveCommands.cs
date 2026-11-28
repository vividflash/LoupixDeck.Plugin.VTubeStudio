using System.Diagnostics;
using System.Globalization;
using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>Shared by the model move commands: status check, the error texts and their logging.</summary>
internal abstract class ModelMoveCommandBase : VtsCommandBase
{
    private const int NoModelId = 300;
    private const int ValuesOutOfRangeId = 302;

    protected ModelMoveCommandBase(VtsService service, IPluginHost host) : base(service, host)
    {
    }

    /// <summary>False (after flashing the reason) when the service is offline or not authorised.</summary>
    protected bool CheckStatus(CommandContext ctx, Func<bool>? logDue = null)
    {
        switch (Service.Status)
        {
            case VtsStatus.Offline:
                Fail(ctx, "offline", logDue?.Invoke() ?? true);
                return false;
            case VtsStatus.NotAuthorised:
                Fail(ctx, "not authorised", logDue?.Invoke() ?? true);
                return false;
            default:
                return true;
        }
    }

    protected void Fail(CommandContext ctx, string text, bool log = true, Exception? exception = null)
    {
        if (log) Host.Logger.Error($"{Name}: {text}", exception);
        ShowError(ctx, Localization.Tr(text));
    }

    /// <summary>Flashes the short text for a failed request; <paramref name="log"/> false keeps the log quiet.</summary>
    protected void FailRequest(CommandContext ctx, Exception ex, bool log)
    {
        var text = ex is VtsApiException api
            ? api.ErrorId switch
            {
                NoModelId => "no model",
                ValuesOutOfRangeId => "limit",
                _ => "Failed"
            }
            : "Failed";
        Fail(ctx, text, log, ex);
    }

    protected Task Move(object data) => Service.RequestAsync("MoveModelRequest", data, CancellationToken.None);
}

/// <summary>What one model dial changes, how far it may go and how its value is shown.</summary>
internal sealed record ModelDialSpec(string Name, string DisplayName, string Description, string Field,
    double DefaultStep, double Min, double Max, bool Limited, bool HasReset,
    Func<ModelPosition, double> Read, Func<double, string> Format)
{
    internal static readonly ModelDialSpec Size = new("ModelSize", "Model size",
        "Dial: turn changes the size of the model by Step per tick (-100 to 100)", "size",
        2, -100, 100, true, false, p => p.Size, v => v.ToString("0", CultureInfo.InvariantCulture));

    internal static readonly ModelDialSpec Rotation = new("ModelRotation", "Model rotation",
        "Dial: turn rotates the model by Step degrees per tick, press sets it upright", "rotation",
        5, -360, 360, false, true, p => p.Rotation, v => v.ToString("0", CultureInfo.InvariantCulture) + "°");

    internal static readonly ModelDialSpec PositionX = new("ModelPositionX", "Model position X",
        "Dial: turn moves the model sideways by Step per tick (-1000 to 1000), press centres it", "positionX",
        0.05, -1000, 1000, true, true, p => p.X, v => v.ToString("0.00", CultureInfo.InvariantCulture));

    internal static readonly ModelDialSpec PositionY = new("ModelPositionY", "Model position Y",
        "Dial: turn moves the model up or down by Step per tick (-1000 to 1000), press centres it", "positionY",
        0.05, -1000, 1000, true, true, p => p.Y, v => v.ToString("0.00", CultureInfo.InvariantCulture));
}

/// <summary>
/// One model dial (size, rotation or position). A turn sends a relative MoveModelRequest with only this
/// dial's field; a press moves rotation, X and Y back to 0 (size has no default). Ticks that arrive while
/// a request is in flight are added up and sent as one request afterwards. The position is read before the
/// first move of a turn and after each one, so the range cut and the shown value use what VTube Studio
/// reports. A press sends known values, so it reads nothing.
/// </summary>
internal sealed class ModelDialCommand : ModelMoveCommandBase, IAdjustmentCommand
{
    private static readonly TimeSpan ErrorLogGap = TimeSpan.FromSeconds(1);
    private const double ResetSeconds = 0.2;

    private readonly ModelDialSpec _spec;
    private readonly ModelPositionCache _cache;
    private readonly object _lock = new();
    private double _pending;
    private bool _sending;
    private bool _failed;
    private long _lastFailure;

    internal ModelDialCommand(ModelDialSpec spec, VtsService service, ModelPositionCache cache, IPluginHost host)
        : base(service, host)
    {
        _spec = spec;
        _cache = cache;
        Descriptor = new CommandDescriptor
        {
            CommandName = Prefix + spec.Name,
            DisplayName = spec.DisplayName,
            Group = Group,
            Description = spec.Description,
            ParameterTemplate = "({Step})",
            Parameters = [new CommandParameter("Step", typeof(double))
                { DefaultValue = spec.DefaultStep.ToString(CultureInfo.InvariantCulture) }]
        };
    }

    public override CommandDescriptor Descriptor { get; }

    /// <summary>Missing, unparsable, zero or negative: the default step.</summary>
    internal static double ParseStep(string[] parameters, double fallback)
    {
        var text = parameters.Length > 0 ? parameters[0] : null;
        if (string.IsNullOrWhiteSpace(text)) return fallback;
        return double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
               && v > 0 && double.IsFinite(v) ? v : fallback;
    }

    /// <summary>Touch button, macro, CLI: no direction, so it acts like the dial press.</summary>
    protected override Task Run(CommandContext ctx) => Reset(ctx);

    public async Task ApplyAdjustment(CommandContext ctx, int ticks)
    {
        try
        {
            if (ticks == 0 || !CheckStatus(ctx, LogDue)) return;
            var delta = ticks * ParseStep(ctx.Parameters, _spec.DefaultStep);
            lock (_lock)
            {
                _pending += delta;
                if (_sending) return;
                _sending = true;
            }
            await SendPendingAsync(ctx).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (_lock) _sending = false;
            Host.Logger.Error($"{Name}: failed", ex);
            ShowError(ctx, Localization.Tr("Failed"));
        }
    }

    public Task ApplyReset(CommandContext ctx) => Execute(ctx);

    /// <summary>Dial indicator: position in the API range plus the value text; "-" while unknown.</summary>
    public AdjustmentValue? GetValue(CommandContext ctx)
    {
        try
        {
            if (_cache.Position is not { } position) return new AdjustmentValue(0, "-");
            var value = _spec.Read(position);
            var fraction = Math.Clamp((value - _spec.Min) / (_spec.Max - _spec.Min), 0, 1);
            return new AdjustmentValue(fraction, _spec.Format(value));
        }
        catch
        {
            return null;
        }
    }

    // One request at a time; what was turned meanwhile goes out as one summed request.
    private async Task SendPendingAsync(CommandContext ctx)
    {
        // The model may have been moved since the last turn (by hand, a hotkey or a load).
        await _cache.RefreshAsync().ConfigureAwait(false);
        while (true)
        {
            double delta;
            lock (_lock)
            {
                delta = _pending;
                _pending = 0;
                if (delta == 0)
                {
                    _sending = false;
                    return;
                }
            }

            delta = Cut(delta);
            if (delta == 0) continue;
            try
            {
                await Move(Request(delta)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                FailRequest(ctx, ex, LogDue());
                continue;
            }
            await _cache.RefreshAsync().ConfigureAwait(false);
        }
    }

    // When the position is known the result stays inside the API range.
    private double Cut(double delta)
    {
        if (!_spec.Limited || _cache.Position is not { } position) return delta;
        var current = _spec.Read(position);
        return Math.Clamp(current + delta, _spec.Min, _spec.Max) - current;
    }

    private object Request(double delta) => _spec.Field switch
    {
        "size" => new { timeInSeconds = 0, valuesAreRelativeToModel = true, size = delta },
        "rotation" => new { timeInSeconds = 0, valuesAreRelativeToModel = true, rotation = delta },
        "positionX" => new { timeInSeconds = 0, valuesAreRelativeToModel = true, positionX = delta },
        _ => new { timeInSeconds = 0, valuesAreRelativeToModel = true, positionY = delta }
    };

    // A turning dial must not log one error per tick: true for the first failure, then again after a quiet second.
    private bool LogDue()
    {
        lock (_lock)
        {
            var now = Stopwatch.GetTimestamp();
            var due = !_failed || Stopwatch.GetElapsedTime(_lastFailure, now) >= ErrorLogGap;
            _failed = true;
            _lastFailure = now;
            return due;
        }
    }

    private async Task Reset(CommandContext ctx)
    {
        if (!_spec.HasReset) return;
        if (!CheckStatus(ctx)) return;
        object data = _spec.Field switch
        {
            "rotation" => new { timeInSeconds = ResetSeconds, valuesAreRelativeToModel = false, rotation = 0 },
            "positionX" => new { timeInSeconds = ResetSeconds, valuesAreRelativeToModel = false, positionX = 0 },
            _ => new { timeInSeconds = ResetSeconds, valuesAreRelativeToModel = false, positionY = 0 }
        };
        try
        {
            await Move(data).ConfigureAwait(false);
            _cache.Assume(p => _spec.Field switch
            {
                "rotation" => p with { Rotation = 0 },
                "positionX" => p with { X = 0 },
                _ => p with { Y = 0 }
            });
        }
        catch (Exception ex)
        {
            FailRequest(ctx, ex, log: true);
        }
    }
}

/// <summary>Moves the model to the centre and upright; the size stays as it is.</summary>
internal sealed class ResetModelPositionCommand(VtsService service, ModelPositionCache cache, IPluginHost host)
    : ModelMoveCommandBase(service, host)
{
    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Prefix + "ResetModelPosition",
        DisplayName = "Reset model position",
        Group = Group,
        Description = "Moves the model to the centre of the screen and upright, the size stays"
    };

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        try
        {
            await Move(new { timeInSeconds = 0.5, valuesAreRelativeToModel = false, positionX = 0, positionY = 0, rotation = 0 })
                .ConfigureAwait(false);
            cache.Assume(p => p with { X = 0, Y = 0, Rotation = 0 });
        }
        catch (Exception ex)
        {
            FailRequest(ctx, ex, log: true);
        }
    }
}
