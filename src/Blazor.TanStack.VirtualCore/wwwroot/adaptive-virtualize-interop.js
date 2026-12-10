'use strict';

// Relative, so the module resolves correctly under any <base href>. An absolute /_content/... path
// breaks the moment the app is hosted from a sub-path.
import {
	Virtualizer,
	observeElementOffset,
	observeElementRect,
	observeWindowOffset,
	observeWindowRect,
	elementScroll,
	windowScroll,
	measureElement,
	defaultRangeExtractor,
} from './tanstack-virtual-core.js';

export function create(rootElement, dotNetRef, itemKeys, itemSizes, estimatedItemSize, options) {
	// Blazor queues this call, so the element can already be gone by the time it runs - disposing
	// the component, swapping a route, or switching a story marshals the ElementReference as null.
	// Returning null instead of constructing leaves the caller's _jsInstance null, which every
	// method already guards against; throwing here would surface as an unhandled render exception
	// for a component that no longer exists.
	if (!rootElement || !rootElement.isConnected) {
		return null;
	}

	return new AdaptiveVirtualizeInstance(rootElement, dotNetRef, itemKeys, itemSizes, estimatedItemSize, options);
}

/**
 * Blazor's interop serializer emits every unset nullable as JSON null. Passing those straight
 * through would override virtual-core's own defaults with null, so unset members are dropped rather
 * than forwarded. The members that need reshaping are handled by the caller, not here.
 */
function compact(source) {
	const result = {};
	if (!source) {
		return result;
	}

	for (const [key, value] of Object.entries(source)) {
		if (value !== null && value !== undefined) {
			result[key] = value;
		}
	}

	return result;
}

/**
 * The key of the item a row renders. Contract with AdaptiveVirtualize.razor, which writes it on every
 * row; syncRenderedRows and the resize measurement read it to tell whether a row belongs to the item
 * set this instance holds.
 */
const KEY_ATTRIBUTE = 'data-key';

/** Mirrors ToCss on the .NET side, so a row placed from either side carries the same value. */
function toCssNumber(value) {
	return Number(value.toFixed(4));
}

class AdaptiveVirtualizeInstance {
	// Keys and sizes arrive as two parallel arrays rather than one array of objects: this covers the
	// WHOLE item set, not just the rendered window, and it crosses the interop boundary as JSON. For
	// a few thousand items the object form cost that many allocations on the .NET side and a much
	// larger payload.
	constructor(rootElement, dotNetRef, itemKeys, itemSizes, estimatedItemSize, options) {
		this.rootElement = rootElement;
		this.dotNetRef = dotNetRef;
		this.itemKeys = itemKeys ?? [];
		this.itemSizes = itemSizes ?? [];
		// Every (key, size) pair sent so far, numbered in the order it arrived, which ItemSlotTable
		// mirrors on the .NET side so that setItems can send slot ids instead of keys. The arrays the
		// instance is created from are its first slots, slot i being item i.
		this.slotKeys = [...this.itemKeys];
		this.slotSizes = [...this.itemSizes];
		this.estimatedItemSize = estimatedItemSize;
		this.options = compact(options);
		this.scrollContainer = this.findScrollContainer(rootElement);
		this.measuredScrollMargin = Math.round(this.measureScrollMargin());
		this.lastVirtualItems = null;
		this.lastTotalSize = -1;
		this.lastScrollMargin = 0;
		this.suppressNotifications = false;
		this.pendingNotification = null;
		this.insideResizeObserver = false;
		// Keys already measured during the current item-set lifetime. measureElement forces a
		// layout (getBoundingClientRect), which on iOS WKWebView is 10-50x more expensive than on
		// Chrome. Skipping already-measured keys drops a scroll-time measure pass from 100-1000 ms
		// to a few ms: only freshly virtualized items pay the cost.
		this.measuredKeys = new Set();
		// Keys of rows still drawn from the item set setItems replaced. Such a row can resize unseen before
		// the render showing the new set lands - virtual-core drops a ResizeObserver entry whose index is
		// past the item count - so the measure pass after that render reads these off the rows.
		this.keysToRemeasure = new Set();

		this.virtualizer = new Virtualizer(this.buildVirtualizerOptions());

		this.virtualizer._willUpdate();
		this.cleanupMount = this.virtualizer._didMount();

		// virtual-core re-issues a scroll write the browser clamped - the end anchor pushing past a
		// container that has not grown yet - from _willUpdate, which its framework adapters call
		// after every commit. Here the container is sized by a Blazor render one interop round-trip
		// after onChange, so the container resizing is that commit.
		this.containerObserver = typeof ResizeObserver === 'function'
			? new ResizeObserver(() => {
				this.markInsideResizeObserver();
				const isScrollMarginChanged = this.refreshScrollMargin();
				this.virtualizer._willUpdate();
				if (isScrollMarginChanged) {
					this.notifyChange();
				}
			})
			: null;
		this.containerObserver?.observe(rootElement);
		this.elementsObservedAbove = new Set();
		this.scrollMarginFrame = 0;
		this.contentAboveObserver = typeof MutationObserver === 'function'
			? new MutationObserver(records => {
				for (const record of records) {
					for (const removedNode of record.removedNodes) {
						if (this.elementsObservedAbove.delete(removedNode)) {
							this.containerObserver?.unobserve(removedNode);
						}
					}
				}
				this.observeContentAbove();
				this.scheduleScrollMarginRefresh();
			})
			: null;
		this.observeContentAbove();

		// A .NET render can still be carrying placements older than the ones syncRenderedRows has
		// already applied, and writing them would move the rows back until the next round trip. The
		// observer runs before the browser paints, so the stale value is never seen. Its own writes
		// come back here too and change nothing the second time.
		this.rowObserver = typeof MutationObserver === 'function'
			? new MutationObserver(records => {
				if (records.some(record => record.target === rootElement || record.target.parentElement === rootElement)) {
					this.syncRenderedRows();
				}
			})
			: null;
		this.rowObserver?.observe(rootElement, {
			childList: true,
			subtree: true,
			attributes: true,
			attributeFilter: ['style', this.options.indexAttribute ?? 'data-index', KEY_ATTRIBUTE],
		});

		this.notifyChange();
	}

