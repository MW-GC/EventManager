using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace MW_GC.EventManager.Web.Shared.Library;

/// <summary>
/// The one shadow-root link (#196.2, #287.4, #225.7) of a component that draws a field's messages in a holder the
/// field names in aria-describedby: the Library field messages (LibraryFieldMessage) and the Filter boxes
/// (PlayersDurationFilterBoxes, AvoidRecentFilterBox). A Fluent text field copies that attribute into its shadow
/// root, where the holder's id cannot be found, so once drawn this imports the collocated module and links each
/// field's inner input to its holder (<see cref="HolderIds"/>). Changes no markup.
/// </summary>
public abstract class MessageHolderLinks : ComponentBase, IAsyncDisposable
{
    /// <summary>The module's path, as the app serves LibraryFieldMessage's collocated script.</summary>
    public const string Module = "./Shared/Library/LibraryFieldMessage.razor.js";

    [Inject] protected IJSRuntime JS { get; set; } = default!;

    private IJSObjectReference? _module;

    /// <summary>The ids of the message holders to link, in order, read once after the first render.</summary>
    protected abstract IEnumerable<string> HolderIds { get; }

    // The link is a nicety for assistive technology, as focus return is: a missing JS runtime never fails the form.
    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        try
        {
            _module = await JS.InvokeAsync<IJSObjectReference>("import", Module);
            foreach (var id in HolderIds) await _module.InvokeVoidAsync("link", id);
        }
        catch (Exception ex) when (ex is JSException or JSDisconnectedException or TaskCanceledException or ObjectDisposedException)
        {
        }
    }

    public virtual async ValueTask DisposeAsync()
    {
        if (_module is null) return;
        try { await _module.DisposeAsync(); }
        catch (JSDisconnectedException) { }
    }
}
