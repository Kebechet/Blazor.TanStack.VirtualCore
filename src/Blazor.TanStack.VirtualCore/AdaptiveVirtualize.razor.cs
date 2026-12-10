using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace Kebechet.Blazor.TanStack.VirtualCore;

/// <summary>
/// Virtualization that delegates scroll math and measurement to <c>@tanstack/virtual-core</c>, while
/// Blazor keeps ownership of rendering. The JS side reports which item indices are visible and at
/// what offsets; this component renders that slice with absolute positioning inside a container
/// sized to the virtualizer's reported total. After every render the visible items are re-measured
/// so the virtualizer can refine its cache.
/// </summary>
/// <remarks>
/// Unlike the framework's <c>Virtualize</c>, every item is measured individually rather than
/// approximated from a single <c>ItemSize</c> or a running average, so items of genuinely different
/// sizes land at the correct offset instead of drifting. Vertical, horizontal and multi-lane
/// (masonry) layouts are all supported through <see cref="Options"/>.
/// </remarks>
/// <typeparam name="TItem">Item data type.</typeparam>
public partial class AdaptiveVirtualize<TItem> : IAsyncDisposable
{
    /// <summary>Items to virtualize. Changing the reference re-seeds the virtualizer.</summary>
    [Parameter][EditorRequired] public IReadOnlyList<TItem> Items { get; set; } = [];

    /// <summary>Renders a single item.</summary>
    [Parameter][EditorRequired] public RenderFragment<TItem> ItemContent { get; set; } = default!;

    /// <summary>
    /// Stable identity for an item, used both as Blazor's <c>@key</c> and as the virtualizer's
    /// measurement-cache key. Two different items must never produce the same string, and the same
    /// item must produce the same string across renders, or measurements attach to the wrong item.
    /// </summary>
    [Parameter][EditorRequired] public Func<TItem, string> ItemKeyExtractor { get; set; } = default!;

    /// <summary>
    /// Optional per-item size estimator returning the expected pixel size along the scroll axis,
    /// used before the item has been measured. An estimate within ~20% removes first-render flicker
    /// because the item lands at roughly the right offset before measurement refines it. When null,
    /// every item uses <see cref="EstimatedItemSize"/>.
    /// </summary>
    [Parameter] public Func<TItem, double>? ItemSizeEstimator { get; set; }

    /// <summary>
    /// Fallback pixel estimate when <see cref="ItemSizeEstimator"/> is null. Prefer the per-item
    /// estimator when sizes vary by shape - a single value for mixed-size items is what produces the
    /// visible snap as measurements arrive.
    /// </summary>
    [Parameter] public double EstimatedItemSize { get; set; } = 50;

    /// <summary>
    /// The upstream <c>VirtualizerOptions</c> surface. Changing the reference pushes the new values
    /// to the live virtualizer.
    /// </summary>
    [Parameter] public VirtualizeOptions? Options { get; set; }

    /// <summary>
    /// Fires after each measurement pass completes. Use it as a "the DOM for the current item set
    /// has been measured" signal - for example to drive a two-phase render where extra content is
    /// appended only once the preceding item's real size is known, so the appended items land at the
    /// right offset on first paint instead of estimating and snapping.
    /// </summary>
    /// <remarks>
    /// Deliberately a <see cref="Func{TResult}"/> rather than an <c>EventCallback</c>: the latter
    /// calls <c>StateHasChanged</c> on the receiver after the handler returns, which on a page with
    /// a debounced search input re-renders the bound input with a stale value and clobbers
    /// in-flight keystrokes. A plain delegate fires without the implicit render; handlers that need
    /// one can call <c>StateHasChanged</c> themselves.
    /// </remarks>
    [Parameter] public Func<Task>? OnLayoutMeasured { get; set; }

    private const string _modulePath = "./_content/Kebechet.Blazor.TanStack.VirtualCore/adaptive-virtualize-interop.js";

    private ElementReference _rootElement;
    private DotNetObjectReference<AdaptiveVirtualize<TItem>>? _selfRef;
    private IJSObjectReference? _jsModule;
    private IJSObjectReference? _jsInstance;