	get isWindowScroller() {
		return this.options.useWindowScroller === true;
	}

	/**
	 * Maps the wrapper's option object onto virtual-core's. The members virtual-core needs as
	 * functions are supplied here rather than marshalled from .NET, because they are called on
	 * every scroll frame and an interop round-trip per frame would dominate the cost.
	 */
	buildVirtualizerOptions() {
		const {
			useWindowScroller,
			alwaysRenderedIndexes,
			overscanLeading,
			overscanTrailing,
			followOnAppend,
			laneAssignmentMode,
			anchorTo,
			scrollMargin,
			...passThrough
		} = this.options;

		const resolved = {
			...passThrough,
			scrollMargin: Number.isFinite(scrollMargin) ? scrollMargin : this.measuredScrollMargin,
			count: this.itemKeys.length,
			estimateSize: (index) => this.itemSizes[index] ?? this.estimatedItemSize,
			getItemKey: (index) => this.itemKeys[index] ?? String(index),
			measureElement: (element, entry, instance) => {
				if (entry) {
					this.markInsideResizeObserver();
					const renderedKey = element.getAttribute(KEY_ATTRIBUTE);
					const index = Number(element.getAttribute(this.options.indexAttribute ?? 'data-index'));
					const heldItem = instance.measurementsCache[index];
					if (renderedKey !== null && heldItem && renderedKey !== this.itemKeys[index]) {
						// The row was rendered from an item set other than the one this instance holds, so its
						// index belongs to another item here, and virtual-core would record the size
						// under that item's key - the likely way an exercise row once ended up with a section
						// header's 38px and overlapped the row below for good. Report the size already held for
						// the index instead, and keep the row's own size under its own key: the render that shows
						// the row in this instance's set reuses the element, and the measure pass after it answers
						// from the cache, so a size dropped here would not be read again.
						if (instance.options.useCachedMeasurements) {
							this.measuredKeys.delete(renderedKey);
						} else {
							this.setMeasuredSize(renderedKey, measureElement(element, entry, instance), -1);
						}
						return instance.itemSizeCache.get(heldItem.key) ?? heldItem.size;
					}
					// A ResizeObserver measurement is as fresh as one from measureRenderedRows, and setItems
					// keeps only the sizes of keys recorded as measured. Without this, a row that grew right
					// after InvalidateItemSize - a group expanding - lost its new size to the next setItems
					// and fell back to the estimate until measureRenderedRows ran, half a round trip later.
					if (renderedKey !== null && renderedKey === this.itemKeys[index]) {
						this.measuredKeys.add(renderedKey);
					}
				}
				return measureElement(element, entry, instance);
			},
			onChange: () => this.notifyChange(),
		};

		// The scroll margin is re-measured before virtual-core takes each scroll offset, so the rows it picks for
		// that offset are the ones in view even when content above the list changed size since the last one.
		const observeOffsetWithScrollMargin = observe => (instance, callback) => observe(instance, (...offsetArguments) => {
			this.refreshScrollMargin();
			callback(...offsetArguments);
		});

		if (this.isWindowScroller) {
			resolved.getScrollElement = () => globalThis;
			resolved.observeElementOffset = observeOffsetWithScrollMargin(observeWindowOffset);
			resolved.observeElementRect = observeWindowRect;
			resolved.scrollToFn = windowScroll;
		} else {
			resolved.getScrollElement = () => this.scrollContainer;
			resolved.observeElementOffset = observeOffsetWithScrollMargin(observeElementOffset);
			resolved.observeElementRect = (instance, callback) => observeElementRect(instance, rect => {
				this.markInsideResizeObserver();
				callback(rect);
			});
			resolved.scrollToFn = elementScroll;
		}

		// Enums cross interop as their C# names; virtual-core wants its own lowercase literals.
		if (laneAssignmentMode) {
			resolved.laneAssignmentMode = laneAssignmentMode.toLowerCase();
		}
		if (anchorTo) {
			resolved.anchorTo = anchorTo.toLowerCase();
		}
		// Upstream types this as `boolean | ScrollBehavior`, which the wrapper flattens into one
		// enum. 'None' is the false arm; everything else is the behaviour string.
		if (followOnAppend) {
			resolved.followOnAppend = followOnAppend === 'None' ? false : followOnAppend.toLowerCase();
		}

		// rangeExtractor is a JS function called on every range computation, so it cannot be
		// marshalled to .NET without an interop round-trip per scroll frame. Both wrapper features
		// that shape the range - the always-rendered indices and the directional overscan - are
		// therefore compiled into the single extractor upstream allows.
		const pinnedIndexes = Array.isArray(alwaysRenderedIndexes) ? alwaysRenderedIndexes : [];
		const hasDirectionalOverscan = Number.isFinite(overscanLeading) || Number.isFinite(overscanTrailing);

		if (pinnedIndexes.length > 0 || hasDirectionalOverscan) {
			resolved.rangeExtractor = (range) => {
				const windowIndexes = hasDirectionalOverscan
					? this.extractDirectionalRange(range, overscanLeading, overscanTrailing)
					: defaultRangeExtractor(range);

				if (pinnedIndexes.length === 0) {
					return windowIndexes;
				}

				const indexes = new Set([...pinnedIndexes, ...windowIndexes]);
				return [...indexes].filter(i => i >= 0 && i < range.count).sort((a, b) => a - b);
			};
		}

		return resolved;
	}

