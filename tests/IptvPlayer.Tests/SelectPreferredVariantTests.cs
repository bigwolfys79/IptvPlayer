using System.Reflection;
using IptvPlayer.Models;
using IptvPlayer.Services;

namespace IptvPlayer.Tests;

public class SelectPreferredVariantTests
{
    private static void WithPreferredQuality(int? value, Action action)
    {
        var prop = typeof(SettingsService).GetProperty(nameof(SettingsService.Current))!;
        var old = prop.GetValue(null);
        try
        {
            if (value is { } v)
            {
                // SettingsService.Current has a private setter — a fresh
                // settings object goes in through reflection for the test
                var settings = (AppSettings)Activator.CreateInstance(typeof(AppSettings))!;
                settings.PreferredQuality = v;
                prop.SetValue(null, settings);
            }
            action();
        }
        finally
        {
            prop.SetValue(null, old);
        }
    }

    private static readonly string[] Ladder = ["2160p", "1440p", "1080p", "720p", "480p"];

    [Fact]
    public void NoSettingsOrAuto_PicksMaximum()
    {
        WithPreferredQuality(null, () =>
            Assert.Equal("2160p", StreamService.SelectPreferredVariant(Ladder)));
        WithPreferredQuality(0, () =>
            Assert.Equal("2160p", StreamService.SelectPreferredVariant(Ladder)));
    }

    [Fact]
    public void Cap_PicksTheHighestRungNotAboveIt()
    {
        WithPreferredQuality(1080, () =>
        {
            Assert.Equal("1080p", StreamService.SelectPreferredVariant(Ladder));
            Assert.Equal("480p", StreamService.SelectPreferredVariant(["480p", "360p"]));
        });
        WithPreferredQuality(720, () =>
            Assert.Equal("720p", StreamService.SelectPreferredVariant(["1080p", "720p", "480p"])));
    }

    [Fact]
    public void CapWithNoRungBelow_NearestAbove()
    {
        WithPreferredQuality(1080, () =>
        {
            Assert.Equal("1440p", StreamService.SelectPreferredVariant(["2160p", "1440p"]));
            Assert.Equal("480p", StreamService.SelectPreferredVariant(["480p"]));
        });
    }

    [Fact]
    public void NonRenditionKeys_Ignored()
    {
        WithPreferredQuality(720, () =>
            Assert.Equal("720p", StreamService.SelectPreferredVariant(["Авто", "2160p", "720p"])));
        Assert.Null(StreamService.SelectPreferredVariant(["Авто"]));
        Assert.Null(StreamService.SelectPreferredVariant(Array.Empty<string>()));
    }
}