    private IReadOnlyList<VirtualItem> _virtualItems = [];
    private double _totalSize;
    private IReadOnlyList<TItem>? _lastItemsRef;
    private VirtualizeOptions? _lastOptionsRef;

    private int _lastMeasuredFirstIndex = -1;
    private int _lastMeasuredLastIndex = -1;

    private bool _isDisposed;

    /// <summary>True while the first render is still importing the module and creating the instance.</summary>
    private bool _isInitializing;

    /// <summary>
    /// Reusable interop buffers. Rebuilding these is O(items), so for a large set it is worth not
    /// reallocating them on every item-set change.
    /// </summary>
    private string[] _itemKeys = [];
    private double[] _itemSizes = [];

    /// <summary>What the JS side already holds of the item set, so a change sends it only the rest.</summary>
    private readonly ItemSlotTable _itemSlots = new();

    /// <summary>
    /// setOptions and setItems calls sent ahead of the render that shows their change, awaited by
    /// <see cref="OnAfterRenderAsync"/> once that render is done.
    /// </summary>
    private readonly List<Task> _sendsAheadOfRender = [];

    /// <summary>
    /// Whether an item set went out since <see cref="OnAfterRenderAsync"/> last ran, which makes it
    /// measure the rendered rows whatever the window.
    /// </summary>
    private bool _hasItemSetChanged;

    private readonly List<PreparedRow> _preparedRows = [];
    private IReadOnlyList<VirtualItem>? _preparedFromVirtualItems;
    private IReadOnlyList<TItem>? _preparedFromItems;
    private VirtualizeOptions? _preparedFromOptions;

    private bool _isHorizontal => Options?.IsHorizontal == true;
    private bool _isRtl => Options?.IsRtl == true;
    private int _laneCount => Options?.Lanes is > 1 ? Options.Lanes.Value : 1;

    private string _containerStyle
    {
        get
        {
            var size = $"{ToCss(_totalSize)}px";
            return _isHorizontal
                ? $"position:relative;height:100%;width:{size};"
                : $"position:relative;width:100%;height:{size};";
        }
    }

    /// <summary>
    /// Places one item. The scroll axis carries the virtualizer's offset; the cross axis is split
    /// evenly between lanes, which is what turns <c>Lanes</c> into an actual masonry grid rather
    /// than a stack of overlapping items.
    /// </summary>
    /// <remarks>
    /// Called once per rendered row per window change - never per render - because the results are
    /// held in <see cref="_preparedRows"/>. Building them inline in the markup meant a handful of
    /// string allocations per row on every single render batch, and a busy list produces hundreds of
    /// those per scroll.
    /// </remarks>
    private string GetItemStyle(VirtualItem virtualItem)
    {
        var lanes = _laneCount;
        // A single-lane list is the overwhelmingly common case, and there the cross axis is simply
        // the full width - worth not formatting two constants per row to say so.
        var crossSize = lanes == 1 ? "100" : ToCss(100d / lanes);
        var crossStart = lanes == 1 ? "0" : ToCss(virtualItem.Lane * (100d / lanes));

        if (_isHorizontal)
        {
            // virtual-core measures offsets from where reading starts, which under IsRtl is the
            // right edge - placing them from the left would put item 0 at the far end of the rail.
            return _isRtl
                ? $"position:absolute;right:0;top:{crossStart}%;height:{crossSize}%;" +
                    $"transform:translateX(-{ToCss(virtualItem.Start)}px);"
                : $"position:absolute;left:0;top:{crossStart}%;height:{crossSize}%;" +
                    $"transform:translateX({ToCss(virtualItem.Start)}px);";
        }

        return $"position:absolute;top:0;left:{crossStart}%;width:{crossSize}%;" +
            $"transform:translateY({ToCss(virtualItem.Start)}px);";
    }