	/**
	 * defaultRangeExtractor, but spending more of the budget on the side the user is heading towards.
	 *
	 * Deliberately NOT gated on isScrolling, the way react-window's _getRangeToRender is. React
	 * re-renders when its isScrolling state flips, so its range genuinely recomputes at rest;
	 * virtual-core memoizes getVirtualIndexes on [rangeExtractor, overscan, count, startIndex,
	 * endIndex, lanes] and isScrolling is not among them, so an extractor that read it would keep
	 * returning the scrolling-time answer until the visible range moved again. The bias would then
	 * silently outlive the scroll - the opposite of what gating it was meant to achieve.
	 *
	 * The trailing count is what makes that safe: it is a floor held at all times, not a value that
	 * lapses. Leave it at overscan and reversing is never worse than a symmetric window; the leading
	 * side is then pure profit.
	 */
	extractDirectionalRange(range, leading, trailing) {
		// Counted in rows of `lanes` items, as defaultRangeExtractor has done since virtual-core
		// 3.19.0. Counting items would leave the edge rows partly rendered, buffering some lanes
		// less than others.
		const lanes = Math.max(range.lanes ?? 1, 1);
		const resolve = (value) => (Number.isFinite(value) ? value : range.overscan) * lanes;
		const leadingCount = resolve(leading);
		const trailingCount = resolve(trailing);

		// A list that has never scrolled reports no direction. Treating that as forward puts the
		// bigger buffer below, which is where a first scroll almost always goes.
		// virtual-core also computes a range from inside its own constructor, before the assignment
		// in ours has run, so this can genuinely be undefined on the very first call.
		const isBackward = this.virtualizer?.scrollDirection === 'backward';

		const start = Math.max(range.startIndex - (isBackward ? leadingCount : trailingCount), 0);
		const end = Math.min(range.endIndex + (isBackward ? trailingCount : leadingCount), range.count - 1);

		const indexes = [];
		for (let index = start; index <= end; index++) {
			indexes.push(index);
		}

		return indexes;
	}

	findScrollContainer(element) {
		// In window-scroller mode the scroll source is the window, so walking the ancestor chain
		// would pick a container that is then never used.
		if (this.isWindowScroller) {
			return document.scrollingElement || document.documentElement;
		}

		let current = element?.parentElement ?? null;
		while (current) {
			const overflowY = window.getComputedStyle(current).overflowY;
			const overflowX = window.getComputedStyle(current).overflowX;
			const scrolls = (overflow) => overflow === 'auto' || overflow === 'scroll';
			if (scrolls(overflowY) || scrolls(overflowX)) {
				return current;
			}
			current = current.parentElement;
		}
		return document.scrollingElement || document.documentElement;
	}

	/**
	 * How far into its scroll container the list starts, along the scroll axis and from where reading starts:
	 * what virtual-core takes as scrollMargin and subtracts from the scroll offset to pick the rows in view. Content
	 * above the list in the same scroller puts it there - a heading, a search field, a group of other rows - and
	 * left at 0 the rows picked are that much further down the list than the ones in view, which then show as an
	 * empty stretch. Measured rather than asked for, because the caller never sees which container this instance
	 * scrolls in, and content above the list changes size as it pleases.
	 */
	measureScrollMargin() {
		const { horizontal, isRtl } = this.options;
		const container = this.scrollContainer;
		const rootRect = this.rootElement.getBoundingClientRect();

		// The document's own scroller moves with what it scrolls, so its rect is no fixed edge to measure from. A body
		// that scrolls itself, inside a pinned html, is an element scroller like any other.
		if (this.isWindowScroller || container === document.scrollingElement) {
			if (!horizontal) {
				return rootRect.top + window.scrollY;
			}

			return isRtl
				? document.documentElement.clientWidth - rootRect.right - window.scrollX
				: rootRect.left + window.scrollX;
		}

		const containerRect = container.getBoundingClientRect();
		if (!horizontal) {
			return rootRect.top - containerRect.top - container.clientTop + container.scrollTop;
		}

		// Under RTL reading starts at the right edge, and scrollLeft runs from 0 down into negative values.
		return isRtl
			? containerRect.left + container.clientLeft + container.clientWidth - rootRect.right - container.scrollLeft
			: rootRect.left - containerRect.left - container.clientLeft + container.scrollLeft;
	}

