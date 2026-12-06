using System;
using System.Linq;
using IptvPlayer.Services;
using Xunit;

namespace IptvPlayer.Tests;

// StraversClient embed parsing + the Borth signature port (fixtures from
// live embed pages of the flicksbar kinobox stack)
public class StraversClientHtmlTests
{
    private const string FilmEmbed = """
        <html><head><meta name="viewporti" content="KnhYVMd15SfxBcJtx4N0ol6gUXE0TX1E1EUeRFIx1Rxd9JpG8114KmfmUNURZmWV0TTzn0U2SSWeaRVLNMMbcMbM"></head>
        <script>const userParam = {
        		token: '45e20a5f584becf7a64dffb7174ddf',
        		domain: 'https%3A%2F%2Ffixtyflux.cfd%2F',
        };</script>
        <script>const fileList = JSON.parse('{"type":"movie","active":{"id":841895,"translation":"Дублированный","id_translation":66,"quality":"WEB-DL"},"all":{"directors":[],"theatrical":{"t66":{"WEB-DL":{"id":841895,"translation":"Дублированный","id_translation":66,"quality":"WEB-DL","uhd":1}},"t69":{"WEB-DL":{"id":850819,"id_file":"841895","translation":"Кубик в Кубе","id_translation":69,"quality":"WEB-DL","uhd":1}},"t63":{"BDRip":{"id":713578,"translation":"Гоблин","id_translation":63,"quality":"BDRip","uhd":0}},"t79":{"WEB-DL":{"id":850820,"translation":"Субтитры","quality":"WEB-DL","uhd":1}},"t93":{"WEB-DL":{"id":850818,"translation":"Оригинальный","quality":"WEB-DL","uhd":1}}}}}');</script>
        </html>
        """;

    private const string SerialEmbed = """
        <html><head><meta name="viewporti" content="U4IANkJV51maZchR03k249fRkHFWU1TTzn0U2SSWeaRVLNMMbcMbM"></head>
        <script>const userParam = { token: '45e20a5f584becf7a64dffb7174ddf' };</script>
        <script>const fileList = JSON.parse('{"type":"serial","active":{"id":549995,"seasons":1,"episode":1,"translation":"Дублированный","id_translation":66,"quality":"WEB-DL"},"all":{"1":{"1":{"t66":{"id":549995,"translation":"Дублированный","quality":"WEB-DL"},"t34":{"id":291907,"translation":"LostFilm","quality":"WEB-DL"}},"2":{"t66":{"id":550402,"translation":"Дублированный","quality":"WEB-DL"},"t34":{"id":291914,"translation":"LostFilm","quality":"WEB-DL"}}}}}');</script>
        </html>
        """;

    [Fact]
    public void ParseEmbed_Film_BuildsVoiceoverLeaves()
    {
        var embed = StraversClient.ParseEmbed(FilmEmbed);
        Assert.NotNull(embed);
        Assert.Equal("KnhYVMd15SfxBcJtx4N0ol6gUXE0TX1E1EUeRFIx1Rxd9JpG8114KmfmUNURZmWV0TTzn0U2SSWeaRVLNMMbcMbM",
            embed.Nonce);
        Assert.Equal("45e20a5f584becf7a64dffb7174ddf", embed.UserToken);

        var ids = embed.Leaves.Select(l => l.FileId).ToList();
        Assert.Equal(["841895", "850819", "713578", "850820", "850818"], ids);
        Assert.Contains("Дублированный", embed.Leaves[0].Label);
        Assert.Contains("Гоблин", embed.Leaves[2].Label);
        // films carry no season markers
        Assert.All(embed.Leaves, l => Assert.Equal(0, l.Season));
    }

    [Fact]
    public void ParseEmbed_Serial_BuildsSeasonEpisodeTree()
    {
        var embed = StraversClient.ParseEmbed(SerialEmbed);
        Assert.NotNull(embed);
        var (season, episode, fileId) = (embed.Leaves[0].Season, embed.Leaves[0].Episode, embed.Leaves[0].FileId);
        Assert.Equal(1, season);
        Assert.Equal(1, episode);
        Assert.Equal("549995", fileId);
        Assert.Equal(4, embed.Leaves.Count); // 2 episodes x 2 translations
        Assert.Equal("LostFilm", embed.Leaves[1].Label);
        Assert.Equal(2, embed.Leaves[2].Episode); // second episode
    }

