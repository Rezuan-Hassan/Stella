namespace OsmoDive.Core.Tests;

public class AnalyticsTests
{
    [Fact]
    public void AnalyticsIsDisabledInStella()
    {
        Assert.False(Analytics.Allowed(true));
        Assert.False(Analytics.Allowed(false));
        Assert.Null(Analytics.Payload("anything", new Dictionary<string, object?>(), "id", "windows", "1.0.0"));
        Assert.Equal("instant", Analytics.Lane("instant"));
        Assert.Equal("strong", Analytics.Lane("gemini-strong"));
        Assert.Equal("plan", Analytics.Lane("gemini"));
    }
}