	/**
	 * Measures the scroll margin again and hands a change to virtual-core, unless the options set one. Returns
	 * whether it changed: that moves every row's place in the scroll container, and with it the rows in view.
	 */
	refreshScrollMargin() {
		if (Number.isFinite(this.options.scrollMargin)) {
			return false;
		}

		// Moves of under a pixel are left alone: a margin near a half pixel would otherwise round to the next whole
		// value and back from one read to the next, and every change recomputes each row's place.
		const measuredScrollMargin = this.measureScrollMargin();
		if (Math.abs(measuredScrollMargin - this.virtualizer.options.scrollMargin) < 1) {
			return false;
		}

		const scrollMargin = Math.round(measuredScrollMargin);
		this.measuredScrollMargin = scrollMargin;
		this.virtualizer.setOptions({ ...this.virtualizer.options, scrollMargin });
		return true;
	}

	/**
	 * Content above the list changing size moves the list within its scroll container without resizing the list
	 * itself, and with no scroll event either. Watched for it: the list's ancestors up to the scroller, which grow
	 * and shrink with what they hold, and at each of those levels the elements before it, whose parent may keep
	 * its size - the scroller always does. Called again whenever elements are added or removed at those levels,
	 * so an element inserted above the list is watched too. Their border boxes are watched, so padding and borders
	 * count; a margin changing, or text edited in place directly in the scroller, is only noticed on the next scroll.
	 */
	observeContentAbove() {
		if (!this.containerObserver) {
			return;
		}

		const observe = element => {
			if (!this.elementsObservedAbove.has(element)) {
				this.elementsObservedAbove.add(element);
				this.containerObserver.observe(element, { box: 'border-box' });
			}
		};
		for (let element = this.rootElement; element.parentElement && element !== this.scrollContainer; element = element.parentElement) {
			if (element !== this.rootElement) {
				observe(element);
			}
			for (let sibling = element.previousElementSibling; sibling; sibling = sibling.previousElementSibling) {
				observe(sibling);
			}
			this.contentAboveObserver?.observe(element.parentElement, { childList: true });
		}
	}

	/**
	 * Re-measures the scroll margin on the next frame, once for any number of calls before it. For DOM changes, which
	 * can come several to a render: a layout read straight after each would force a layout per change.
	 */
	scheduleScrollMarginRefresh() {
		if (this.scrollMarginFrame) {
			return;
		}

		this.scrollMarginFrame = requestAnimationFrame(() => {
			this.scrollMarginFrame = 0;
			const isScrollMarginChanged = this.refreshScrollMargin();
			if (isScrollMarginChanged) {
				this.notifyChange();
			}
		});
	}

	setOptions(newOptions) {
		this.options = compact(newOptions);
		this.virtualizer.setOptions(this.buildVirtualizerOptions());
		// The last measurement may be for an axis or a direction the new options no longer use.
		this.refreshScrollMargin();
		// _willUpdate is the ONLY place virtual-core resolves getScrollElement() and attaches its
		// rect and offset observers, and it early-returns unless the element identity changed.
		// Upstream's own framework adapters call it on every render; calling it once at construction
		// is not enough. Without this, `enabled` flipping back to true never re-attaches the
		// observers and the list stays frozen at zero items - silently, with no error.
		this.virtualizer._willUpdate();
		this.virtualizer.measure();
		this.measuredKeys.clear();
		this.notifyChange();
	}

	/**
	 * Called from every ResizeObserver callback that can end in a notification. Blazor WebAssembly
	 * runs the .NET handler of invokeMethodAsync - and the render it queues - synchronously, so a
	 * notification sent from inside the callback rewrites the DOM in the middle of the browser's
	 * resize-observation step. Rows that render adds or resizes can only be observed a frame later,
	 * and the browser reports that as a window error, "ResizeObserver loop completed with
	 * undelivered notifications", which error trackers record. virtual-core 3.19 measures a whole
	 * batch before notifying, which made it far more frequent than under 3.17.
	 *
	 * The flag lasts until the callback returns - the microtask - and notifyChange sends anything
	 * raised meanwhile one task later, as a single notification.
	 */
	markInsideResizeObserver() {
		if (!this.insideResizeObserver) {
			this.insideResizeObserver = true;
			queueMicrotask(() => { this.insideResizeObserver = false; });
		}
	}

