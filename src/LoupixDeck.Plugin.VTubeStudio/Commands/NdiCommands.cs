using System.Text.Json;
using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>
/// Switches the NDI output of VTube Studio. Without the ControlNDISettings permission the press asks for it
/// (a popup in VTube Studio) and repeats once when it is granted; the button draws itself green while NDI is on.
/// </summary>
internal sealed class ToggleNdiCommand(VtsService service, NdiState state, IPluginHost host)
    : VtsCommandBase(service, host), IDisplayImageCommand
{
    internal const string Permission = "ControlNDISettings";
    internal const string Caption = "NDI";
    internal const int RequiresPermission = 9;
    internal const int CooldownNotOver = 550;
    internal const int CannotRequestRightNow = 1101;

    // The request returns when the user answers the popup, so the client's 5 s default does not apply.
    internal static readonly TimeSpan PermissionTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WaitOverlay = TimeSpan.FromSeconds(10);

    private int _permissionPending;

    public override CommandDescriptor Descriptor { get; } = new()
    {
        CommandName = Prefix + "ToggleNdi",
        DisplayName = "Toggle NDI",
        Group = Group,
        Description = "Turns the NDI output of VTube Studio on or off and shows whether it is on",
        ButtonLayout = new ButtonLayoutDescriptor { Mode = ButtonLayoutMode.None },
        ParameterTemplate = "({Icon})",
        Parameters = [new CommandParameter("Icon", typeof(string)) { DefaultValue = "" }]
    };

    public override ButtonTargets SupportedTargets => ButtonTargets.TouchButton | ButtonTargets.SimpleButton;

    public TimeSpan UpdateInterval => TimeSpan.FromSeconds(1);

    /// <summary>The icon the parameter names: a known icon name or "none"; anything else means no choice.</summary>
    internal static string? IconFrom(string[] parameters)
    {
        var text = string.Join(", ", parameters).Trim();
        if (text.Equals(EmoteIcons.None, StringComparison.OrdinalIgnoreCase)) return EmoteIcons.None;
        return EmoteIcons.IsKnown(text) ? text.ToLowerInvariant() : null;
    }

    protected override async Task Run(CommandContext ctx)
    {
        switch (Service.Status)
        {
            case VtsStatus.Offline:
                Fail(ctx, Localization.Tr("offline"));
                return;
            case VtsStatus.NotAuthorised:
                Fail(ctx, Localization.Tr("not authorised"));
                return;
        }

        try
        {
            await Toggle().ConfigureAwait(false);
            return;
        }
        catch (VtsApiException ex) when (ex.ErrorId == RequiresPermission)
        {
            Host.Logger.Warn($"{Name}: NDI needs the {Permission} permission");
        }
        catch (Exception ex)
        {
            Failed(ctx, ex);
            return;
        }

        await AskPermissionAsync(ctx).ConfigureAwait(false);
    }

    /// <summary>One press: the opposite of the cached state, after one awaited read when the state is unknown.</summary>
    private async Task Toggle()
    {
        var current = state.Config ?? await state.ReadAsync(CancellationToken.None).ConfigureAwait(false);
        await state.SetActiveAsync(current, !current.Active, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AskPermissionAsync(CommandContext ctx)
    {
        // Only one popup at a time; a second press while it is open only repeats the hint.
        if (Interlocked.CompareExchange(ref _permissionPending, 1, 0) != 0)
        {
            ShowError(ctx, Localization.Tr("allow in VTS"), WaitOverlay);
            return;
        }

        try
        {
            ShowError(ctx, Localization.Tr("allow in VTS"), WaitOverlay);
            bool granted;
            try
            {
                var data = await Service.RequestAsync("PermissionRequest", new { requestedPermission = Permission },
                    CancellationToken.None, PermissionTimeout).ConfigureAwait(false);
                granted = data.ValueKind == JsonValueKind.Object
                          && data.TryGetProperty("grantSuccess", out var g) && g.ValueKind == JsonValueKind.True;
            }
            catch (VtsApiException ex) when (ex.ErrorId == CannotRequestRightNow)
            {
                granted = false;
            }

            if (!granted)
            {
                Fail(ctx, Localization.Tr("not allowed"), $"permission {Permission} not granted");
                return;
            }

            try
            {
                await Toggle().ConfigureAwait(false);
            }
            catch (VtsApiException ex) when (ex.ErrorId == RequiresPermission)
            {
                Fail(ctx, Localization.Tr("not allowed"), "NDI still needs the permission");
            }
        }
        catch (Exception ex)
        {
            Failed(ctx, ex);
        }
        finally
        {
            Interlocked.Exchange(ref _permissionPending, 0);
        }
    }

    /// <summary>Overlay and log for a failed press; the state is re-read because it may have changed.</summary>
    private void Failed(CommandContext ctx, Exception ex)
    {
        var text = ex is VtsApiException { ErrorId: CooldownNotOver } ? Localization.Tr("wait") : Localization.Tr("Failed");
        Host.Logger.Error($"{Name}: failed", ex);
        ShowError(ctx, text);
        state.RequestRefresh();
    }

    private void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, text);
    }

    // Only reads the cache.
    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        try
        {
            var icon = IconFrom(ctx.Parameters);
            var config = Service.Status == VtsStatus.Connected ? state.Config : null;
            if (config is null) IconButton.DrawUnavailable(canvas, Caption, icon, questionMark: false);
            else IconButton.DrawState(canvas, Caption, icon, config.Active);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
