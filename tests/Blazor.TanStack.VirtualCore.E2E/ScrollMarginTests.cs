using System.Text.Json.Serialization;
using Xunit;

namespace Blazor.TanStack.VirtualCore.E2E;

/// <summary>
/// A list that does not start at the top of its scroll container - a heading, a search field or a group of
/// rows above it in the same scroller. The virtualizer has to know how far down the list starts, or it picks
/// the rows to render as if the list started at the top: rows that far down the list, and an empty stretch
/// where the visible ones should be.
/// </summary>
[Collection(DemoCollectionDefinition.Name)]
public sealed class ScrollMarginTests
{
    private const string _story = "components-adaptivevirtualize--imperative-api";

    /// <summary>
    /// Prepended to each test's script. <c>mount</c> creates an instance over 100 rows of 50px below a 500px block
    /// of other content in the same scroller - 500px wide beside the list instead when <c>options.horizontal</c>
    /// is set. The scroller is a 300x200 viewport, with the two wrapped in a shared parent, or with <c>layout</c>
    /// <c>'direct'</c> as its own children; with <c>'body'</c> the scroller is the page's body itself. The .NET
    /// stand-in keeps the last placements it was sent, and sizes the list to the total a task later, as the
    /// render does in the app.
    /// </summary>
    private const string _mountScript = @"
        const moduleUrl = new URL('_content/Kebechet.Blazor.TanStack.VirtualCore/adaptive-virtualize-interop.js', document.baseURI);
        const { create } = await import(moduleUrl.href);
        const nextFrame = () => new Promise(resolve => requestAnimationFrame(() => resolve()));
        const settle = async () => {
            for (let frame = 0; frame < 4; frame++) {
                await nextFrame();
            }
            await new Promise(resolve => setTimeout(resolve, 20));
        };
        const mount = async (options, direction, layout) => {
            const horizontal = options.horizontal === true;
            const above = document.createElement('div');
            above.style.cssText = horizontal ? 'flex:none;width:500px;height:100%;' : 'height:500px;';
            const root = document.createElement('div');
            root.style.cssText = horizontal ? 'flex:none;position:relative;height:100%;' : 'position:relative;';

            let viewport;
            let restorePage;
            if (layout === 'body') {
                const htmlStyle = document.documentElement.style.cssText;
                const bodyStyle = document.body.style.cssText;
                document.documentElement.style.cssText = 'height:100%;overflow:hidden;';
                document.body.style.cssText = 'height:100%;margin:0;overflow-y:auto;overflow-anchor:none;';
                document.body.append(above, root);
                viewport = document.body;
                restorePage = () => {
                    above.remove();
                    root.remove();
                    document.documentElement.style.cssText = htmlStyle;
                    document.body.style.cssText = bodyStyle;
                };
            } else {
                viewport = document.createElement('div');
                // Scroll anchoring would move the scroll position when the content above changes size, which is a
                // scroll event of its own; the tests that resize it are about the list noticing without one.
                viewport.style.cssText = 'overflow:auto;width:300px;height:200px;overflow-anchor:none;';
                viewport.dir = direction ?? 'ltr';
                if (layout === 'direct') {
                    viewport.append(above, root);
                } else {
                    const content = document.createElement('div');
                    content.style.cssText = horizontal ? 'display:flex;height:100%;width:max-content;' : '';
                    content.append(above, root);
                    viewport.appendChild(content);
                }
                document.body.appendChild(viewport);
                restorePage = () => viewport.remove();
            }

            const list = { viewport, above, root, items: [] };
            const dotNetRef = {
                invokeMethodAsync: (method, items, totalSize) => {
                    list.items = items;
                    setTimeout(() => {
                        root.style[horizontal ? 'width' : 'height'] = `${totalSize}px`;
                    }, 0);
                    return Promise.resolve();
                },
            };
            const keys = Array.from({ length: 100 }, (_, index) => `row-${index}`);
            list.instance = create(root, dotNetRef, keys, keys.map(() => 50), 50, options);
            list.range = () => `${list.items[0].index}-${list.items[list.items.length - 1].index}`;
            list.starts = () => list.items.map(item => `${item.index}@${item.start}`).join(' ');
            list.remove = () => {
                list.instance.dispose();
                restorePage();
            };
            await settle();
            return list;
        };";

