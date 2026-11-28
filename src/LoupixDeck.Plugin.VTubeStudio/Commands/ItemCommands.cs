using System.Globalization;
using System.Text.Json;
using LoupixDeck.Plugin.VTubeStudio.Vts;
using LoupixDeck.PluginSdk;

namespace LoupixDeck.Plugin.VTubeStudio.Commands;

/// <summary>Shared by the item commands: descriptor, parameters, drawing, the load and unload requests and error texts.</summary>
internal abstract class ItemCommandBase : VtsCommandBase, IDisplayImageCommand
{
    internal const double DefaultSize = 0.32;
    internal const double MaxPosition = 1000;

    private const int FileNameMissingId = 750;
    private const int FileNameNotFoundId = 751;
    private const int CannotLoadItemId = 753;
    private const int SceneFullId = 754;
    private const int CannotUnloadItemId = 800;

    protected ItemCommandBase(VtsService service, ItemCache cache, IPluginHost host) : base(service, host)
    {
        Cache = cache;
    }

    protected ItemCache Cache { get; }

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

    /// <summary>
    /// The first parameter is the item; a last one (after at least the item) that is a known icon name or "none"
    /// selects the icon; what is in between are X, Y and Size. Empty or invalid numbers give the defaults
    /// (centre, size 0.32); X and Y are cut to -1000..1000, Size to 0..1.
    /// </summary>
    internal static (string Item, double X, double Y, double Size, string? Icon) ParseParameters(string[] parameters)
    {
        if (parameters.Length == 0) return ("", 0, 0, DefaultSize, null);
        var (count, icon) = IconButton.SplitIcon(parameters);
        double Number(int index, double fallback, double min, double max) =>
            index < count && double.TryParse(parameters[index].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            && double.IsFinite(v)
                ? Math.Clamp(v, min, max)
                : fallback;
        return (parameters[0].Trim(), Number(1, 0, -MaxPosition, MaxPosition), Number(2, 0, -MaxPosition, MaxPosition),
            Number(3, DefaultSize, 0, 1), icon);
    }

    /// <summary>Whether the button draws a lit state (only ToggleItem does).</summary>
    protected virtual bool HasState => false;

    // Only reads the cache. Without a state: neutral background, icon at full opacity.
    public bool RenderImage(CommandContext ctx, IRenderCanvas canvas)
    {
        try
        {
            var (item, _, _, _, icon) = ParseParameters(ctx.Parameters);
            if (Service.Status != VtsStatus.Connected)
            {
                IconButton.DrawUnavailable(canvas, item, icon, questionMark: false);
                return true;
            }

            if (HasState)
            {
                IconButton.DrawState(canvas, item, icon, Cache.Find(item) is not null);
                return true;
            }

            canvas.Clear(IconButton.InactiveColor);
            IconButton.Draw(canvas, item, icon, 255, PluginColor.White, bold: false);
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
    /// Looks the file up in the files VTube Studio can load (one request, nothing cached) and loads one more
    /// instance of it with the file name as VTube Studio spells it.
    /// </summary>
    protected async Task Load(CommandContext ctx, string item, double x, double y, double size)
    {
        if (item.Length == 0)
        {
            Fail(ctx, "no item", "no item given");
            return;
        }

        var list = await Service.RequestAsync("ItemListRequest",
            new { includeAvailableSpots = false, includeItemInstancesInScene = false, includeAvailableItemFiles = true },
            CancellationToken.None).ConfigureAwait(false);
        var file = ItemCache.Match(AvailableFiles(list), f => f, item);
        if (file is null)
        {
            Fail(ctx, "no item", $"item file '{item}' not found");
            return;
        }

        try
        {
            await Service.RequestAsync("ItemLoadRequest", new
            {
                fileName = file,
                positionX = x,
                positionY = y,
                size,
                rotation = 0,
                fadeTime = 0.2,
                order = 1,
                failIfOrderTaken = false,
                smoothing = 0,
                censored = false,
                flipped = false,
                locked = false,
                unloadWhenPluginDisconnects = false
            }, CancellationToken.None).ConfigureAwait(false);
            // So that the next press sees the item without waiting for ItemEvent.
            await Cache.RefreshAsync().ConfigureAwait(false);
        }
        catch (VtsApiException ex) when (ex.ErrorId is FileNameMissingId or FileNameNotFoundId)
        {
            Fail(ctx, "no item", $"item file '{item}' not found ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == CannotLoadItemId)
        {
            Fail(ctx, "busy", $"items cannot be loaded right now ({ex.Message})");
        }
        catch (VtsApiException ex) when (ex.ErrorId == SceneFullId)
        {
            Fail(ctx, "limit", $"item limit of the scene reached ({ex.Message})");
        }
    }

    /// <summary>Removes every instance of the file of the item that is in the scene; "no item" when none is.</summary>
    protected async Task Unload(CommandContext ctx, string item)
    {
        var found = Cache.Find(item);
        if (found is null)
        {
            Fail(ctx, "no item", $"item '{item}' not in the scene");
            return;
        }

        try
        {
            await Service.RequestAsync("ItemUnloadRequest", new
            {
                unloadAllInScene = false,
                unloadAllLoadedByThisPlugin = false,
                allowUnloadingItemsLoadedByUserOrOtherPlugins = true,
                instanceIDs = Array.Empty<string>(),
                fileNames = new[] { found.FileName }
            }, CancellationToken.None).ConfigureAwait(false);
            await Cache.RefreshAsync().ConfigureAwait(false);
        }
        catch (VtsApiException ex) when (ex.ErrorId == CannotUnloadItemId)
        {
            Fail(ctx, "busy", $"items cannot be unloaded right now ({ex.Message})");
        }
    }

    private static List<string> AvailableFiles(JsonElement data)
    {
        var files = new List<string>();
        if (data.ValueKind == JsonValueKind.Object
            && data.TryGetProperty("availableItemFiles", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var e in arr.EnumerateArray())
            {
                if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty("fileName", out var n)
                    && n.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(n.GetString()))
                    files.Add(n.GetString()!);
            }
        }
        return files;
    }

    protected void Fail(CommandContext ctx, string text, string? log = null)
    {
        Host.Logger.Error($"{Name}: {log ?? text}");
        ShowError(ctx, Localization.Tr(text));
    }
}

/// <summary>Loads one more instance of an item into the scene on every press.</summary>
internal sealed class LoadItemCommand(VtsService service, ItemCache cache, IPluginHost host)
    : ItemCommandBase(service, cache, host)
{
    public override CommandDescriptor Descriptor { get; } = Describe("LoadItem", "Load item",
        "Loads an item into the VTube Studio scene, found by its file name or a part of it",
        "({Item},{X},{Y},{Size},{Icon})", Text("Item"), Text("X"), Text("Y"), Text("Size"), Text("Icon"));

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        var (item, x, y, size, _) = ParseParameters(ctx.Parameters);
        await Load(ctx, item, x, y, size).ConfigureAwait(false);
    }
}

/// <summary>Removes every instance of an item from the scene.</summary>
internal sealed class UnloadItemCommand(VtsService service, ItemCache cache, IPluginHost host)
    : ItemCommandBase(service, cache, host)
{
    public override CommandDescriptor Descriptor { get; } = Describe("UnloadItem", "Unload item",
        "Removes every instance of an item from the VTube Studio scene",
        "({Item},{Icon})", Text("Item"), Text("Icon"));

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        await Unload(ctx, ParseParameters(ctx.Parameters).Item).ConfigureAwait(false);
    }
}

/// <summary>Unloads an item that is in the scene, loads it otherwise; the button is lit while it is in the scene.</summary>
internal sealed class ToggleItemCommand(VtsService service, ItemCache cache, IPluginHost host)
    : ItemCommandBase(service, cache, host)
{
    public override CommandDescriptor Descriptor { get; } = Describe("ToggleItem", "Toggle item",
        "Loads an item into the VTube Studio scene or removes it, and shows whether it is in the scene",
        "({Item},{X},{Y},{Size},{Icon})", Text("Item"), Text("X"), Text("Y"), Text("Size"), Text("Icon"));

    // One toggle at a time: a press during a load or unload waits and then acts on the new state.
    private readonly SemaphoreSlim _turn = new(1, 1);

    protected override bool HasState => true;

    protected override async Task Run(CommandContext ctx)
    {
        if (!CheckStatus(ctx)) return;
        var (item, x, y, size, _) = ParseParameters(ctx.Parameters);
        await _turn.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Cache.Find(item) is not null) await Unload(ctx, item).ConfigureAwait(false);
            else await Load(ctx, item, x, y, size).ConfigureAwait(false);
        }
        finally
        {
            _turn.Release();
        }
    }
}
