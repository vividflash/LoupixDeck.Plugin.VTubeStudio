using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>Loads a VTube Studio model; the button draws itself highlighted while that model is the loaded one.</summary>
internal sealed class LoadModelCommand(VtsService service, ModelCache cache, IPluginHost host)
    : VtsCommandBase(service, host), IDisplayImageCommand
{
    private const int ModelIdInvalid = 151;
    private const int ModelIdNotFound = 152;
    private const int CooldownNotOver = 153;
    private const int CannotChangeModel = 154;

    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Prefix + "LoadModel",
        DisplayName = "Load model",
        Group = Group,
        Description = "Loads a VTube Studio model by name or ID and shows whether it is the loaded one",
        ButtonLayout = new ButtonLayoutDescriptor { Mode = ButtonLayoutMode.None },
        ParameterTemplate = "({Model},{Icon})",
        Parameters = [new CommandParameter("Model", typeof(string)) { DefaultValue = "" },
                      new CommandParameter("Icon", typeof(string)) { DefaultValue = "" }]
    };

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    /// <summary>
    /// The host splits parameters on commas and trims them. A last one that is a known icon name or "none"
    /// selects the icon, the rest is joined back to the model.
    /// </summary>
    internal static (string Model, string? Icon) ParseParameters(string[] parameters)
    {
        var (count, icon) = IconButton.SplitIcon(parameters);
        return (string.Join(", ", parameters[..count]).Trim(), icon);
    }

    // Only reads the caches.
    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        try
        {
            var (key, iconChoice) = ParseParameters(ctx.Parameters);
            var connected = Service.Status == VtsStatus.Connected;
            var model = connected ? cache.Find(key) : null;
            if (model is null)
            {
                // Not connected: unavailable; connected without such a model: unavailable plus "?".
                IconButton.DrawUnavailable(canvas, key, iconChoice, questionMark: connected);
                return true;
            }

            IconButton.DrawState(canvas, model.Name, iconChoice, model.Loaded);
            return true;
        }
        catch
        {
            return false;
        }
    }

    protected override async Task Run(CommandContext ctx)
    {
        var key = ParseParameters(ctx.Parameters).Model;
        switch (Service.Status)
        {
            case VtsStatus.Offline:
                Fail(ctx, "offline");
                return;
            case VtsStatus.NotAuthorised:
                Fail(ctx, "not authorised");
                return;
        }

        var model = cache.Find(key);
        if (model is null)
        {
            // Models can be added while we run: look at the list once more before giving up.
            await cache.RefreshAsync().ConfigureAwait(false);
            model = cache.Find(key);
        }
        if (model is null)
        {
            Fail(ctx, "no model", $"model '{key}' not found");
            return;
        }
        if (model.Loaded) return;

        try
        {
            await Service.RequestAsync("ModelLoadRequest", new { modelID = model.Id }, CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (VtsApiException ex) when (ex.ErrorId is ModelIdInvalid or ModelIdNotFound)
        {
            Fail(ctx, "no model", $"model '{key}' not found ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == CooldownNotOver)
        {
            Fail(ctx, "wait", $"model load cooldown not over ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == CannotChangeModel)
        {
            Fail(ctx, "busy", $"model cannot be changed right now ({ex.Message})");
        }
    }

    private void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, Localization.Tr(text));
    }
}