    private readonly DemoFixture _fixture;

    public ScrollMarginTests(DemoFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task ScrollIntoTheList_ContentAboveIt_RendersTheRowsInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var placement = await _fixture.Page.EvaluateAsync<Placement>(
            "async () => {" + _mountScript + @"
                const list = await mount({});
                list.viewport.scrollTop = 600;
                await settle();

                const placement = { range: list.range(), starts: list.starts() };
                list.remove();
                return placement;
            }");

        // Assert
        // The viewport shows the list from 100px to 300px, rows 2 to 5, plus one row of overscan on each side.
        // Picked as if the list started at the top, the rows would be 11 to 16, 500px further down.
        Assert.Equal("1-6", placement.Range);
        // Placed within the list, as the render places them, not within the scroll container.
        Assert.Equal("1@50 2@100 3@150 4@200 5@250 6@300", placement.Starts);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task RenderedRows_ContentAboveTheList_ArePlacedFromTheListStart()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var transforms = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({});
                const rows = [0, 1, 2].map(index => {
                    const row = document.createElement('div');
                    row.setAttribute('data-index', String(index));
                    row.setAttribute('data-key', `row-${index}`);
                    row.style.cssText = 'position:absolute;top:0;left:0;width:100%;height:50px;';
                    list.root.appendChild(row);
                    return row;
                });
                await settle();

                const transforms = rows.map(row => row.style.transform);
                list.remove();
                return transforms;
            }");

        // Assert
        // The rows sit inside the list, so content above it must not push them down a second time.
        Assert.Equal(["translateY(0px)", "translateY(50px)", "translateY(100px)"], transforms);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ContentAboveShrinks_WithoutAScroll_RendersTheRowsNowInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var ranges = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({});
                list.viewport.scrollTop = 600;
                await settle();
                const before = list.range();

                list.above.style.height = '100px';
                await settle();
                const after = list.range();
                const scrollTop = list.viewport.scrollTop;

