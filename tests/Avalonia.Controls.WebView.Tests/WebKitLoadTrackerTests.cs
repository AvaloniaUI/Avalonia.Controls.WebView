using Avalonia.Controls.Linux;
using Xunit;

namespace Avalonia.Controls.WebView.Tests;

/// <summary>
/// The events are recorded from WebKitGTK 2.54.
/// </summary>
public class WebKitLoadTrackerTests
{
    private const string Uri = "http://localhost/page";
    private const int Started = 0;
    private const int Committed = 2;
    private const int Finished = 3;

    private readonly WebKitLoadTracker _tracker = new();

    [Fact]
    public void Should_Ignore_Error_Page_After_Failure()
    {
        _tracker.OnLoadChanged(Started, Uri);
        Assert.True(_tracker.OnLoadFailed(Uri, errorCode: 0));
        Assert.False(_tracker.OnLoadChanged(Finished, "about:blank"));

        Assert.False(_tracker.OnLoadChanged(Started, Uri));
        Assert.False(_tracker.OnLoadChanged(Committed, Uri));
        Assert.False(_tracker.OnLoadChanged(Finished, Uri));

        AssertLoadsSuccessfully();
    }

    [Theory]
    [InlineData(302)]
    [InlineData(102)]
    public void Should_Report_Same_Address_After_Load_Without_Error_Page(int errorCode)
    {
        _tracker.OnLoadChanged(Started, Uri);
        Assert.True(_tracker.OnLoadFailed(Uri, errorCode));
        Assert.False(_tracker.OnLoadChanged(Finished, "about:blank"));

        AssertLoadsSuccessfully();
    }

    [Fact]
    public void Should_Not_Report_Failure_Of_Error_Page()
    {
        _tracker.OnLoadChanged(Started, Uri);
        _tracker.OnLoadFailed(Uri, errorCode: 0);
        _tracker.OnLoadChanged(Finished, "about:blank");
        _tracker.OnLoadChanged(Started, Uri);

        Assert.False(_tracker.OnLoadFailed(Uri, errorCode: 302));

        AssertLoadsSuccessfully();
    }

    private void AssertLoadsSuccessfully()
    {
        Assert.True(_tracker.OnLoadChanged(Started, Uri));
        Assert.True(_tracker.OnLoadChanged(Committed, Uri));
        Assert.True(_tracker.OnLoadChanged(Finished, Uri));
    }
}