	notifyChange() {
		if (this.suppressNotifications) {
			return;
		}

		this.syncRenderedRows();

		if (this.insideResizeObserver) {
			if (this.pendingNotification === null) {
				this.pendingNotification = setTimeout(() => {
					this.pendingNotification = null;
					this.notifyChange();
				}, 0);
			}
			return;
		}

		clearTimeout(this.pendingNotification);
		this.pendingNotification = null;

		const virtualItems = this.virtualizer.getVirtualItems();
		const totalSize = this.virtualizer.getTotalSize();
		// virtual-core places rows within the scroll container, the render within the list.
		const { scrollMargin } = this.virtualizer.options;

		if (totalSize === this.lastTotalSize &&
			this.areVirtualItemsEqual(virtualItems, scrollMargin, this.lastVirtualItems, this.lastScrollMargin)) {
			return;
		}

		this.lastVirtualItems = virtualItems;
		this.lastTotalSize = totalSize;
		this.lastScrollMargin = scrollMargin;

		this.dotNetRef.invokeMethodAsync(
			'OnVirtualItemsChanged',
			virtualItems.map(virtualItem => toPayload(virtualItem, scrollMargin)),
			totalSize);
	}

	/**
	 * Moves the rendered rows to where the virtualizer now places them, without waiting for .NET.
	 *
	 * Placements otherwise reach the DOM only through a .NET render, one interop round trip after the
	 * virtualizer computed them - ~250 ms on a mid-range Android phone (Samsung A53). For that long a
	 * row that grew paints over the rows below it, and after an item-set change every row whose index
	 * moved stays hidden. The virtualizer learns a new size inside the ResizeObserver callback, before
	 * the frame is painted, so moving the rows here shows them in place in the very frame the row grew.
	 *
	 * A row is touched only when the key it renders is the key the virtualizer holds for its index.
	 * A row .NET drew from an item set this instance has not received yet is left as .NET drew it, and
	 * so is one .NET hid - until setItems brings the set it belongs to, which is also when it is shown.
	 * Only the transform and the cross-axis offset change, neither of which resizes the row, so this
	 * cannot set off another resize observation. The container's size is left to .NET: resizing it
	 * from inside the callback would.
	 */
	syncRenderedRows() {
		const { horizontal, isRtl, scrollMargin } = this.virtualizer.options;
		const lanes = Math.max(this.virtualizer.options.lanes ?? 1, 1);
		const measurements = this.virtualizer.getMeasurements();
		// While virtual-core holds a scroll correction the element cannot take yet (an iOS touch or its momentum, or a
		// bounce past an edge), it shifts getVirtualItems() and getTotalSize() by it so the rows on screen stay put, and
		// writes it once the element can. The measurements keep the layout positions. Every item is shifted by the same
		// amount, so the first one tells it.
		const [firstVirtualItem] = this.virtualizer.getVirtualItems();
		const heldCorrection = firstVirtualItem
			? measurements[firstVirtualItem.index].start - firstVirtualItem.start
			: 0;

		for (const row of this.rootElement.children) {
			const index = this.indexOfCurrentRow(row);
			const measurement = measurements[index];
			if (!measurement) {
				continue;
			}

			const start = toCssNumber(measurement.start - heldCorrection - scrollMargin);
			const transform = horizontal
				? `translateX(${isRtl ? '-' : ''}${start}px)`
				: `translateY(${start}px)`;
			if (row.style.transform !== transform) {
				row.style.transform = transform;
			}

			if (lanes > 1) {
				const crossStart = `${toCssNumber((measurement.lane ?? 0) * (100 / lanes))}%`;
				const crossProperty = horizontal ? 'top' : 'left';
				if (row.style[crossProperty] !== crossStart) {
					row.style[crossProperty] = crossStart;
				}
			}

			if (row.style.visibility === 'hidden') {
				row.style.visibility = '';
			}
		}
	}

	/**
	 * The index of a rendered row, or -1 when the key it renders is not the key this instance holds for
	 * that index: the row is from another item set - the one setItems has just replaced, until the render
	 * showing the new one lands, or a newer one when the set changed while the instance was being created.
	 */
	indexOfCurrentRow(row) {
		const indexText = row.getAttribute(this.options.indexAttribute ?? 'data-index');
		const key = row.getAttribute(KEY_ATTRIBUTE);
		if (indexText === null || key === null) {
			return -1;
		}

		const index = Number(indexText);
		return this.itemKeys[index] === key
			? index
			: -1;
	}