    /// <summary>
    /// The rows to render, with their key and placement resolved once per change of the window, the
    /// item set or the options - rather than on every render, which is where they used to be built.
    /// </summary>
    private List<PreparedRow> _rowsToRender
    {
        get
        {
            if (ReferenceEquals(_preparedFromVirtualItems, _virtualItems) &&
                ReferenceEquals(_preparedFromItems, Items) &&
                ReferenceEquals(_preparedFromOptions, Options))
            {
                return _preparedRows;
            }

            _preparedFromVirtualItems = _virtualItems;
            _preparedFromItems = Items;
            _preparedFromOptions = Options;
            _preparedRows.Clear();

            foreach (var virtualItem in _virtualItems)
            {
                if (virtualItem.Index < 0 || virtualItem.Index >= Items.Count)
                {
                    continue;
                }

                var item = Items[virtualItem.Index];
                var key = ItemKeyExtractor(item);

                // If the row at this index has changed since the virtualizer emitted this virtualItem
                // (e.g. a group expanded and inserted children, or a filter replaced the set), the
                // virtualItem's start/size is stale for the new content. Painting at the stale offset
                // visibly misplaces the row until the next JS round-trip arrives with fresh positions -
                // on slow JS interop (Android WebView) that gap is hundreds of ms, long enough to see
                // rows land where other rows used to be. So the row goes blank until JS catches up, but
                // it is still rendered under its key: skipping it instead disposed every row component
                // on each item-set change and built it again a round trip later, even for rows that
                // are in both sets, and the new rows could not be measured until then either.
                // setItems reaches JS ahead of this render (OnParametersSet), so JS places and shows each
                // such row as it lands, before the frame is painted (syncRenderedRows).
                var style = key == virtualItem.Key
                    ? GetItemStyle(virtualItem)
                    : $"{GetItemStyle(virtualItem)}visibility:hidden;";
                _preparedRows.Add(new PreparedRow(key, virtualItem.Index, style, item));
            }

            return _preparedRows;
        }
    }

    /// <remarks>
    /// Plain constructor rather than <c>required</c> members: the package targets down to net6.0,
    /// where <c>RequiredMemberAttribute</c> does not exist.
    /// </remarks>
    private sealed class PreparedRow
    {
        public PreparedRow(string key, int index, string style, TItem item)
        {
            Key = key;
            Index = index;
            Style = style;
            Item = item;
        }

        public string Key { get; }
        public int Index { get; }
        public string Style { get; }
        public TItem Item { get; }
    }

    /// <summary>
    /// Formats invariantly. A comma decimal separator (cs-CZ, sk-SK, de-DE, ...) produces
    /// <c>translateY(12,5px)</c>, which the browser drops as an invalid declaration - the item then
    /// renders at offset zero and every item stacks on the first.
    /// </summary>
    private static string ToCss(double value)
    {
        return value.ToString("0.####", CultureInfo.InvariantCulture);
    }

    protected override void OnParametersSet()
    {
        // Ahead of the render, so the JS side holds the new set by the time the rows that render moves
        // reach the DOM, and places and shows them before the frame is painted. Sent after the render
        // instead, it arrived a round trip later, and an Android WebView painted those rows hidden in
        // between - every row below an expanding group, for 50-220 ms on a Samsung A53.
        SendChangedParameters();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            _selfRef = DotNetObjectReference.Create(this);
            _isInitializing = true;
            try
            {
                _jsModule = await _jsRuntime.InvokeAsync<IJSObjectReference>("import", _modulePath);
                if (!_isDisposed)
                {
                    // Recorded before awaiting, as what the instance is created from. A change that
                    // lands while create is in flight renders with no instance to send it to, so the
                    // render queued below must still see it as a change.
                    _lastItemsRef = Items;
                    _lastOptionsRef = Options;
                    BuildDescriptors();
                    _itemSlots.Reset(_itemKeys, _itemSizes);
                    _jsInstance = await _jsModule.InvokeAsync<IJSObjectReference>(
                        "create", _rootElement, _selfRef, _itemKeys, _itemSizes, EstimatedItemSize, Options);
                }
            }
            catch (Exception exception) when (_isDisposed)
            {
                // The component is gone, so escaping would only surface as an unhandled render
                // exception, and skip the release below.
                LogTeardownFailure(exception, "initializing the JS side");
            }
            finally
            {
                _isInitializing = false;
            }

            // Disposal overtook one of the awaits above, so it ran before the module or the
            // instance existed and released nothing of theirs. Whatever has arrived since is left to
            // this render.
            if (_isDisposed)
            {
                await ReleaseJsAsync();
                return;
            }

            // The JS constructor notifies synchronously, so the first OnVirtualItemsChanged - and
            // the render it queues - can complete before the await above has assigned _jsInstance.
            // That render reaches OnAfterRenderAsync, finds _jsInstance still null, and returns
            // without measuring. On a page that never renders again for any other reason, nothing
            // re-triggers the measure path and every item keeps its estimated size forever: large
            // items overlap their neighbours and the list never converges.
            // Requesting one more render here guarantees a pass that runs with _jsInstance set.
            StateHasChanged();
            return;
        }