                list.remove();
                return [before, after, String(scrollTop)];
            }");

        // Assert
        // At the same scroll position the viewport now shows the list from 500px to 700px, rows 10 to 13.
        Assert.Equal(["1-6", "9-14", "600"], ranges);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ContentAboveShrinks_InTheScrollContainerItself_RendersTheRowsNowInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var ranges = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({}, 'ltr', 'direct');
                list.viewport.scrollTop = 600;
                await settle();
                const before = list.range();

                // Nothing between the list and its scroller resizes: the list keeps its size, and the scroller's
                // box is fixed.
                list.above.style.height = '100px';
                await settle();
                const after = list.range();

                list.remove();
                return [before, after];
            }");

        // Assert
        Assert.Equal(["1-6", "9-14"], ranges);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ContentInsertedAbove_InTheScrollContainerItself_RendersTheRowsNowInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var ranges = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({}, 'ltr', 'direct');
                list.viewport.scrollTop = 900;
                await settle();
                const before = list.range();

                const inserted = document.createElement('div');
                inserted.style.height = '300px';
                list.viewport.insertBefore(inserted, list.above);
                await settle();
                const after = list.range();

                list.remove();
                return [before, after];
            }");

        // Assert
        // The viewport showed the list from 400px to 600px, rows 8 to 11; 300px further down it shows 100px to 300px.
        Assert.Equal(["7-12", "1-6"], ranges);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ContentAboveGrowsItsPadding_InTheScrollContainerItself_RendersTheRowsNowInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var ranges = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({}, 'ltr', 'direct');
                list.viewport.scrollTop = 900;
                await settle();
                const before = list.range();

                // Its content box keeps its 500px; only its border box grows.
                list.above.style.paddingTop = '300px';
                await settle();
                const after = list.range();

                list.remove();
                return [before, after];
            }");

        // Assert
        Assert.Equal(["7-12", "1-6"], ranges);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ScrollIntoTheList_BodyIsTheScrollContainer_RendersTheRowsInView()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var ranges = await _fixture.Page.EvaluateAsync<string[]>(
            "async () => {" + _mountScript + @"
                const list = await mount({}, 'ltr', 'body');
                // The body scrolls itself while the window stays at 0, as in an app shell that pins html.
                const body = document.body;
                const listTop = list.root.getBoundingClientRect().top - body.getBoundingClientRect().top + body.scrollTop;
                body.scrollTop = listTop + 100;
                await settle();
                await settle();

                const lastVisibleRow = Math.min(99, Math.ceil((100 + body.clientHeight) / 50) - 1);
                const expected = `1-${Math.min(99, lastVisibleRow + 1)}`;
                const actual = list.range();
                list.remove();
                return [expected, actual];
            }");

        // Assert
        // The rows from 100px into the list to a viewport's height further, plus one row of overscan on each side.
        Assert.Equal(ranges[0], ranges[1]);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ScrollToIndex_ContentAboveTheList_BringsTheRowToTheTop()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var scrollTop = await _fixture.Page.EvaluateAsync<double>(
            "async () => {" + _mountScript + @"
                const list = await mount({});
                list.instance.scrollToIndex(10, 'start', 'auto');
                await settle();

                const scrollTop = list.viewport.scrollTop;
                list.remove();
                return scrollTop;
            }");

        // Assert
        // Row 10 starts 500px into the list, which starts 500px into the scroller.
        Assert.Equal(1000, scrollTop);
        _fixture.AssertNoJsErrors();
    }

    [Fact]
    public async Task ScrollMarginOption_Set_IsUsedInsteadOfTheMeasuredOne()
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var scrolledPlacement = await _fixture.Page.EvaluateAsync<ScrolledPlacement>(
            "async () => {" + _mountScript + @"
                const list = await mount({ scrollMargin: 200 });
                list.instance.scrollToIndex(10, 'start', 'auto');
                await settle();

                const scrolledPlacement = { scrollTop: list.viewport.scrollTop, starts: list.starts() };
                list.remove();
                return scrolledPlacement;
            }");

        // Assert
        // The caller's 200px, not the 500px the list really starts at.
        Assert.Equal(700, scrolledPlacement.ScrollTop);
        Assert.StartsWith("9@450 10@500", scrolledPlacement.Starts);
        _fixture.AssertNoJsErrors();
    }

    [Theory]
    [InlineData("ltr")]
    [InlineData("rtl")]
    public async Task ScrollIntoTheList_HorizontalListAfterOtherContent_RendersTheRowsInView(string direction)
    {
        // Arrange
        await _fixture.NavigateToStoryAsync(_story);

        // Act
        var placement = await _fixture.Page.EvaluateAsync<Placement>(
            "async direction => {" + _mountScript + @"
                const isRtl = direction === 'rtl';
                const list = await mount({ horizontal: true, isRtl }, direction);
                // Away from where reading starts: the right edge under RTL, where scrollLeft counts down from 0.
                list.viewport.scrollLeft = isRtl ? -600 : 600;
                await settle();

                const placement = { range: list.range(), starts: list.starts() };
                list.remove();
                return placement;
            }",
            direction);

        // Assert
        // The viewport is 300px wide: it shows the list from 100px to 400px, rows 2 to 7, plus one row of overscan.
        Assert.Equal("1-8", placement.Range);
        Assert.Equal("1@50 2@100 3@150 4@200 5@250 6@300 7@350 8@400", placement.Starts);
        _fixture.AssertNoJsErrors();
    }

    private sealed class Placement
    {
        [JsonPropertyName("range")]
        public string Range { get; set; } = "";

        [JsonPropertyName("starts")]
        public string Starts { get; set; } = "";
    }

    private sealed class ScrolledPlacement
    {
        [JsonPropertyName("scrollTop")]
        public double ScrollTop { get; set; }

        [JsonPropertyName("starts")]
        public string Starts { get; set; } = "";
    }
}
