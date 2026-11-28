using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>Shared by the effect commands: descriptor, drawing, the update request and error texts.</summary>
internal abstract class EffectCommandBase : VtsCommandBase, IDisplayImageCommand
{
    private const int CannotUpdateRightNowId = 1200;
    private const int PresetLoadFailedId = 1203;

    protected EffectCommandBase(VtsService service, EffectsCache cache, IPluginHost host) : base(service, host)
    {
        Cache = cache;
    }

    protected EffectsCache Cache { get; }

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    protected static CommandDescriptor Describe(string name, string displayName, string description,
        string template, params CommandParameter[] parameters) => new()
    {
        CommandName = Prefix + name,
        DisplayName = displayName,
        Group = Group,
        Description = description,
        ButtonLayout = new ButtonLayoutDescriptor { Mode = ButtonLayoutMode.None },
        ParameterTemplate = template,
        Parameters = [.. parameters]
    };

    protected static CommandParameter Text(string name) => new(name, typeof(string)) { DefaultValue = "" };

    /// <summary>The caption and the icon choice of the button for these parameters.</summary>
    protected abstract (string Name, string? Icon) Look(string[] parameters);

    /// <summary>Whether the effect this button stands for is on.</summary>
    protected abstract bool IsLit(string[] parameters);

    // Only reads the cache. No "?" state: unknown draws as off.
    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        try
        {
            var (name, icon) = Look(ctx.Parameters);
            if (Service.Status != VtsStatus.Connected)
            {
                IconButton.DrawUnavailable(canvas, name, icon, questionMark: false);
                return true;
            }

            IconButton.DrawState(canvas, name, icon, IsLit(ctx.Parameters));
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>False (after flashing the reason) when the service is offline or not authorised.</summary>
    protected bool CheckStatus(CommandContext ctx)
    {
        switch (Service.Status)
        {
            case VtsStatus.Offline:
                Fail(ctx, "offline");
                return false;
            case VtsStatus.NotAuthorised:
                Fail(ctx, "not authorised");
                return false;
            default:
                return true;
        }
    }

    /// <summary>
    /// Sends the update request and puts the answer into the cache; API errors 1200 and 1203 flash "busy" and
    /// "no preset", others are left to the base class.
    /// </summary>
    protected async Task Update(CommandContext ctx, object request, bool askedOn, string? askedPreset)
    {
        try
        {
            var data = await Service.RequestAsync("PostProcessingUpdateRequest", request, CancellationToken.None)
                .ConfigureAwait(false);
            Cache.ApplyResponse(data, askedOn, askedPreset);
        }
        catch (VtsApiException ex) when (ex.ErrorId == CannotUpdateRightNowId)
        {
            Fail(ctx, "busy", $"effects cannot be changed right now ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == PresetLoadFailedId)
        {
            Fail(ctx, "no preset", $"preset could not be loaded ({ex.Message})");
        }
    }

    protected void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, Localization.Tr(text));
    }
}

/// <summary>Switches the visual effects on or off; the button draws itself highlighted while they are on.</summary>
internal sealed class ToggleEffectsCommand(VtsService service, EffectsCache cache, IPluginHost host)
    : EffectCommandBase(service, cache, host)
{
    // No built-in icon fits effects: caption only, unless the Icon parameter picks one.
    internal const string Caption = "Effects";

    public override CommandDescriptor Descriptor { get; } = Describe("ToggleEffects", "Toggle effects",
        "Turns the visual effects of VTube Studio on or off and shows whether they are on", "({Icon})", Text("Icon"));

    /// <summary>The only parameter is the icon: a known icon name or "none" (empty or anything else: no choice).</summary>
    internal static string? ParseIcon(string[] parameters)
    {
        var value = string.Join(", ", parameters).Trim();
        if (value.Equals(EmoteIcons.None, StringComparison.OrdinalIgnoreCase)) return EmoteIcons.None;
        return EmoteIcons.IsKnown(value) ? value.ToLowerInvariant() : null;
    }

    protected override (string Name, string? Icon) Look(string[] parameters) => (Caption, ParseIcon(parameters));

    protected override bool IsLit(string[] parameters) => Cache.On == true;

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        if (Cache.On is null) await Cache.RefreshAsync().ConfigureAwait(false);
        if (Cache.On is not { } on)
        {
            Fail(ctx, "Failed", "effects state unknown");
            return;
        }

        await Update(ctx, new
        {
            postProcessingOn = !on,
            setPostProcessingPreset = false,
            setPostProcessingValues = false
        }, !on, null).ConfigureAwait(false);
    }
}

/// <summary>Loads an effect preset and switches the effects on; the button is lit while that preset is active.</summary>
internal sealed class EffectPresetCommand(VtsService service, EffectsCache cache, IPluginHost host)
    : EffectCommandBase(service, cache, host)
{
    internal const double FadeTime = 0.5;

    public override CommandDescriptor Descriptor { get; } = Describe("EffectPreset", "Effect preset",
        "Loads an effect preset of VTube Studio and turns the effects on", "({Preset})", Text("Preset"), Text("Icon"));

    /// <summary>A last parameter that is a known icon name or "none" selects the icon, the rest is the preset.</summary>
    internal static (string Preset, string? Icon) ParseParameters(string[] parameters)
    {
        var (count, icon) = IconButton.SplitIcon(parameters);
        return (string.Join(", ", parameters[..count]).Trim(), icon);
    }

    protected override (string Name, string? Icon) Look(string[] parameters)
    {
        var (preset, icon) = ParseParameters(parameters);
        return (EffectsCache.StripExtension(preset), icon);
    }

    protected override bool IsLit(string[] parameters) =>
        Cache.On == true && Cache.IsActivePreset(ParseParameters(parameters).Preset);

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        var preset = ParseParameters(ctx.Parameters).Preset;
        if (preset.Length == 0)
        {
            Fail(ctx, "no preset", "no preset given");
            return;
        }

        await Update(ctx, new
        {
            postProcessingOn = true,
            setPostProcessingPreset = true,
            presetToSet = preset,
            setPostProcessingValues = false,
            postProcessingFadeTime = FadeTime
        }, true, preset).ConfigureAwait(false);
    }
}
