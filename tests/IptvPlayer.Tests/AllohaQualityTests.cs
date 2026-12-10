using IptvPlayer.Models;
using IptvPlayer.Services;

namespace IptvPlayer.Tests;

public class AllohaQualityTests
{
    private static Dictionary<string, string> Set(params string[] heights) =>
        heights.ToDictionary(h => h, h => "https://cdn/" + h, StringComparer.Ordinal);

    [Fact]
    public void Desired_WinsWhenTheSetHasIt()    {
        var qualities = Set("360", "720", "1080", "2160");

        Assert.Equal("720p", OnlineCinemaStreamResolver.PickAllohaQuality(qualities, "720p"));
    }

    [Fact]
    public void Desired_PicksDesiredRendition()
    {
        var session = AllohaSession.Instance;
        var keys = new[] { "360p", "720p", "1080p" };

        session.DesiredQuality = "1080p";
        Assert.Equal("1080p", session.PickDesiredQuality(keys));

        // Absent exactly: the nearest below
        session.DesiredQuality = "1440p";
        Assert.Equal("1080p", session.PickDesiredQuality(keys));

        // Everything is higher: no manual pick
        session.DesiredQuality = "240p";
        Assert.Null(session.PickDesiredQuality(keys));

        // Non-rendition values clear the manual choice
        session.DesiredQuality = "1080p";
        session.DesiredQuality = "Авто";
        Assert.Null(session.DesiredQuality);
        Assert.Null(session.PickDesiredQuality(keys));
        session.DesiredQuality = null;
    }

    [Fact]
    public void Resolver_MirrorsTheSessionPick()
    {
        var qualities = Set("360", "720", "1080");

        Assert.Equal("720p", OnlineCinemaStreamResolver.PickAllohaQuality(qualities, "720p"));
        Assert.Equal("1080p", AllohaSession.PickQuality(new[] { "360p", "720p", "1080p" }, "1440p"));
        Assert.Equal("360p", AllohaSession.PickQuality(new[] { "360p", "1080p" }, "480p"));
        Assert.Null(AllohaSession.PickQuality(new[] { "720p" }, "360p"));
    }

    [Fact]
    public void NoDesired_FallsBackToThePreferredQualityCap()
    {
        var qualities = Set("360", "720", "1080", "2160");
        var expected = StreamService.SelectPreferredVariant(qualities.Keys.Select(k => k + "p"));

        Assert.False(string.IsNullOrEmpty(expected));
        Assert.Equal(expected, OnlineCinemaStreamResolver.PickAllohaQuality(qualities, null));
        Assert.Equal(expected, OnlineCinemaStreamResolver.PickAllohaQuality(qualities, "240p"));
    }
}
