using QuadExplorer.Services;
using Xunit;

namespace QuadExplorer.Tests;

public class NavigationHistoryTests
{
    [Fact]
    public void BackAndForward_Work()
    {
        var h = new NavigationHistory<string>();
        h.Navigate("a");
        h.Navigate("b");
        h.Navigate("c");
        Assert.True(h.CanGoBack);
        Assert.Equal("b", h.GoBack());
        Assert.Equal("a", h.GoBack());
        Assert.False(h.CanGoBack);
        Assert.Equal("b", h.GoForward());
        Assert.Equal("b", h.Current);
    }

    [Fact]
    public void NavigateAfterBack_ClearsForward()
    {
        var h = new NavigationHistory<string>();
        h.Navigate("a");
        h.Navigate("b");
        h.GoBack();
        h.Navigate("x");
        Assert.False(h.CanGoForward);
        Assert.Equal("a", h.GoBack());
    }

    [Fact]
    public void SameLocation_NotDuplicated()
    {
        var h = new NavigationHistory<string>();
        h.Navigate("a");
        h.Navigate("a");
        Assert.False(h.CanGoBack);
    }

    [Fact]
    public void Capacity_IsRespected()
    {
        var h = new NavigationHistory<string>(capacity: 3);
        foreach (string s in new[] { "1", "2", "3", "4", "5" }) h.Navigate(s);
        Assert.Equal(3, h.BackItems.Count);
        Assert.Equal("2", h.BackItems[0]);
    }

    [Fact]
    public void UndoBack_RestoresPosition()
    {
        var h = new NavigationHistory<string>();
        h.Navigate("a");
        h.Navigate("b");
        h.GoBack();
        h.UndoBack();
        Assert.Equal("b", h.Current);
        Assert.True(h.CanGoBack);
        Assert.False(h.CanGoForward);
    }

    [Fact]
    public void PanelLocation_SearchAndFolder_Distinguished()
    {
        var h = new NavigationHistory<PanelLocation>(equals: PanelLocation.AreEqual);
        h.Navigate(PanelLocation.ForFolder("/tmp"));
        h.Navigate(PanelLocation.ForSearch("abc"));
        h.Navigate(PanelLocation.ForSearch("abc"));
        Assert.Single(h.BackItems);
        PanelLocation? back = h.GoBack();
        Assert.NotNull(back);
        Assert.False(back!.IsSearch);
    }

    [Fact]
    public void IndependentInstances_DoNotShareState()
    {
        var p1 = new NavigationHistory<string>();
        var p2 = new NavigationHistory<string>();
        p1.Navigate("a");
        p1.Navigate("b");
        p2.Navigate("z");
        Assert.True(p1.CanGoBack);
        Assert.False(p2.CanGoBack);
        Assert.Equal("z", p2.Current);
    }
}