        if (_jsInstance is null)
        {
            return;
        }

        // What changed while the instance was being created could not go out ahead of the render.
        SendChangedParameters();

        // Taken BEFORE awaiting. The await yields, during which the virtualizer's measure()
        // fires onChange -> OnVirtualItemsChanged -> StateHasChanged, queuing another render
        // that re-enters OnAfterRenderAsync before this call returns. That re-entry must neither
        // await the same sends again nor count them as a second item-set change.
        var hasItemsChanged = _hasItemSetChanged;
        _hasItemSetChanged = false;
        var sends = _sendsAheadOfRender.ToArray();
        _sendsAheadOfRender.Clear();
        if (sends.Length > 0)
        {
            try
            {
                await Task.WhenAll(sends);
            }
            catch
            {
                _itemSlots.Invalidate();
                throw;
            }

            // The component can be disposed during any await here, and disposal releases the
            // instance. Every call this render made after that point would fail on the render path.
            if (_isDisposed)
            {
                return;
            }
        }

        var firstIndex = _virtualItems.Count > 0
            ? _virtualItems[0].Index
            : -1;
        var lastIndex = _virtualItems.Count > 0
            ? _virtualItems[_virtualItems.Count - 1].Index
            : -1;

        // Only re-measure when the rendered window actually changed. Unrelated re-renders (a
        // selection toggle, a state pulse) bring no new DOM into view, and a measure pass there is a
        // querySelectorAll plus a forced layout per item plus an interop round-trip, for nothing.
        // An items change always forces one because the keys behind those indices may differ.
        //
        // Deliberately NOT narrowed to "some rendered key has never been measured", which would also
        // skip the pass when scrolling back over rows seen earlier. A row's height can change without
        // its key changing and without InvalidateItemSize being called - content arriving late, a
        // child rendering, an animation settling - and this pass is what catches that. Pinned by
        // ExpandingAGroup_InsertsChildrenWithoutOverlappingTheGroupRow, which fails on exactly that.
        if (!hasItemsChanged &&
            firstIndex == _lastMeasuredFirstIndex &&
            lastIndex == _lastMeasuredLastIndex)
        {
            return;
        }

        // Same pre-await race as setItems: measuring notifies, which renders, which re-enters here.
        _lastMeasuredFirstIndex = firstIndex;
        _lastMeasuredLastIndex = lastIndex;

        await InvokeInstance("measureRenderedRows");

        if (_isDisposed)
        {
            return;
        }