	/**
	 * Compares the placements within the list, which is what .NET renders from: a change of the scroll margin alone
	 * moves every start in the scroll container and none in the list.
	 */
	areVirtualItemsEqual(a, aScrollMargin, b, bScrollMargin) {
		if (a === b && aScrollMargin === bScrollMargin) return true;
		if (!a || !b) return false;
		if (a.length !== b.length) return false;
		for (let i = 0; i < a.length; i++) {
			// The key must be compared too. When two item sets produce the same geometry but a
			// different item at the same index, index/start/size all match while the item's identity
			// changed. Without the key check notifyChange bails, .NET keeps stale placements, and
			// the render loop skips the slot on the key mismatch until some later scroll happens to
			// produce different geometry. Lane matters for the same reason under multi-lane layouts.
			if (a[i].index !== b[i].index ||
				a[i].start - aScrollMargin !== b[i].start - bScrollMargin ||
				a[i].size !== b[i].size ||
				a[i].lane !== b[i].lane ||
				a[i].key !== b[i].key) {
				return false;
			}
		}
		return true;
	}

	measureRenderedRows() {
		const attribute = this.options.indexAttribute ?? 'data-index';
		const elements = this.rootElement.querySelectorAll(`[${attribute}]`);
		if (elements.length === 0) {
			return;
		}

		// Suppress per-element onChange so we don't fire one .NET round-trip per measured item. The
		// virtualizer calls onChange synchronously inside measureElement whenever a size differs
		// from cache, which is 5-10 callbacks per render pass - each one a separate Blazor render.
		// A single notify is flushed at the end instead.
		this.suppressNotifications = true;
		try {
			elements.forEach(el => {
				const indexAttr = el.getAttribute(attribute);
				const index = indexAttr !== null ? parseInt(indexAttr, 10) : -1;
				const key = index >= 0 ? this.itemKeys[index] : undefined;
				// An empty string is a valid key: compared to undefined, never tested for truthiness.
				if (key !== undefined &&
					this.keysToRemeasure.has(key) &&
					el.getAttribute(KEY_ATTRIBUTE) === key &&
					!this.virtualizer.options.useCachedMeasurements) {
					this.keysToRemeasure.delete(key);
					this.remeasureRow(el, key, index);
					return;
				}
				if (key !== undefined && this.measuredKeys.has(key)) {
					// A row measured before still has to be registered when it is rendered in a new element - again
					// after it left the range, or replaced. virtual-core takes the first ResizeObserver report of an
					// element it sees for the first time under a key it holds a size for as a first measurement, which
					// corrects a size the row changed to while it was out of the range. Registered later, on a tap that
					// invalidates it, the element would carry that into the growth the tap causes, and a row spanning
					// the top of the viewport would pull the content by it. For a key with a size held, measureElement
					// answers from the cache, so this reads no layout.
					if (this.virtualizer.elementsCache.get(key) !== el) {
						this.virtualizer.measureElement(el);
					}
					return;
				}
				this.virtualizer.measureElement(el);
				if (key !== undefined) {
					this.measuredKeys.add(key);
				}
			});
		} finally {
			this.suppressNotifications = false;
		}

		this.notifyChange();
	}

	/**
	 * Replaces the item set. It arrives as slots rather than keys - see ItemSlotTable on the .NET
	 * side: the slots this call appends to the table (dropping the table first on isTableReset),
	 * then the set as slot ids, where a negative entry -n continues the previous slot with the next
	 * n. A null order is the set this instance already holds.
	 */
	setItems(order, newSlotKeys, newSlotSizes, isTableReset) {
		if (isTableReset) {
			this.slotKeys = [];
			this.slotSizes = [];
		}
		for (let index = 0; index < newSlotKeys.length; index++) {
			this.slotKeys.push(newSlotKeys[index]);
			this.slotSizes.push(newSlotSizes[index]);
		}

		const newItemKeys = order === null ? this.itemKeys : [];
		const newItemSizes = order === null ? this.itemSizes : [];
		let slot = -1;
		for (const entry of order ?? []) {
			const firstSlot = entry < 0 ? slot + 1 : entry;
			const lastSlot = entry < 0 ? slot - entry : entry;
			for (slot = firstSlot; slot <= lastSlot; slot++) {
				newItemKeys.push(this.slotKeys[slot]);
				newItemSizes.push(this.slotSizes[slot]);
			}
			slot = lastSlot;
		}

		// Snapshot existing per-key measurements before measure() wipes them. An item-set change
		// (a filter swap, an inserted child row) must not cost the measurements of items whose
		// content did not change - otherwise expanding a group clears the group's measured size,
		// falls back to the estimate, and the inserted items land on top of the group's bottom edge
		// until the next measure pass.
		const sizeSnapshot = this.virtualizer.itemSizeCache instanceof Map
			? new Map(this.virtualizer.itemSizeCache)
			: new Map();

		this.itemKeys = newItemKeys ?? [];
		this.itemSizes = newItemSizes ?? [];

		// Drop measured-key tracking for keys no longer present. Their itemSizeCache entries are
		// simply not restored below, which evicts them.
		const newKeys = new Set(this.itemKeys);
		for (const key of [...this.measuredKeys]) {
			if (!newKeys.has(key)) {
				this.measuredKeys.delete(key);
			}
		}
		for (const key of [...this.keysToRemeasure]) {
			if (!newKeys.has(key)) {
				this.keysToRemeasure.delete(key);
			}
		}
		for (const row of this.rootElement.children) {
			const key = row.getAttribute(KEY_ATTRIBUTE);
			if (key !== null && newKeys.has(key) && this.indexOfCurrentRow(row) < 0) {
				this.keysToRemeasure.add(key);
			}
		}

		this.virtualizer.setOptions({
			...this.virtualizer.options,
			count: this.itemKeys.length,
		});

		// measure() does two things: it reassigns itemSizeCache to an empty Map, and it
		// SYNCHRONOUSLY notifies. The notify is the trap - at that moment the cache is empty, so
		// getVirtualItems falls back to estimates and ships estimate-based positions to .NET,
		// before the restore below has run. Suppress that notify, restore, then notify once, so
		// .NET only ever sees placements computed from the preserved measurements.
		this.suppressNotifications = true;
		try {
			this.virtualizer.measure();
		} finally {
			this.suppressNotifications = false;
		}

		if (this.virtualizer.itemSizeCache instanceof Map) {
			for (const [key, size] of sizeSnapshot) {
				if (newKeys.has(key) && this.measuredKeys.has(key)) {
					this.virtualizer.itemSizeCache.set(key, size);
				}
			}
			// The virtualizer memoizes measurements on [measurementOptions, itemSizeCacheVersion].
			// Writing straight into the Map leaves that version untouched, so the memo can serve a
			// result computed from the empty cache measure() just installed. measure() happens to
			// bump the version first today, which makes the restore work by ordering rather than by
			// contract - bump it explicitly so a reordering upstream cannot silently break this.
			this.virtualizer.itemSizeCacheVersion++;
		}

		// _willUpdate is also the CONSUMER of pendingScrollAnchor, which setOptions fills when
		// anchorTo / followOnAppend react to the count and edge-key change above - the follow is
		// only scheduled there, and _willUpdate is where scrollToEnd actually runs. Upstream's
		// framework adapters call _willUpdate on every render; without this call a chat-style list
		// schedules the follow and silently drops it, staying put while items append below.
		// Called after the cache restore so the scroll target is computed from real measurements.
		this.virtualizer._willUpdate();

		this.notifyChange();
	}

