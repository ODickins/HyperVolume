using HyperVolume.Agent.Logs;

namespace HyperVolume.Agent.Tests.Logs;

public sealed class PagerStateTests
{
    private sealed class Source(params string[][] entries) : IPagerLines
    {
        public int Count => entries.Length;

        public IReadOnlyList<string> Lines(int entry) => entries[entry];
    }

    /// <summary>n one-line entries "e0".."e{n-1}".</summary>
    private static Source Simple(int n) => new([.. Enumerable.Range(0, n).Select(i => new[] { $"e{i}" })]);

    [Fact]
    public void OpensAtTheNewest_ThenPagesUpAndDown_StoppingAtBothEnds()
    {
        // 10 rows: 9 content rows + the status line.
        var state = new PagerState(Simple(30), 80, 10);

        state.Newest();
        Assert.Equal((21, 0), (state.Top, state.TopRow));
        Assert.True(state.AtEnd);
        Assert.Equal(29, state.LastVisibleEntry);

        state.PageDown();
        Assert.Equal(21, state.Top);

        state.PageUp();
        Assert.Equal(12, state.Top);
        state.PageUp();
        Assert.Equal(3, state.Top);
        state.PageUp();
        Assert.Equal(0, state.Top);
        state.PageUp();
        Assert.Equal(0, state.Top);

        state.PageDown();
        Assert.Equal(9, state.Top);
        state.LineDown();
        Assert.Equal(10, state.Top);
        state.LineUp();
        state.LineUp();
        Assert.Equal(8, state.Top);
    }

    [Fact]
    public void FewerEntriesThanTheScreen_StayAtTheTop()
    {
        var state = new PagerState(Simple(3), 80, 10);

        state.Newest();
        state.PageDown();

        Assert.Equal((0, 0), (state.Top, state.TopRow));
        Assert.Equal(3, state.Visible().Count);
    }

    [Fact]
    public void LongLines_WrapIntoRows_AtTheWidth()
    {
        // Width 10: a 25-character line is 3 rows; an entry of it plus a continuation of 5 is 4 rows.
        var state = new PagerState(new Source(["short"], [new string('x', 25), "cont."], ["last"]), 10, 4);

        Assert.Equal(4, state.RowsOf(1));
        state.Newest();
        // 3 content rows: entry 1 rows 2..3, then entry 2.
        Assert.Equal((1, 2), (state.Top, state.TopRow));
        Assert.Equal([(1, 2), (1, 3), (2, 0)], state.Visible());

        state.LineUp();
        Assert.Equal((1, 1), (state.Top, state.TopRow));
        state.Up(5);
        Assert.Equal((0, 0), (state.Top, state.TopRow));
        state.LineDown();
        Assert.Equal((1, 0), (state.Top, state.TopRow));
    }

    [Fact]
    public void Resize_ReWraps_AndClamps()
    {
        var state = new PagerState(new Source(["a"], [new string('x', 40)], ["b"]), 10, 4);
        state.Newest();
        Assert.Equal((1, 2), (state.Top, state.TopRow));

        state.Resize(40, 4);

        Assert.Equal(1, state.RowsOf(1));
        Assert.Equal((0, 0), (state.Top, state.TopRow));

        state.Resize(5, 3);
        state.Newest();
        Assert.Equal((1, 7), (state.Top, state.TopRow));
    }

    [Fact]
    public void Search_Forward_CaseInsensitive_WrapsAround_AndNext()
    {
        var state = new PagerState(new Source(["one"], ["Lease taken"], ["two"], ["lease freed"], ["three"], ["four"], ["five"], ["six"]), 80, 4);
        state.Oldest();

        Assert.True(state.Search("LEASE"));
        Assert.Equal(1, state.Top);
        Assert.Null(state.Message);

        Assert.True(state.Next());
        Assert.Equal(3, state.Top);

        Assert.True(state.Next());
        Assert.Equal(1, state.Top);
        Assert.Contains("wrapped", state.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Search_AMatchNearTheEnd_IsShownAsFarAsTheEndAllows()
    {
        var state = new PagerState(Simple(20), 80, 6);
        state.Oldest();

        Assert.True(state.Search("e19"));

        Assert.True(state.AtEnd);
        Assert.Equal(15, state.Top);
        Assert.Equal(19, state.LastMatch);
        Assert.True(state.Next());
        Assert.Equal(19, state.LastMatch);
    }

    [Fact]
    public void Search_NoMatch_LeavesThePosition_AndSaysSo()
    {
        var state = new PagerState(Simple(20), 80, 6);
        state.Newest();
        var before = (state.Top, state.TopRow);

        Assert.False(state.Search("nothing"));

        Assert.Equal(before, (state.Top, state.TopRow));
        Assert.Equal("Not found: nothing", state.Message);
        state.LineUp();
        Assert.Null(state.Message);
    }

    [Fact]
    public void Next_WithoutASearch_SaysSo()
    {
        var state = new PagerState(Simple(3), 80, 6);

        Assert.False(state.Next());
        Assert.NotNull(state.Message);
    }

    [Fact]
    public void OldestAndNewest()
    {
        var state = new PagerState(Simple(100), 80, 11);
        state.Newest();
        Assert.Equal(90, state.Top);
        state.Oldest();
        Assert.Equal(0, state.Top);
        state.Newest();
        Assert.Equal(90, state.Top);
    }

    [Fact]
    public void Empty_IsHarmless()
    {
        var state = new PagerState(Simple(0), 80, 10);
        state.Newest();
        state.PageDown();
        state.PageUp();
        state.Resize(20, 5);

        Assert.Empty(state.Visible());
        Assert.False(state.Search("x"));
    }
}