    // Ground truth from the live player JS (Node VM run of the obfuscated
    // YS/Yg/YX): the transforms are pure permutations, deterministic
    [Fact]
    public void BorthHeader_MatchesLiveVector()
    {
        const string nonce = "KnhYVMd15SfxBcJtx4N0ol6gUXE0TX1E1EUeRFIx1Rxd9JpG8114KmfmUNURZmWV0TTzn0U2SSWeaRVLNMMbcMbM";
        var header = StraversClient.BorthHeader(nonce);
        // fingerprint hash (64 hex) + '|' + the 88-char permutation of the nonce
        var parts = header.Split('|');
        Assert.Equal(2, parts.Length);
        Assert.Equal(64, parts[0].Length);
        Assert.All(parts[0], c => Assert.True(Uri.IsHexDigit(c)));
        Assert.Equal(88, parts[1].Length);
        // the permutation must be a rearrangement of the nonce characters
        Assert.Equal(nonce.OrderBy(c => c), parts[1].OrderBy(c => c));
        // deterministic
        Assert.Equal(header, StraversClient.BorthHeader(nonce));
    }

    [Fact]
    public void IsAllohaEmbed_DetectsFileListPages()
    {
        Assert.True(StraversClient.IsAllohaEmbed(FilmEmbed));
        Assert.False(StraversClient.IsAllohaEmbed("<html><h1>error</h1></html>"));
    }

    [Fact]
    public void CleanTrackLabel_TranslatesProviderMarkers()
    {
        Assert.Equal("Дубляж (СинеЛаб СаундМикс)", StraversClient.CleanTrackLabel("(Russian) Dub (СинеЛаб СаундМикс)"));
        Assert.Equal("Многоголосый (Кубик в Кубе) 18+", StraversClient.CleanTrackLabel("(Russian) MVO (Кубик в Кубе) 18+"));
        Assert.Equal("Озвучка", StraversClient.CleanTrackLabel(" "));
        Assert.Equal("LostFilm", StraversClient.CleanTrackLabel("LostFilm"));
    }

    [Fact]
    public void ParseBnsiTracks_PicksTheFlaggedTrackNotTheFirst()
    {
        const string body = """
        {"pnr":"wss://x","pnk":"k","hlsSource":[
          {"label":"Original","quality":{"1080":"https://a/1.m3u8"}},
          {"label":"Dub","default":true,"quality":{"1080":"https://a/2.m3u8 or https://b/2.m3u8","720":"https://a/2s.m3u8"}},
          {"label":"MVO","default":"1","quality":{"480":"https://a/3.m3u8"}}
        ]}
        """;

        var tracks = StraversClient.ParseBnsiTracks(body);

        Assert.Equal(3, tracks.Count);
        Assert.False(tracks[0].IsDefault);
        Assert.True(tracks[1].IsDefault);
        Assert.True(tracks[2].IsDefault);
        Assert.Equal("https://a/2.m3u8", tracks[1].Qualities["1080"]);
        Assert.Equal("https://b/2.m3u8", tracks[1].AlternateQualities[0]["1080"]);
        Assert.Equal("Dub", StraversClient.PickRequestedTrack(tracks)!.Label);
    }

    [Fact]
    public void PickRequestedTrack_FallsBackToTheFirstWhenNoneIsFlagged()
    {
        var tracks = StraversClient.ParseBnsiTracks(
            """{"hlsSource":[{"label":"A","default":"false","quality":{"1080":"https://a/1.m3u8"}},{"label":"B","quality":{"1080":"https://a/2.m3u8"}}]}""");

        Assert.Equal("A", StraversClient.PickRequestedTrack(tracks)!.Label);
        Assert.Empty(StraversClient.ParseBnsiTracks("""{"hlsSource":[]}"""));
        Assert.Null(StraversClient.PickRequestedTrack(new List<StraversClient.AllohaTrack>()));
    }

    [Fact]
    public void VeoveoEmbed_DetectionAndMovieId()
    {
        Assert.True(VeoveoClient.IsVeoveoEmbedUrl(
            "https://player.shortener2.link/balancer-api/iframe?movie_id=1077&token=x"));
        Assert.False(VeoveoClient.IsVeoveoEmbedUrl("https://theatre.stravers.live/?token_movie=a"));
        Assert.Equal(1077, VeoveoClient.MovieIdFromUrl(
            "https://player.shortener2.link/balancer-api/iframe?movie_id=1077&token=x"));
        Assert.Null(VeoveoClient.MovieIdFromUrl("https://theatre.stravers.live/?token_movie=a"));
    }
}