        if (OnLayoutMeasured is not null)
        {
            await OnLayoutMeasured.Invoke();
        }
    }

    /// <summary>
    /// Tells the virtualizer one item's size may change without its key changing - a group row
    /// toggling between collapsed and expanded is the usual case. A rendered item is measured as it is
    /// rendered now and again as soon as its content changes. An item that is not rendered keeps its
    /// last measured size until it is rendered again and measured, so the items in view do not move.
    /// Under <see cref="VirtualizeOptions.UseCachedMeasurements"/>, which never reads a rendered size,
    /// any item falls back to the estimate for its key until it is measured.
    /// </summary>
    /// <remarks>Has no direct upstream equivalent.</remarks>
    public async Task InvalidateItemSize(string key)
    {
        await InvokeInstance("invalidateItemSize", key);
    }

    /// <summary>Scrolls so the item at <paramref name="index"/> is positioned per <paramref name="align"/>.</summary>
    public async Task ScrollToIndex(int index, ScrollAlignment align = ScrollAlignment.Start, ScrollBehavior behavior = ScrollBehavior.Auto)
    {
        await InvokeInstance("scrollToIndex", index, align.ToJsName(), behavior.ToJsName());
    }

    /// <summary>Scrolls to an absolute pixel offset along the scroll axis.</summary>
    public async Task ScrollToOffset(double offset, ScrollAlignment align = ScrollAlignment.Start, ScrollBehavior behavior = ScrollBehavior.Auto)
    {
        await InvokeInstance("scrollToOffset", offset, align.ToJsName(), behavior.ToJsName());
    }

    /// <summary>Scrolls to the end of the list.</summary>
    public async Task ScrollToEnd(ScrollBehavior behavior = ScrollBehavior.Auto)
    {
        await InvokeInstance("scrollToEnd", behavior.ToJsName());
    }

    /// <summary>Scrolls by a relative pixel delta.</summary>
    public async Task ScrollBy(double delta, ScrollBehavior behavior = ScrollBehavior.Auto)
    {
        await InvokeInstance("scrollBy", delta, behavior.ToJsName());
    }

    /// <summary>
    /// Stops an in-flight <see cref="ScrollToIndex"/>, <see cref="ScrollToOffset"/>,
    /// <see cref="ScrollToEnd"/> or <see cref="ScrollBy"/> from correcting toward its target.
    /// </summary>
    /// <remarks>
    /// After one of those calls virtual-core keeps re-aiming at the target for a while as items are
    /// measured. Call this when the user starts a scroll of their own - from a wheel, touchstart or
    /// keydown handler - so the viewport stays where they take it. The scroll position itself is not
    /// changed, and with no scroll in flight this does nothing.
    /// </remarks>
    public async Task CancelScroll()
    {
        await InvokeInstance("cancelScroll");
    }

    /// <summary>
    /// Jumps to the top of the scroll container, so whatever sits above the list in it shows too. Call
    /// whenever the item set changes in a way that makes the previous offset meaningless, such as a new
    /// search query. <see cref="ScrollToIndex"/> with index 0 goes to the list's first row instead.
    /// </summary>
    public async Task ScrollToTop()
    {
        await ScrollToOffset(0, ScrollAlignment.Start, ScrollBehavior.Instant);
    }

    /// <summary>
    /// Overrides an item's measured size directly, without waiting for the DOM to be measured.
    /// Use when the new size is already known - a drag handle resizing a row, for instance.
    /// </summary>
    public async Task ResizeItem(int index, double size)
    {
        await InvokeInstance("resizeItem", index, size);
    }

    /// <summary>Discards every cached measurement and recomputes from the estimates.</summary>
    public async Task Measure()
    {
        await InvokeInstance("measure");
    }

    /// <summary>Total scrollable size in pixels, as the virtualizer currently computes it.</summary>
    public async Task<double> GetTotalSize()
    {
        return await QueryInstance<double>("getTotalSize");
    }

    /// <summary>The item indices currently in the rendered window, including overscan.</summary>
    public async Task<int[]> GetVirtualIndexes()
    {
        return await QueryInstance<int[]>("getVirtualIndexes") ?? [];
    }

    /// <summary>The scroll offset that would place <paramref name="index"/> per <paramref name="align"/>.</summary>
    public async Task<double> GetOffsetForIndex(int index, ScrollAlignment align = ScrollAlignment.Start)
    {
        return await QueryInstance<double>("getOffsetForIndex", index, align.ToJsName());
    }

    /// <summary>The item occupying a given scroll offset, or null when the offset is past the end.</summary>
    public async Task<VirtualItem?> GetVirtualItemForOffset(double offset)
    {
        return await QueryInstance<VirtualItem?>("getVirtualItemForOffset", offset);
    }

    /// <summary>Pixels remaining between the current scroll position and the end of the list.</summary>
    public async Task<double> GetDistanceFromEnd()
    {
        return await QueryInstance<double>("getDistanceFromEnd");
    }

    /// <summary>Live scroll state: offset, direction, whether a scroll is in progress, and the rendered range.</summary>
    public async Task<VirtualizerSnapshot?> GetSnapshot()
    {
        return await QueryInstance<VirtualizerSnapshot?>("getSnapshot");
    }

    /// <summary>
    /// The virtualizer's own measurement snapshot, suitable for
    /// <see cref="VirtualizeOptions.InitialMeasurementsCache"/> on a later mount - restoring exact
    /// geometry across a navigation without re-measuring.
    /// </summary>
    public async Task<VirtualItem[]> TakeSnapshot()
    {
        return await QueryInstance<VirtualItem[]>("takeSnapshot") ?? [];
    }

    /// <summary>Calls a method on the JS instance; a call made after disposal does nothing.</summary>
    /// <remarks>
    /// A call still in flight when the component is disposed can fail once the JS side goes away -
    /// in a reloaded BlazorWebView the page no longer holds the instance - and is then logged rather
    /// than thrown: the list it was meant for is gone, and a caller that fired it off without
    /// awaiting would see it only as an unobserved task exception, a render as an unhandled one.
    /// </remarks>
    private async Task InvokeInstance(string method, params object?[] args)
    {
        if (_jsInstance is null)
        {
            return;
        }

        try
        {
            await _jsInstance.InvokeVoidAsync(method, args);
        }
        catch (Exception exception) when (_isDisposed)
        {
            LogTeardownFailure(exception, $"calling {method}");
        }
    }

    /// <summary>Like <see cref="InvokeInstance"/>; a query cut off by disposal returns the default.</summary>
    private async Task<TResult?> QueryInstance<TResult>(string method, params object?[] args)
    {
        if (_jsInstance is null)
        {
            return default;
        }

        try
        {
            return await _jsInstance.InvokeAsync<TResult>(method, args);
        }
        catch (Exception exception) when (_isDisposed)
        {
            LogTeardownFailure(exception, $"calling {method}");
            return default;
        }
    }

    /// <summary>
    /// Sends <see cref="Options"/> and <see cref="Items"/> to the JS side where the reference changed
    /// since the last send, options first: setItems reacts to the item count and edge keys through
    /// options such as FollowOnAppend. The calls go out before this returns;
    /// <see cref="OnAfterRenderAsync"/> awaits them.
    /// </summary>
    private void SendChangedParameters()
    {
        if (_jsInstance is null)
        {
            return;
        }

        if (!ReferenceEquals(_lastOptionsRef, Options))
        {
            _lastOptionsRef = Options;
            _sendsAheadOfRender.Add(InvokeInstance("setOptions", Options));
        }

        if (ReferenceEquals(_lastItemsRef, Items))
        {
            return;
        }

        _lastItemsRef = Items;
        _hasItemSetChanged = true;
        BuildDescriptors();
        var itemSetUpdate = _itemSlots.Encode(_itemKeys, _itemSizes);
        _sendsAheadOfRender.Add(InvokeInstance(
            "setItems",
            itemSetUpdate.Order,
            itemSetUpdate.NewKeys,
            itemSetUpdate.NewSizes,
            itemSetUpdate.IsTableReset));
    }

    /// <summary>
    /// Snapshots <see cref="Items"/> into the two arrays the JS side needs to answer the
    /// virtualizer's <c>getItemKey</c> and <c>estimateSize</c> callbacks synchronously. Rebuilt
    /// once per <see cref="Items"/> reference change - never on scroll. They cross whole only when
    /// the JS instance is created; a later change sends what <see cref="ItemSlotTable"/> finds the
    /// JS side does not hold yet.
    /// </summary>
    /// <remarks>
    /// Two parallel arrays rather than one array of objects, because this crosses the interop
    /// boundary as JSON and covers the <b>whole</b> item set, not just the rendered window. For a
    /// few thousand items the object form meant that many heap allocations plus a payload several
    /// times larger, rebuilt on every filter keystroke. The buffers are reused for the same reason.
    /// </remarks>
    private void BuildDescriptors()
    {
        if (_itemKeys.Length != Items.Count)
        {
            _itemKeys = new string[Items.Count];
            _itemSizes = new double[Items.Count];
        }

        for (var index = 0; index < Items.Count; index++)
        {
            var item = Items[index];
            _itemKeys[index] = ItemKeyExtractor(item);
            _itemSizes[index] = ItemSizeEstimator?.Invoke(item) ?? EstimatedItemSize;
        }
    }

    [JSInvokable]
    public void OnVirtualItemsChanged(VirtualItem[] virtualItems, double totalSize)
    {
        _virtualItems = virtualItems;
        _totalSize = totalSize;
        StateHasChanged();
    }

    public async ValueTask DisposeAsync()
    {
        _isDisposed = true;
        await ReleaseJsAsync();
    }

    /// <summary>
    /// Releases whatever JS state exists at this moment. Runs from <see cref="DisposeAsync"/>, and
    /// again from the first render when disposal overtook it, so it must be safe to run twice.
    /// </summary>
    private async Task ReleaseJsAsync()
    {
        // While the first render is still creating the instance, _selfRef is not this pass's to
        // release: the instance on its way was handed it and can call it the moment it exists. The
        // first render releases it once that instance has arrived and been disposed.
        var canReleaseSelfRef = !_isInitializing;

        // Taken out of the fields before the first await, so nothing else - the imperative API, or
        // the first render's pass - can reach an object while it is being released.
        var instance = _jsInstance;
        _jsInstance = null;
        var module = _jsModule;
        _jsModule = null;

        if (instance is not null)
        {
            try
            {
                await instance.InvokeVoidAsync("dispose");
                await instance.DisposeAsync();
            }
            catch (Exception exception) when (IsJsSideGone(exception))
            {
                LogTeardownFailure(exception, "disposing the JS instance");
            }
        }

        if (module is not null)
        {
            try
            {
                await module.DisposeAsync();
            }
            catch (Exception exception) when (IsJsSideGone(exception))
            {
                LogTeardownFailure(exception, "releasing the JS module");
            }
        }

        if (canReleaseSelfRef)
        {
            _selfRef?.Dispose();
            _selfRef = null;
        }
    }

    /// <summary>
    /// Whether an interop call failed during teardown only because the JS side is already gone.
    /// Nothing is left there to clean up, and letting the exception escape would skip the rest of
    /// the cleanup.
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><see cref="JSDisconnectedException"/>: the circuit or WebView is already torn down, and
    /// the JS objects went with it.</item>
    /// <item><see cref="ObjectDisposedException"/>: the JS runtime was already disposed during app
    /// shutdown.</item>
    /// <item><see cref="JSException"/>: the page no longer holds the object ("JS object instance with
    /// ID n does not exist"). When a BlazorWebView's page reloads, it is the reloaded page's attach
    /// request that disposes the previous page's renderer, so the call reaches a page that never
    /// created the object. Blazor reports that as a JSException, not as a disconnect.</item>
    /// <item><see cref="TaskCanceledException"/>: Blazor Server cancels a call that outlives
    /// <c>CircuitOptions.JSInteropDefaultCallTimeout</c>, i.e. the browser stopped answering.</item>
    /// </list>
    /// </remarks>
    private static bool IsJsSideGone(Exception exception)
    {
        return exception is JSDisconnectedException or ObjectDisposedException or JSException or TaskCanceledException;
    }

    /// <summary>Logs an interop failure that teardown deliberately does not let escape.</summary>
    /// <remarks>
    /// Debug for the known ways the JS side goes away: they happen routinely around page reloads and
    /// disconnects, and logged as errors every one would reach an app's error tracker - the noise
    /// that made the reported JSException visible in the first place. Anything else is a Warning,
    /// because that may be a genuine bug.
    /// </remarks>
    private void LogTeardownFailure(Exception exception, string step)
    {
        _logger.Log(
            IsJsSideGone(exception) ? LogLevel.Debug : LogLevel.Warning,
            exception,
            "AdaptiveVirtualize was disposed; ignoring a failure while {Step}",
            step);
    }
}
