using System.Globalization;
using System.Text.Json;
using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>Tints the model, or the art meshes whose name or tag contains a part, in a colour; the button shows the colour.</summary>
internal sealed class TintCommand(VtsService service, IPluginHost host) : VtsCommandBase(service, host), IDisplayImageCommand
{
    private const int NoModelId = 250;
    private const int MatchMissingId = 251;

    // A tint can only darken, so there is no white. The one table of colour names.
    internal static readonly IReadOnlyDictionary<string, PluginColor> Colours =
        new Dictionary<string, PluginColor>(StringComparer.OrdinalIgnoreCase)
        {
            ["red"] = new(255, 0, 0),
            ["orange"] = new(255, 128, 0),
            ["yellow"] = new(255, 255, 0),
            ["green"] = new(0, 255, 0),
            ["cyan"] = new(0, 255, 255),
            ["blue"] = new(0, 0, 255),
            ["purple"] = new(128, 0, 255),
            ["pink"] = new(255, 128, 192),
            ["brown"] = new(128, 64, 0),
            ["grey"] = new(128, 128, 128),
            ["gray"] = new(128, 128, 128),
            ["black"] = new(0, 0, 0)
        };

    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Prefix + "Tint",
        DisplayName = "Tint",
        Group = Group,
        Description = "Tints the model, or the parts whose name or tag contains Part, in a colour (name or hex)",
        ButtonLayout = new ButtonLayoutDescriptor { Mode = ButtonLayoutMode.None },
        ParameterTemplate = "({Colour},{Part})",
        Parameters = [new CommandParameter("Colour", typeof(string)) { DefaultValue = "" },
                      new CommandParameter("Part", typeof(string)) { DefaultValue = "" }]
    };

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    /// <summary>The host splits parameters on commas: the first is the colour, the rest is joined back to the part.</summary>
    internal static (string Colour, string Part) ParseParameters(string[] parameters)
    {
        if (parameters.Length == 0) return ("", "");
        return (parameters[0].Trim(), string.Join(", ", parameters[1..]).Trim());
    }

    /// <summary>A colour name, <c>#RRGGBB</c>, <c>RRGGBB</c> or <c>#RGB</c>; null when it is none of them.</summary>
    internal static PluginColor? ParseColour(string text)
    {
        text = text.Trim();
        if (Colours.TryGetValue(text, out var named)) return named;
        var hex = text.StartsWith('#') ? text[1..] : text;
        if (hex.Length is not (3 or 6)) return null;
        foreach (var c in hex)
            if (!Uri.IsHexDigit(c)) return null;
        if (hex.Length == 3) hex = string.Concat(hex.Select(c => new string(c, 2)));
        return new PluginColor(Channel(hex, 0), Channel(hex, 2), Channel(hex, 4));
    }

    private static byte Channel(string hex, int start) =>
        byte.Parse(hex.AsSpan(start, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    // Only reads the parameters and the status.
    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        try
        {
            var (colourText, part) = ParseParameters(ctx.Parameters);
            var caption = part.Length > 0 ? part : colourText;
            if (caption.Length == 0) caption = "Tint";
            if (ParseColour(colourText) is not { } colour || Service.Status != VtsStatus.Connected)
            {
                IconButton.DrawUnavailable(canvas, caption, EmoteIcons.None, questionMark: false);
                return true;
            }

            IconButton.DrawColour(canvas, caption, colour);
            return true;
        }
        catch
        {
            return false;
        }
    }

    protected override async Task Run(CommandContext ctx)
    {
        var (colourText, part) = ParseParameters(ctx.Parameters);
        if (ParseColour(colourText) is not { } colour)
        {
            Fail(ctx, "no colour", $"'{colourText}' is not a colour");
            return;
        }
        if (!CheckStatus(ctx)) return;

        var matcher = part.Length == 0
            ? (object)new { tintAll = true }
            : new { tintAll = false, nameContains = new[] { part }, tagContains = new[] { part } };
        try
        {
            var data = await Service.RequestAsync("ColorTintRequest", new
            {
                colorTint = new { colorR = (int)colour.R, colorG = (int)colour.G, colorB = (int)colour.B, colorA = 255 },
                artMeshMatcher = matcher
            }, CancellationToken.None).ConfigureAwait(false);

            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("matchedArtMeshes", out var n)
                && n.ValueKind == JsonValueKind.Number && n.GetInt32() == 0)
                Fail(ctx, "no part", part.Length == 0 ? "no art mesh matched" : $"no art mesh matches '{part}'");
        }
        catch (VtsApiException ex) when (ex.ErrorId == NoModelId)
        {
            Fail(ctx, "no model", $"no model loaded ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == MatchMissingId)
        {
            Fail(ctx, "no part", $"no part matched ({ex.Message})");
        }
    }

    private bool CheckStatus(CommandContext ctx)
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

    private void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, Localization.Tr(text));
    }
}

/// <summary>Takes all tints away.</summary>
internal sealed class ResetTintCommand(VtsService service, IPluginHost host) : VtsCommandBase(service, host)
{
    private const int NoModelId = 250;

    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Prefix + "ResetTint",
        DisplayName = "Reset tint",
        Group = Group,
        Description = "Takes all tints away from the model"
    };

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    protected override async Task Run(CommandContext ctx)
    {
        switch (Service.Status)
        {
            case VtsStatus.Offline:
                Fail(ctx, "offline");
                return;
            case VtsStatus.NotAuthorised:
                Fail(ctx, "not authorised");
                return;
        }

        try
        {
            await Service.RequestAsync("ColorTintRequest", new
            {
                colorTint = new { colorR = 255, colorG = 255, colorB = 255, colorA = 255 },
                artMeshMatcher = new { tintAll = true }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (VtsApiException ex) when (ex.ErrorId == NoModelId)
        {
            Fail(ctx, "no model", $"no model loaded ({ex.Message})");
        }
    }

    private void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, Localization.Tr(text));
    }
}