	/**
	 * Records a size read off a rendered row under the row's own key, and moves the rows when it changed.
	 * virtual-core answers a measurement without a ResizeObserver entry from its cache, so a size that is
	 * not recorded there is not read off the row again. index is the row's index in this instance's item
	 * set, or -1 for a row still drawn from the set setItems replaced.
	 */
	setMeasuredSize(key, size, index) {
		this.measuredKeys.add(key);
		if (!(this.virtualizer.itemSizeCache instanceof Map)) {
			return;
		}

		if (index >= 0) {
			// Through virtual-core, which also corrects the scroll offset when a row above the viewport
			// changes size. It records nothing for a size equal to the estimate an unmeasured row is placed
			// by, and setItems keeps only cached sizes, so that one is stored here.
			this.refreshMeasurements();
			this.virtualizer.resizeItem(index, size);
			if (!this.virtualizer.itemSizeCache.has(key)) {
				this.virtualizer.itemSizeCache.set(key, size);
			}
			return;
		}

		const cache = this.virtualizer.itemSizeCache;
		if (cache.get(key) === size) {
			return;
		}

		cache.set(key, size);
		// virtual-core recomputes positions from the lowest index it saw change, and a resize of a later
		// row earlier in the same ResizeObserver batch can have left that past this key's index.
		this.virtualizer.pendingMin = 0;
		this.virtualizer.itemSizeCacheVersion++;
		this.notifyChange();
	}

	/**
	 * Measures a rendered row of this instance's item set by reading the row, and has virtual-core
	 * observe it from then on - its measureElement without a ResizeObserver entry answers from the cache.
	 */
	remeasureRow(row, key, index) {
		this.virtualizer.measureElement(row);
		this.setMeasuredSize(key, this.virtualizer.options.horizontal ? row.offsetWidth : row.offsetHeight, index);
	}

	/**
	 * Called when an item's content is about to change shape while its key stays the same (a group
	 * toggling collapsed/expanded changes its size by 100+px without changing identity), so that
	 * setItems does not preserve a measurement that is about to go stale.
	 *
	 * A row on screen is measured as it is rendered right now rather than dropped: .NET sends the item
	 * set ahead of the render that shows the change, and falling back to the estimate there moved every
	 * row below to where the estimate put them, around a row that had not changed yet. virtual-core's
	 * ResizeObserver measures the row again the moment its content does change.
	 *
	 * A row that is not rendered keeps the size it was last measured at: dropping it moved the rows in view
	 * by the difference to the estimate when the row was above them, with no scroll correction. The row is
	 * registered when it is rendered again, and virtual-core takes its first ResizeObserver report as a first
	 * measurement and corrects the scroll position for it. Under useCachedMeasurements virtual-core never
	 * reads a row's size, so there the size is dropped and the estimate stands in until it is measured.
	 */
	invalidateItemSize(key) {
		if (this.virtualizer.options.useCachedMeasurements) {
			this.measuredKeys.delete(key);
			if (this.virtualizer.itemSizeCache instanceof Map) {
				this.virtualizer.itemSizeCache.delete(key);
				this.virtualizer.itemSizeCacheVersion++;
			}
			return;
		}

		const row = [...this.rootElement.children]
			.find(element => element.getAttribute(KEY_ATTRIBUTE) === key && this.indexOfCurrentRow(element) >= 0);
		if (row) {
			this.remeasureRow(row, key, this.indexOfCurrentRow(row));
		}
	}

