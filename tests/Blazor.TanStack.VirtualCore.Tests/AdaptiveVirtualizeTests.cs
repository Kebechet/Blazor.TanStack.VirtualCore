using System.Globalization;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Shouldly;
using Xunit;
using TestContext = Bunit.TestContext;

namespace Kebechet.Blazor.TanStack.VirtualCore.Tests;

public class AdaptiveVirtualizeTests
{
	private const string _modulePath = "./_content/Kebechet.Blazor.TanStack.VirtualCore/adaptive-virtualize-interop.js";

	private static TestContext CreateContext()
	{
		var context = new TestContext();
		// The component imports its interop module and calls into it on first render. None of that
		// is under test here, so every call is stubbed.
		context.JSInterop.Mode = JSRuntimeMode.Loose;
		return context;
	}

	private static IRenderedComponent<AdaptiveVirtualize<string>> RenderWith(TestContext context, IReadOnlyList<string> items)
	{
		return context.RenderComponent<AdaptiveVirtualize<string>>(parameters => parameters
			.Add(p => p.Items, items)
			.Add(p => p.ItemKeyExtractor, (Func<string, string>) (x => x))
			.Add(p => p.ItemContent, (RenderFragment<string>) (item => builder =>
			{
				builder.OpenElement(0, "span");
				builder.AddContent(1, item);
				builder.CloseElement();
			})));
	}

	[Fact]
	public void Render_CommaDecimalCulture_StillEmitsDotSeparatedPixels()
	{
		// Arrange
		// cs-CZ uses a comma as the decimal separator. Formatting with the current culture would
		// emit translateY(12,5px), which the browser discards as an invalid declaration - every row
		// then renders at offset zero, stacked on the first.
		var originalCulture = CultureInfo.CurrentCulture;
		CultureInfo.CurrentCulture = new CultureInfo("cs-CZ");
		try
		{
			using var context = CreateContext();
			var component = RenderWith(context, ["a", "b"]);

			// Act
			component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
				[
					new VirtualItem { Index = 0, Start = 0, Size = 12.5, End = 12.5, Key = "a" },
					new VirtualItem { Index = 1, Start = 12.5, Size = 12.5, End = 25, Key = "b" },
				],
				totalSize: 25.5)).Wait();