	scrollToIndex(index, align, behavior) {
		this.virtualizer.scrollToIndex(index, { align, behavior });
	}

	scrollToOffset(offset, align, behavior) {
		this.virtualizer.scrollToOffset(offset, { align, behavior });
	}

	scrollToEnd(behavior) {
		this.virtualizer.scrollToEnd({ behavior });
	}

	scrollBy(delta, behavior) {
		this.virtualizer.scrollBy(delta, { behavior });
	}

	cancelScroll() {
		this.virtualizer.cancelScroll();
	}

	resizeItem(index, size) {
		this.virtualizer.resizeItem(index, size);
	}

	measure() {
		this.measuredKeys.clear();
		this.virtualizer.measure();
		this.notifyChange();
	}

	getTotalSize() {
		return this.virtualizer.getTotalSize();
	}

	getVirtualIndexes() {
		return this.virtualizer.getVirtualIndexes();
	}

	getOffsetForIndex(index, align) {
		// Upstream returns [offset, alignment]; only the offset is meaningful to a caller.
		const result = this.virtualizer.getOffsetForIndex(index, align);
		return Array.isArray(result) ? result[0] : result;
	}

	getVirtualItemForOffset(offset) {
		const item = this.virtualizer.getVirtualItemForOffset(offset);
		return item ? toPayload(item) : null;
	}

	getDistanceFromEnd() {
		return this.virtualizer.getDistanceFromEnd();
	}

	getSnapshot() {
		// The range field lags behind exactly as measurementsCache does - see refreshMeasurements -
		// because calculateRange is the only thing that assigns it. It is memoized, and it brings the
		// measurements up to date as well. Not getVirtualIndexes, which also writes the range into
		// maybeNotify's dependencies, as if a render had already shown it.
		const range = this.virtualizer.calculateRange();
		return {
			scrollOffset: this.virtualizer.scrollOffset ?? 0,
			totalSize: this.virtualizer.getTotalSize(),
			// isScrolling and scrollDirection are plain properties, but isAtEnd is a METHOD taking
			// an optional threshold - reading it as a property yields the function object, which is
			// silently never === true, so the snapshot would report "not at end" forever.
			isScrolling: this.virtualizer.isScrolling === true,
			isAtEnd: typeof this.virtualizer.isAtEnd === 'function'
				? this.virtualizer.isAtEnd() === true
				: this.virtualizer.isAtEnd === true,
			scrollDirection: this.virtualizer.scrollDirection ?? null,
			startIndex: range ? range.startIndex : -1,
			endIndex: range ? range.endIndex : -1,
		};
	}

	takeSnapshot() {
		// measurementsCache is the array shape initialMeasurementsCache expects back, so a snapshot
		// taken here can be handed straight to a later mount.
		const measurements = this.refreshMeasurements() ?? [];
		return measurements.map(measurement => toPayload(measurement));
	}

	/**
	 * Brings virtual-core's measurementsCache up to date and returns it. The field only catches up
	 * when getMeasurements runs, which every notification normally makes happen - but notifyChange
	 * holds back one raised inside a ResizeObserver callback until the next task, and
	 * invalidateItemSize raises none. Until something does, the field still holds sizes the
	 * virtualizer has stopped using: a row a ResizeObserver has just re-measured, or one whose
	 * measurement was just evicted. getMeasurements is memoized, so this costs nothing when nothing
	 * changed.
	 */
	refreshMeasurements() {
		return this.virtualizer.getMeasurements();
	}

	dispose() {
		this.containerObserver?.disconnect();
		this.rowObserver?.disconnect();
		this.contentAboveObserver?.disconnect();
		this.elementsObservedAbove.clear();
		cancelAnimationFrame(this.scrollMarginFrame);
		clearTimeout(this.pendingNotification);
		if (this.cleanupMount) {
			try {
				this.cleanupMount();
			} catch (error) {
				// Not rethrown: .NET is disposing the component and has nothing to do about it, and
				// the instance is abandoned either way. A warning rather than an error, because an
				// error here would reach the app's error tracker for a list that is already gone.
				console.warn('AdaptiveVirtualize: virtual-core teardown failed', error);
			}
			this.cleanupMount = null;
		}
	}
}

/**
 * virtual-core keys can be number | string | bigint; .NET always reads them as string. offset is subtracted from
 * the start and the end: the scroll margin, for a placement within the list rather than within the scroll container.
 */
function toPayload(virtualItem, offset = 0) {
	return {
		index: virtualItem.index,
		start: virtualItem.start - offset,
		size: virtualItem.size,
		end: virtualItem.end - offset,
		lane: virtualItem.lane ?? 0,
		key: String(virtualItem.key),
	};
}