			// Assert
			var markup = component.Markup;
			markup.ShouldContain("translateY(12.5px)");
			markup.ShouldContain("height:25.5px");
			markup.ShouldNotContain(",5px");
		}
		finally
		{
			CultureInfo.CurrentCulture = originalCulture;
		}
	}

	[Fact]
	public async Task Render_HorizontalRtl_PlacesItemsFromTheRightEdge()
	{
		// Arrange
		using var context = CreateContext();
		var component = RenderWith(context, ["a", "b"]);
		component.SetParametersAndRender(parameters => parameters
			.Add(p => p.Options, new VirtualizeOptions { IsHorizontal = true, IsRtl = true }));

		// Act
		await component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 12.5, End = 12.5, Key = "a" },
				new VirtualItem { Index = 1, Start = 12.5, Size = 12.5, End = 25, Key = "b" },
			],
			totalSize: 25));

		// Assert
		// virtual-core's offsets run from where reading starts, the right edge under IsRtl.
		var markup = component.Markup;
		markup.ShouldContain("right:0");
		markup.ShouldContain("translateX(-12.5px)");
		markup.ShouldNotContain("left:0");
	}

	[Fact]
	public void Render_KeyMismatchBetweenPlacementAndItem_RendersThatRowHidden()
	{
		// Arrange
		using var context = CreateContext();
		var component = RenderWith(context, ["a", "b"]);

		// Act
		// The placement for index 1 carries a key that no longer matches the item there - the item
		// set moved under it, so its offset is stale.
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" },
				new VirtualItem { Index = 1, Start = 10, Size = 10, End = 20, Key = "stale-key" },
			],
			totalSize: 20)).Wait();

		// Assert
		// Painting the stale placement would visibly misplace the row until the next JS round-trip,
		// so it is rendered - its component exists and can be measured - but not shown.
		component.Find("[data-index='0']").GetAttribute("style").ShouldNotContain("visibility:hidden");
		component.Find("[data-index='1']").GetAttribute("style").ShouldContain("visibility:hidden");
		component.Find("[data-index='1']").TextContent.ShouldBe("b");
	}

	[Fact]
	public void Render_FreshPlacementForAHiddenRow_ShowsIt()
	{
		// Arrange
		using var context = CreateContext();
		var component = RenderWith(context, ["a", "b"]);
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "stale-key" }],
			totalSize: 10)).Wait();

		// Act
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" }],
			totalSize: 10)).Wait();

		// Assert
		component.Find("[data-index='0']").GetAttribute("style").ShouldNotContain("visibility:hidden");
	}

	/// <summary>
	/// The JS side moves and shows a row before .NET answers only when the key the row renders is the
	/// key it holds for that index, so a hidden row has to carry the key of the item it actually renders,
	/// not the key of the stale placement it was drawn from.
	/// </summary>
	[Fact]
	public void Render_KeyMismatchBetweenPlacementAndItem_RowCarriesTheItemKey()
	{
		// Arrange
		using var context = CreateContext();
		var component = RenderWith(context, ["a", "b"]);

		// Act
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" },
				new VirtualItem { Index = 1, Start = 10, Size = 10, End = 20, Key = "stale-key" },
			],
			totalSize: 20)).Wait();

		// Assert
		component.Find("[data-index='0']").GetAttribute("data-key").ShouldBe("a");
		component.Find("[data-index='1']").GetAttribute("data-key").ShouldBe("b");
	}

	/// <summary>
	/// A filter or an inserted row changes the item set, and until JS sends fresh placements every
	/// index can carry a different key. Skipping those rows rendered none, so every row component -
	/// its videos, images and JS state - was disposed and built again one round trip later, even the
	/// rows that were in both sets. On an Android WebView that was ~350 components per keystroke.
	/// </summary>
	[Fact]
	public void ItemsChange_RowWhoseKeyStays_KeepsItsComponent()
	{
		// Arrange
		using var context = CreateContext();
		var initializedCount = new InitializedCount();
		var component = context.RenderComponent<AdaptiveVirtualize<string>>(parameters => parameters
			.Add(p => p.Items, ["a", "b", "c"])
			.Add(p => p.ItemKeyExtractor, (Func<string, string>) (x => x))
			.Add(p => p.ItemContent, (RenderFragment<string>) (item => builder =>
			{
				builder.OpenComponent<InitializationCountingRow>(0);
				builder.AddAttribute(1, nameof(InitializationCountingRow.Count), initializedCount);
				builder.CloseComponent();
			})));
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" },
				new VirtualItem { Index = 1, Start = 10, Size = 10, End = 20, Key = "b" },
				new VirtualItem { Index = 2, Start = 20, Size = 10, End = 30, Key = "c" },
			],
			totalSize: 30)).Wait();
		var initializedBeforeChange = initializedCount.Value;

		// Act
		// "a" filtered out: "b" and "c" move up one index each, so the placements JS last sent no
		// longer match any of them until it sends the next ones.
		component.SetParametersAndRender(parameters => parameters.Add(p => p.Items, ["b", "c"]));
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "b" },
				new VirtualItem { Index = 1, Start = 10, Size = 10, End = 20, Key = "c" },
			],
			totalSize: 20)).Wait();

		// Assert
		initializedBeforeChange.ShouldBe(3);
		initializedCount.Value.ShouldBe(3);
	}

	/// <summary>
	/// The rows a new item set moves render hidden until the JS side holds that set. Sent from
	/// OnAfterRenderAsync, the set reached JS only after the render did - on an Android WebView 50-220 ms
	/// later, and the WebView painted every row below an expanding group hidden in the meantime.
	/// </summary>
	[Fact]
	public void ItemsChange_SetItems_ReachesTheJSInstanceBeforeTheRenderThatShowsTheNewItems()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS();
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a", "b"]);
		component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" },
				new VirtualItem { Index = 1, Start = 10, Size = 10, End = 20, Key = "b" },
			],
			totalSize: 20)).Wait();
		List<string?>? renderedKeysWhenSetItemsArrived = null;
		instance.OnCall = identifier =>
		{
			if (identifier == "setItems")
			{
				renderedKeysWhenSetItemsArrived = component.FindAll("[data-key]")
					.Select(x => x.GetAttribute("data-key"))
					.ToList();
			}
		};

		// Act
		// "c" inserted after "a", the way an expanding group inserts its children.
		component.SetParametersAndRender(parameters => parameters.Add(p => p.Items, (IReadOnlyList<string>) ["a", "c", "b"]));

		// Assert
		renderedKeysWhenSetItemsArrived.ShouldBe(["a", "b"]);
		component.FindAll("[data-key]")
			.Select(x => x.GetAttribute("data-key"))
			.ShouldBe(["a", "c"]);
	}

	/// <summary>
	/// setItems reacts to the item count and edge keys through options such as FollowOnAppend, so when both change
	/// in one render the JS side has to hold the new options first - or an append follows, or fails to follow, the
	/// options it was meant to stop applying.
	/// </summary>
	[Fact]
	public void ItemsAndOptionsChange_SetOptions_ReachesTheJSInstanceBeforeSetItems()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS();
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		component.SetParametersAndRender(parameters => parameters
			.Add(p => p.Options, new VirtualizeOptions())
			.Add(p => p.Items, (IReadOnlyList<string>) ["a", "b"]));

		// Assert
		instance.Calls
			.Select(call => call.Identifier)
			.Where(identifier => identifier is "setOptions" or "setItems")
			.ShouldBe(["setOptions", "setItems"]);
	}

	private sealed class InitializedCount
	{
		public int Value { get; set; }
	}

	private sealed class InitializationCountingRow : ComponentBase
	{
		[Parameter] public InitializedCount Count { get; set; } = null!;

		protected override void OnInitialized()
		{
			Count.Value++;
		}
	}

	[Fact]
	public void Render_PlacementIndexOutsideItems_IsIgnoredInsteadOfThrowing()
	{
		// Arrange
		using var context = CreateContext();
		var component = RenderWith(context, ["a"]);

		// Act
		// Placements can arrive for an item set that has already shrunk, because the JS round-trip
		// is asynchronous. Indexing straight into Items here would throw during render.
		var render = () => component.InvokeAsync(() => component.Instance.OnVirtualItemsChanged(
			[
				new VirtualItem { Index = 0, Start = 0, Size = 10, End = 10, Key = "a" },
				new VirtualItem { Index = 7, Start = 70, Size = 10, End = 80, Key = "gone" },
			],
			totalSize: 80)).Wait();

		// Assert
		Should.NotThrow(render);
		component.Markup.ShouldContain(">a<");
	}

	[Fact]
	public void Render_BeforeAnyPlacementsArrive_RendersAnEmptySizedContainer()
	{
		// Arrange & Act
		using var context = CreateContext();
		var component = RenderWith(context, ["a", "b", "c"]);

		// Assert
		// Height stays 0 until the virtualizer reports a total, so the page must not reserve space
		// it cannot yet justify.
		component.Markup.ShouldContain("height:0px");
	}

	[Fact]
	public async Task CancelScroll_ReachesTheJSInstance()
	{
		// Arrange
		using var context = CreateContext();
		var module = context.JSInterop.SetupModule(_modulePath);
		var instance = module.SetupModule(invocation => invocation.Identifier == "create");
		var component = RenderWith(context, ["a"]);

		// Act
		await component.InvokeAsync(() => component.Instance.CancelScroll());

		// Assert
		instance.VerifyInvoke("cancelScroll");
	}

	[Fact]
	public async Task DisposeAsync_JSObjectAlreadyGoneFromThePage_DoesNotThrow()
	{
		// Arrange
		using var context = CreateContext();
		var log = new CapturingLogger();
		context.Services.AddSingleton<ILogger<AdaptiveVirtualize<string>>>(log);
		var module = context.JSInterop.SetupModule(_modulePath);
		var instance = module.SetupModule(invocation => invocation.Identifier == "create");
		instance.SetupVoid("dispose").SetException(new JSException("JS object instance with ID 20 does not exist (has it been disposed?)"));
		var component = RenderWith(context, ["a"]);

		// Act
		var dispose = () => component.InvokeAsync(async () => await component.Instance.DisposeAsync());

		// Assert
		await Should.NotThrowAsync(dispose);
		instance.VerifyInvoke("dispose");
		// Swallowed, but not silently: an expected teardown condition, so Debug rather than an error
		// an app's error tracker would report.
		log.Entries.ShouldContain(entry => entry.Level == LogLevel.Debug && entry.Exception is JSException);
	}

	[Theory]
	[InlineData("setOptions", false)]
	[InlineData("setItems", false)]
	[InlineData("measureRenderedRows", false)]
	[InlineData("setOptions", true)]
	[InlineData("setItems", true)]
	[InlineData("measureRenderedRows", true)]
	public async Task DisposeAsync_WhileARenderAwaitsTheJSInstance_ThatRenderGoesNoFurther(string callInFlight, bool callFails)
	{
		// Arrange
		using var context = CreateContext();
		var module = context.JSInterop.SetupModule(_modulePath);
		var instance = module.SetupModule(invocation => invocation.Identifier == "create");
		var heldCall = instance.SetupVoid(callInFlight, _ => true);
		var jsDispose = instance.SetupVoid("dispose");
		var component = RenderWith(context, ["a"]);
		var layoutMeasuredCount = 0;

		// New options and new items in one render: setOptions and setItems go out ahead of it, then
		// OnAfterRenderAsync awaits them, calls measureRenderedRows and then OnLayoutMeasured. The call
		// under test stays in flight; the others answer at once.
		component.SetParametersAndRender(parameters => parameters
			.Add(p => p.Options, new VirtualizeOptions())
			.Add(p => p.Items, (IReadOnlyList<string>) ["a", "b"])
			.Add(p => p.OnLayoutMeasured, (Func<Task>) (() =>
			{
				layoutMeasuredCount++;
				return Task.CompletedTask;
			})));

		// Act
		var disposal = component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		// In a reloaded BlazorWebView the call fails: the page it reaches no longer holds the instance.
		if (callFails)
		{
			heldCall.SetException(new JSException("JS object instance with ID 20 does not exist (has it been disposed?)"));
		}
		else
		{
			heldCall.SetVoidResult();
		}
		// The render's continuation was queued on the renderer's dispatcher by the line above, so a
		// no-op behind it only completes once that continuation has run.
		await component.InvokeAsync(() => { });
		jsDispose.SetVoidResult();
		await disposal;

		// Assert
		// Anything after the call in flight would go to an instance disposal is releasing. Depending on
		// how far disposal has got, that either reaches the instance after its dispose call or throws
		// on the render path - which the renderer reports, so both are checked.
		// setOptions and setItems both go out before the render, so only measureRenderedRows comes after
		// either of them.
		if (callInFlight != "measureRenderedRows")
		{
			instance.VerifyNotInvoke("measureRenderedRows");
		}

		layoutMeasuredCount.ShouldBe(0);
		context.Renderer.UnhandledException.IsCompleted.ShouldBeFalse();
	}

	[Theory]
	[InlineData(typeof(JSException), LogLevel.Debug)]
	[InlineData(typeof(JSDisconnectedException), LogLevel.Debug)]
	[InlineData(typeof(ObjectDisposedException), LogLevel.Debug)]
	[InlineData(typeof(TaskCanceledException), LogLevel.Debug)]
	[InlineData(typeof(InvalidOperationException), LogLevel.Warning)]
	public async Task ScrollToTop_StillInFlightWhenTheComponentIsDisposed_CompletesWithoutThrowing(Type failure, LogLevel expectedLogLevel)
	{
		// Arrange
		using var context = CreateContext();
		var log = new CapturingLogger();
		context.Services.AddSingleton<ILogger<AdaptiveVirtualize<string>>>(log);
		var instance = new FakeJS().Throwing("scrollToOffset", (Exception) Activator.CreateInstance(failure, "scroll failed")!);
		instance.Hold("scrollToOffset");
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		// Fired off and not awaited, the way an app scrolls a list back to the top after a filter change.
		Task scroll = null!;
		await component.InvokeAsync(() => { scroll = component.Instance.ScrollToTop(); });
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		instance.Answer("scrollToOffset");
		await component.InvokeAsync(() => { });

		// Assert
		// Thrown, it would reach a caller that did not await it only as an unobserved task exception.
		// Checked by status: Should.NotThrowAsync lets a canceled task through as "did not throw".
		scroll.Status.ShouldBe(TaskStatus.RanToCompletion);
		log.Entries.ShouldContain(entry => entry.Level == expectedLogLevel && entry.Exception != null && entry.Exception.GetType() == failure);
	}

	[Fact]
	public async Task GetSnapshot_StillInFlightWhenTheComponentIsDisposed_ReturnsNothing()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS().Throwing("getSnapshot", new JSException("JS object instance with ID 20 does not exist (has it been disposed?)"));
		instance.Hold("getSnapshot");
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		Task<VirtualizerSnapshot?> query = null!;
		await component.InvokeAsync(() => { query = component.Instance.GetSnapshot(); });
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		instance.Answer("getSnapshot");
		await component.InvokeAsync(() => { });

		// Assert
		// The same answer as a query made after disposal.
		query.Status.ShouldBe(TaskStatus.RanToCompletion);
		(await query).ShouldBeNull();
	}

	[Fact]
	public async Task ScrollToTop_JSFailsWhileTheComponentIsAlive_Throws()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS().Throwing("scrollToOffset", new JSException("scroll failed"));
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		var scroll = () => component.InvokeAsync(() => component.Instance.ScrollToTop());

		// Assert
		// Only disposal makes a failure expected; before it, it may be a genuine bug.
		await Should.ThrowAsync<JSException>(scroll);
	}

	[Fact]
	public async Task ScrollToTop_Called_ScrollsTheContainerToOffsetZero()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS();
		var module = new FakeJS().Returning("create", instance);
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		await component.InvokeAsync(() => component.Instance.ScrollToTop());

		// Assert
		// Not to row 0: with content above the list in the same scroller, the first row starts below the top, and a
		// reset after a new search would hide that content.
		var scroll = instance.Calls.Single(call => call.Identifier.StartsWith("scrollTo"));
		scroll.Identifier.ShouldBe("scrollToOffset");
		scroll.Args.ShouldBe([0d, "start", "instant"]);
	}

	[Fact]
	public async Task DisposeAsync_WhileTheModuleIsBeingImported_ReleasesItAndNeverCreatesAnInstance()
	{
		// Arrange
		using var context = CreateContext();
		var module = new FakeJS();
		var runtime = new FakeJS().Returning("import", module);
		runtime.Hold("import");
		context.Services.AddSingleton<IJSRuntime>(runtime);
		var component = RenderWith(context, ["a"]);

		// Act
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		runtime.Answer("import");
		await component.InvokeAsync(() => { });

		// Assert
		module.Calls.ShouldBeEmpty();
		module.IsReleased.ShouldBeTrue();
	}

	[Fact]
	public async Task DisposeAsync_WhileTheJSInstanceIsBeingCreated_ReleasesItOnceItArrives()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS();
		var module = new FakeJS().Returning("create", instance);
		module.Hold("create");
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);
		var selfRef = (DotNetObjectReference<AdaptiveVirtualize<string>>) module.Calls.Single().Args![1]!;

		// Act
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		// The instance on its way was constructed with this reference and can call it the moment it
		// exists, so disposal must not have released it yet.
		Should.NotThrow(() => selfRef.Value);
		module.Answer("create");
		await component.InvokeAsync(() => { });

		// Assert
		// Left unreleased, the instance keeps its scroll and resize observers attached for the life
		// of the page.
		instance.Calls.Select(call => call.Identifier).ShouldBe(["dispose"]);
		instance.IsReleased.ShouldBeTrue();
		module.IsReleased.ShouldBeTrue();
		Should.Throw<ObjectDisposedException>(() => selfRef.Value);
	}

	[Theory]
	[InlineData(typeof(TaskCanceledException), LogLevel.Debug)]
	[InlineData(typeof(JSException), LogLevel.Debug)]
	[InlineData(typeof(InvalidOperationException), LogLevel.Warning)]
	public async Task DisposeAsync_WhileTheJSInstanceIsBeingCreated_StillReleasesEverythingIfCreationFails(Type failure, LogLevel expectedLogLevel)
	{
		// Arrange
		using var context = CreateContext();
		var log = new CapturingLogger();
		context.Services.AddSingleton<ILogger<AdaptiveVirtualize<string>>>(log);
		var module = new FakeJS().Throwing("create", (Exception) Activator.CreateInstance(failure, "create failed")!);
		module.Hold("create");
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);
		var selfRef = (DotNetObjectReference<AdaptiveVirtualize<string>>) module.Calls.Single().Args![1]!;

		// Act
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());
		module.Answer("create");
		await component.InvokeAsync(() => { });

		// Assert
		// The JS runtime tracks the reference from the moment create was sent, so leaving it
		// unreleased pins the disposed component for as long as the runtime lives.
		Should.Throw<ObjectDisposedException>(() => selfRef.Value);
		module.IsReleased.ShouldBeTrue();
		// With the component gone the failure has nobody left to tell; letting it escape would only
		// surface as an unhandled render exception.
		context.Renderer.UnhandledException.IsCompleted.ShouldBeFalse();
		// But it is logged: Debug when it is one of the ways the JS side is known to go away,
		// Warning for anything else, which is the case that could be hiding a genuine bug.
		log.Entries.ShouldContain(entry => entry.Level == expectedLogLevel && entry.Exception != null && entry.Exception.GetType() == failure);
	}

	[Fact]
	public async Task Render_ParametersChangeWhileTheJSInstanceIsBeingCreated_ReachItOnceCreated()
	{
		// Arrange
		using var context = CreateContext();
		var instance = new FakeJS();
		var module = new FakeJS().Returning("create", instance);
		module.Hold("create");
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);

		// Act
		// Rendered while create is in flight, so OnAfterRenderAsync finds no instance to send them to.
		component.SetParametersAndRender(parameters => parameters
			.Add(p => p.Options, new VirtualizeOptions())
			.Add(p => p.Items, (IReadOnlyList<string>) ["a", "b"]));
		module.Answer("create");
		await component.InvokeAsync(() => { });

		// Assert
		// The instance was created from the item set and options of the first render, so without
		// these it keeps virtualizing the old item set until the next change happens to come along.
		instance.Calls.Select(call => call.Identifier).ShouldContain("setOptions");
		instance.Calls.Select(call => call.Identifier).ShouldContain("setItems");
	}

	[Fact]
	public async Task DisposeAsync_InteropCallsTimeOut_StillRunsTheRestOfTheCleanup()
	{
		// Arrange
		// What Blazor Server does to each call when the browser has stopped answering.
		var instance = new FakeJS().Throwing("dispose", new TaskCanceledException());
		var module = new FakeJS()
			.Returning("create", instance)
			.Throwing(nameof(IAsyncDisposable.DisposeAsync), new TaskCanceledException());
		using var context = CreateContext();
		context.Services.AddSingleton<IJSRuntime>(new FakeJS().Returning("import", module));
		var component = RenderWith(context, ["a"]);
		var selfRef = (DotNetObjectReference<AdaptiveVirtualize<string>>) module.Calls.Single().Args![1]!;

		// Act
		// Awaited directly: Should.NotThrowAsync lets a canceled task through as "did not throw".
		await component.InvokeAsync(async () => await component.Instance.DisposeAsync());

		// Assert
		Should.Throw<ObjectDisposedException>(() => selfRef.Value);
	}

	/// <summary>
	/// Stands in for the runtime, the module and the instance alike, whose call surfaces are
	/// identical. Hand-rolled because bUnit's module stand-ins always answer at once, and these tests
	/// need a call still in flight when the component is disposed.
	/// </summary>
	private sealed class FakeJS : IJSRuntime, IJSObjectReference
	{
		private readonly Dictionary<string, object?> _results = [];
		private readonly Dictionary<string, Exception> _failures = [];
		private readonly Dictionary<string, TaskCompletionSource> _heldCalls = [];

		public List<(string Identifier, object?[]? Args)> Calls { get; } = [];

		public bool IsReleased { get; private set; }

		/// <summary>Runs as each call arrives, before it is answered, so a test can see what was rendered then.</summary>
		public Action<string>? OnCall { get; set; }

		public FakeJS Returning(string identifier, object? result)
		{
			_results[identifier] = result;
			return this;
		}

		/// <summary>Fails calls to <paramref name="identifier"/>; pass <c>DisposeAsync</c> to fail the release.</summary>
		public FakeJS Throwing(string identifier, Exception exception)
		{
			_failures[identifier] = exception;
			return this;
		}

		/// <summary>Leaves calls to <paramref name="identifier"/> unanswered until <see cref="Answer"/>.</summary>
		public void Hold(string identifier)
		{
			_heldCalls[identifier] = new TaskCompletionSource();
		}

		public void Answer(string identifier)
		{
			_heldCalls[identifier].SetResult();
		}

		public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
		{
			return InvokeAsync<TValue>(identifier, CancellationToken.None, args);
		}

		public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
		{
			Calls.Add((identifier, args));
			OnCall?.Invoke(identifier);
			if (_heldCalls.TryGetValue(identifier, out var heldCall))
			{
				// Resumes on the thread calling Answer rather than queueing behind the renderer, so the
				// component's own continuation is already queued by the time Answer returns.
				await heldCall.Task.ConfigureAwait(false);
			}

			if (_failures.TryGetValue(identifier, out var failure))
			{
				throw failure;
			}

			return (TValue) _results.GetValueOrDefault(identifier)!;
		}

		public ValueTask DisposeAsync()
		{
			if (_failures.TryGetValue(nameof(DisposeAsync), out var failure))
			{
				return ValueTask.FromException(failure);
			}

			IsReleased = true;
			return ValueTask.CompletedTask;
		}
	}

	/// <summary>Records what the component logs, so a swallowed exception can be checked for.</summary>
	private sealed class CapturingLogger : ILogger<AdaptiveVirtualize<string>>
	{
		public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull
		{
			return null;
		}

		public bool IsEnabled(LogLevel logLevel)
		{
			return true;
		}

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
		{
			Entries.Add((logLevel, exception));
		}
	}
}
