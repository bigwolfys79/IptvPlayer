using System.Text.Json;
using IptvPlayer.Services;

namespace IptvPlayer.Tests;

public class KinopoiskSiteHtmlTests
{
    private const string Page = @"
<html><body>
<aside><ul>
<a href=""/lists/movies/?b=series"" class=""styles_root__x""><span class=""styles_title__x"">Сериалы</span><span class=""styles_subtitle__z"">3255 фильмов</span></a>
<a href=""/lists/movies/"" class=""styles_root__x""><span class=""styles_title__x"">Все</span><span class=""styles_subtitle__z"">975079 фильмов</span></a>
</ul></aside>
<nav>
<li><a class=""styles_page__gAaYU"" data-test-id=""next-link"" href=""/lists/movies/?page=2"">2</a></li>
<li><a class=""styles_page__gAaYU"" data-test-id=""next-link"" href=""/lists/movies/?page=3"">3</a></li>
<li><a class=""styles_page__gAaYU"" data-test-id=""next-link"" href=""/lists/movies/?page=19502"">19502</a></li>
</nav>
<div class=""styles_root__dtojy"" data-test-id=""movie-list-item"">
<a href=""/series/1100777/"" class=""styles_root__b1PPc""><img class=""styles_image__zsYCB"" alt=""Триггер""
 src=""//cdn.example.com/get-kinopoisk-image/1/2/72x108""
 srcSet=""//cdn.example.com/get-kinopoisk-image/1/2/72x108 1x, //cdn.example.com/get-kinopoisk-image/1/2/136x204 2x""/></a>
<div class=""styles_content__2fRe6""><div class=""styles_upper__E4_MJ""><div class=""styles_main___ruFp"">
<a class=""base-movie-main-info_link__iXyn9"" href=""/series/1100777/"">
<div class=""desktop-list-main-info_mainInfo__hqvNv""><span class=""styles_mainTitle__PhLqW"">Триггер</span></div>
<div class=""desktop-list-main-info_secondaryTitleSlot__9x_0m""><span class=""desktop-list-main-info_secondaryText__QiM0U"">, <!-- -->2018, <!-- -->2 ч 51 мин</span></div>
<div class=""desktop-list-main-info_additionalInfo__IK_VF""><span class=""desktop-list-main-info_truncatedText__0usb5"">Россия • драма&nbsp;&nbsp;Режиссёр: Дмитрий Тюрин</span></div>
<div class=""desktop-list-main-info_additionalInfo__IK_VF""><span class=""desktop-list-main-info_truncatedText__0usb5"">В ролях: Максим Матвеев</span></div>
</a></div></div></div>
<div class=""styles_rating__VFHLD""><span class=""styles_kinopoiskValuePositive__iBIbH"">8.4</span></div>
</div>
<div class=""styles_root__dtojy"" data-test-id=""movie-list-item"">
<a href=""/film/1318972/"" class=""styles_root__b1PPc""><img class=""styles_image__zsYCB"" alt=""Гнев человеческий""
 src=""//cdn.example.com/get-kinopoisk-image/3/4/136x204""
 srcSet=""//cdn.example.com/get-kinopoisk-image/3/4/136x204 1x""/></a>
<div class=""styles_content__2fRe6""><div class=""styles_upper__E4_MJ""><div class=""styles_main___ruFp"">
<a class=""base-movie-main-info_link__iXyn9"" href=""/film/1318972/"">
<div class=""desktop-list-main-info_secondaryTitleSlot__9x_0m""><span class=""desktop-list-main-info_secondaryText__QiM0U"">, <!-- -->2021, <!-- -->1 ч 59 мин</span></div>
<div class=""desktop-list-main-info_additionalInfo__IK_VF""><span class=""desktop-list-main-info_truncatedText__0usb5"">Великобритания • боевик, триллер&nbsp;&nbsp;Режиссёр: Гай Ричи</span></div>
</a></div></div></div>
<div class=""styles_rating__VFHLD""><span class=""styles_kinopoiskValueNeutral__x"">7.7</span></div>
</div>
</body></html>";

    [Fact]
    public void ParseCategoryPageHtml_ExtractsCardsWithFields()
    {
        var (items, total) = KinopoiskSite.ParseCategoryPageHtml(Page, "сериалы");

        Assert.Equal(2, items.Count);

        var series = items[0];
        Assert.Equal("https://www.kinopoisk.ru/series/1100777/", series.PageUrl);
        Assert.Equal("Триггер", series.Title);
        // srcSet 136x204 rendition wins over the 72x108 src
        Assert.Equal("https://cdn.example.com/get-kinopoisk-image/1/2/136x204", series.PosterUrl);
        // the SSR ", <!-- -->2018" comment must not swallow the year
        Assert.Equal(2018, series.Year);
        Assert.Equal(8.4, series.Rating);
        Assert.Equal(["драма"], series.Genres);
        Assert.Equal("сериалы", series.Category);

        var film = items[1];
        Assert.Equal("https://www.kinopoisk.ru/film/1318972/", film.PageUrl);
        Assert.Equal("Гнев человеческий", film.Title);
        Assert.Equal(2021, film.Year);
        Assert.Equal(7.7, film.Rating);
        Assert.Equal(["боевик", "триллер"], film.Genres);
    }

    [Fact]
    public void ParseCategoryPageHtml_TotalFromPaginationLastPage()
    {
        // the nav's LAST link is the real depth (base list: 19502 = «Все»
        // 975079 items; the header counter shows the online subset 11885)
        var (_, total) = KinopoiskSite.ParseCategoryPageHtml(Page, "сериалы");
        Assert.Equal(19502, total);

        // counter fallback when the pagination nav is absent
        var (_, small) = KinopoiskSite.ParseCategoryPageHtml(
            @"<span class=""styles_subtitle__z"">3255 фильмов</span>", "все фильмы");
        Assert.Equal(66, small);

        // escaped ampersand in nav hrefs still matches
        var (_, escaped) = KinopoiskSite.ParseCategoryPageHtml(
            @"<a class=""styles_page__z styles_smaller__c"" href=""/lists/movies/?ss_subscription=ANY&amp;page=599"">599</a>",
            "все фильмы");
        Assert.Equal(599, escaped);
    }

    [Fact]
    public void ParseCategoryPageHtml_EmptyListPage_YieldsNoItems()
    {
        var (items, _) = KinopoiskSite.ParseCategoryPageHtml(
            @"<h1>Ничего не найдено</h1>", "все фильмы");
        Assert.Empty(items);
    }

    [Fact]
    public void CategoryUrl_AppendsPageToQueryPaths()
    {
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/", KinopoiskSite.CategoryUrl("все фильмы", 1));
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/?page=2", KinopoiskSite.CategoryUrl("все фильмы", 2));
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/?b=series&page=3", KinopoiskSite.CategoryUrl("сериалы", 3));
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/genre--action/?page=4", KinopoiskSite.CategoryUrl("боевики", 4));
        // unknown category falls back to the base list
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/", KinopoiskSite.CategoryUrl("нет такой", 1));
    }

    [Fact]
    public void YearUrl_UsesYearSlug()
    {
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/year--2024/", KinopoiskSite.YearUrl(2024));
        Assert.Equal("https://www.kinopoisk.ru/lists/movies/year--2024/?page=2", KinopoiskSite.YearUrl(2024, 2));
    }

    [Theory]
    [InlineData("http://www.kinopoisk.ru/film/1/", false)]   // https only
    [InlineData("https://evil.example.com/film/1/", false)]
    [InlineData("https://www.kinopoisk.ru/film/1318972/", true)]
    [InlineData("https://kinopoisk.ru/series/1100777/", true)]
    [InlineData("/film/1/", false)]
    public void IsValidPageUrl_OnlyHttpsKinopoisk(string url, bool expected)
    {
        Assert.Equal(expected, KinopoiskSite.IsValidPageUrl(url));
    }

    [Fact]
    public void LooksLikeChallenge_DetectsSsoPushPage()
    {
        const string push = "<body></body><script>var it = {\"host\":\"https://sso.kinopoisk.ru/install?uuid=x\"};</script>";
        Assert.True(KinopoiskSite.LooksLikeChallenge(push));
        Assert.True(KinopoiskSite.LooksLikeChallenge("redirect to sso.passport.yandex.ru/push"));
        Assert.False(KinopoiskSite.LooksLikeChallenge("<html><h1>Сериалы</h1></html>"));
    }

    [Fact]
    public void FilmIdFromUrl_ParsesFilmAndSeriesPages()
    {
        Assert.Equal(1318972, KinopoiskSite.FilmIdFromUrl("/film/1318972/"));
        Assert.Equal(1100777, KinopoiskSite.FilmIdFromUrl("/series/1100777/"));
        Assert.Null(KinopoiskSite.FilmIdFromUrl("/lists/movies/"));
        Assert.Null(KinopoiskSite.FilmIdFromUrl("/film/not-a-number/"));
    }

    [Fact]
    public void ParseGenres_KeepsWhitelistedOnly()
    {
        Assert.Equal(["боевик", "триллер"],
            KinopoiskSite.ParseGenres("Великобритания • боевик, триллер  Режиссёр: Гай Ричи"));
        // "Режиссёр" section never leaks into genres
        Assert.Equal(["драма"], KinopoiskSite.ParseGenres("Россия • драма  Режиссёр: Дмитрий Тюрин"));
        // kinopoisk plural forms map onto the whitelist singulars
        Assert.Equal(["вестерн"], KinopoiskSite.ParseGenres("Италия • вестерны"));
        Assert.Equal(["документальные"], KinopoiskSite.ParseGenres("США • документальный"));
        Assert.Equal(["исторические"], KinopoiskSite.ParseGenres("США • история"));
        Assert.Empty(KinopoiskSite.ParseGenres("США • неизвестныйжанр"));
        Assert.Empty(KinopoiskSite.ParseGenres("Франция"));
    }

    [Fact]
    public void ParseFilmPage_ExtractsSynopsisYearGenresRating()
    {
        const string page = @"
<html><body>
<div class=""styles_synopsisSection__x""><div class=""styles_filmSynopsis__y"">
<p class=""styles_paragraph__z"">Грузовики лос-анджелесской инкассаторской компании Fortico Security часто подвергаются нападениям.</p>
</div></div>
<div data-test-id=""year""><div class=""styles_titleLight__x"">Год производства</div>
<div class=""styles_valueLight__x""><a href=""/lists/movies/year--2021/?b=films&amp;b=top"">2021</a></div></div>
<div><div class=""styles_title__x"">Жанр</div><div class=""styles_value__x"">
<a class=""styles_link__x"" href=""/lists/movies/genre--action/?b=films"">боевик</a>
<a class=""styles_link__x"" href=""/lists/movies/genre--thriller/?b=films"">триллер</a>
</div></div>
<div><span>Рейтинг Кинопоиска 7.7</span></div>
<meta property=""og:image"" content=""https://avatars.mds.yandex.net/get-kinopoisk-image/1/uuid/1200x630"">
</body></html>";

        var (description, year, genres, rating, poster) = KinopoiskSite.ParseFilmPage(page);
        Assert.Contains("Fortico Security", description);
        Assert.Equal(2021, year);
        Assert.Equal(["боевик", "триллер"], genres);
        Assert.Equal(7.7, rating);
        Assert.Equal("https://avatars.mds.yandex.net/get-kinopoisk-image/1/uuid/1200x630", poster);
    }

    [Fact]
    public void BuildCategoryUrl_ComposesGenreYearGroupSlugs()
    {
        const string Base = "https://www.kinopoisk.ru";
        // genre only
        Assert.Equal($"{Base}/lists/movies/genre--action/",
            KinopoiskSite.BuildCategoryUrl("все фильмы", 1, "боевик", null, null));
        // genre + year
        Assert.Equal($"{Base}/lists/movies/genre--action/year--2024/",
            KinopoiskSite.BuildCategoryUrl("все фильмы", 1, "боевик", "2024", null));
        // group flag: films / series
        Assert.Equal($"{Base}/lists/movies/?b=films", KinopoiskSite.BuildCategoryUrl("все фильмы", 1, null, null, "films"));
        Assert.Equal($"{Base}/lists/movies/?b=series", KinopoiskSite.BuildCategoryUrl("все фильмы", 1, null, null, "series"));
        // full combo + pagination (the user-verified pattern)
        Assert.Equal($"{Base}/lists/movies/genre--biography/year--2026/?b=series&page=2",
            KinopoiskSite.BuildCategoryUrl("все фильмы", 2, "биография", "2026", "series"));
        Assert.Equal($"{Base}/lists/movies/genre--biography/year--2026/?b=films",
            KinopoiskSite.BuildCategoryUrl("все фильмы", 1, "биография", "2026", "films"));
        // no filters → the category's own path (сериалы keeps its b=series,
        // с высоким рейтингом keeps b=high_rated instead of the base list)
        Assert.Equal($"{Base}/lists/movies/?b=series", KinopoiskSite.BuildCategoryUrl("сериалы", 1, null, null, null));
        Assert.Equal($"{Base}/lists/movies/?b=series&page=3", KinopoiskSite.BuildCategoryUrl("сериалы", 3, null, null, null));
        Assert.Equal($"{Base}/lists/movies/?b=high_rated", KinopoiskSite.BuildCategoryUrl("с высоким рейтингом", 1, null, null, null));
        Assert.Equal($"{Base}/lists/movies/?b=foreign&page=4", KinopoiskSite.BuildCategoryUrl("зарубежные", 4, null, null, null));
        // genre without a working slug (мелодрама) → plain listing with the group flag
        Assert.Equal($"{Base}/lists/movies/?b=films", KinopoiskSite.BuildCategoryUrl("все фильмы", 1, "мелодрама", null, "films"));
        // genre category keeps its slug when no explicit genre filter
        Assert.Equal($"{Base}/lists/movies/genre--action/year--2024/",
            KinopoiskSite.BuildCategoryUrl("боевики", 1, null, "2024", null));
        // group overrides the category's own b-flag
        Assert.Equal($"{Base}/lists/movies/?b=films", KinopoiskSite.BuildCategoryUrl("сериалы", 1, null, null, "films"));
        // plain «Все» listing: base category without filters
        Assert.Equal($"{Base}/lists/movies/", KinopoiskSite.BuildCategoryUrl("все фильмы", 1, null, null, null));
        Assert.Equal($"{Base}/lists/movies/?page=2", KinopoiskSite.BuildCategoryUrl("все фильмы", 2, null, null, null));
    }

    [Fact]
    public void ToItem_ParsesJsParserOutput()
    {
        var json = JsonDocument.Parse("""
            {
              "title": "Триггер",
              "url": "https://www.kinopoisk.ru/series/1100777/",
              "poster": "https://cdn.example.com/x/136x204",
              "year": "2018",
              "genres": "Россия • драма  Режиссёр: Дмитрий Тюрин",
              "description": ""
            }
            """).RootElement;

        var item = KinopoiskSite.ToItem(json, "поиск");
        Assert.NotNull(item);
        Assert.Equal("https://www.kinopoisk.ru/series/1100777/", item!.PageUrl);
        Assert.Equal("Триггер", item.Title);
        Assert.Equal(2018, item.Year);
        Assert.Equal(["драма"], item.Genres);
        Assert.Equal("поиск", item.Category);

        // foreign URL or missing title are rejected
        var bad = JsonDocument.Parse("""{"title":"x","url":"https://evil.example.com/film/1/"}""").RootElement;
        Assert.Null(KinopoiskSite.ToItem(bad, "поиск"));
    }

    [Fact]
    public void ParseEmbeds_OrdersProvidersByResolvability()
    {
        const string json = """
            {"data":[
              {"type":"Turbo","iframeUrl":"https://obrut.show/embed/x"},
              {"type":"Alloha","iframeUrl":"https://stravers.live/?token_movie=a"},
              {"type":"Collaps","iframeUrl":"https://api.embf.net/embed/movie/45349"},
              {"type":"Veoveo","iframeUrl":"https://player.shortener2.link/balancer-api/iframe?movie_id=1077"},
              {"type":"Collaps","iframeUrl":""}
            ]}
            """;

        var embeds = KinoboxClient.ParseEmbeds(json);
        Assert.NotNull(embeds);
        // Alloha first (full HTTP resolve: fileList tree + bnsi per-quality
        // masters, most voiceovers/4K), Collaps second (plain-HTTP m3u8 with
        // the audio group); the empty iframe (a "no content" marker) is
        // dropped, duplicates none
        Assert.Equal(["https://stravers.live/?token_movie=a", "https://api.embf.net/embed/movie/45349",
                      "https://player.shortener2.link/balancer-api/iframe?movie_id=1077",
                      "https://obrut.show/embed/x"], embeds);
    }

    [Fact]
    public void ParseEmbeds_EmptyDataMeansNoContent()
    {
        Assert.Empty(KinoboxClient.ParseEmbeds("""{"data":[{"type":"Collaps","iframeUrl":""}]}""")!);
        Assert.Empty(KinoboxClient.ParseEmbeds("""{"data":[]}""")!);
        // malformed JSON is a transport-level signal, not "no content"
        Assert.Null(KinoboxClient.ParseEmbeds("<html>error</html>"));
    }

    [Fact]
    public void ParseFilmPage_SeriesPrefersVerticalPosterOverOgImageBanner()
    {
        const string html = """
            <meta property="og:image" content="https://cdn.example/get-kinopoisk-image/1/2/1200x630" />
            <img class="film-poster styles_root" alt="Джек Ричер"
                 src="//cdn.example/get-kinopoisk-image/1/2/300x450"
                 srcset="//cdn.example/get-kinopoisk-image/1/2/300x450 1x" />
            <div data-test-id="year">2022</div>
            """;

        var (_, _, _, _, poster) = KinopoiskSite.ParseFilmPage(html);

        Assert.Equal("https://cdn.example/get-kinopoisk-image/1/2/300x450", poster);
        Assert.True(KinopoiskSite.IsLandscapePoster("https://cdn.example/x/1200x630"));
        Assert.False(KinopoiskSite.IsLandscapePoster("https://cdn.example/x/300x450"));
    }

    [Fact]
    public void ParseSuggest_TopResultLeadsAndIdsDedup()
    {
        const string json = """
            {"data":{"suggest":{"top":{
              "topResult":{"global":{"__typename":"TvSeries","id":1209839,
                "title":{"russian":"Джек Ричер","original":"Reacher"},
                "rating":{"kinopoisk":{"value":7.4}},
                "gallery":{"posters":{"kpVertical":{"avatarsUrl":"//cdn.example/img"}}},
                "releaseYears":{"start":2022,"end":null}}},
              "movies":[
                {"movie":{"__typename":"Film","id":417583,"title":{"russian":"Джек Ричер","original":"Jack Reacher"},
                  "rating":{"kinopoisk":{"value":7.2}},"gallery":{"posters":{"kpVertical":{}}},"productionYear":2012}},
                {"movie":{"__typename":"TvSeries","id":1209839,"title":{"russian":"Джек Ричер","original":"Reacher"},
                  "releaseYears":{"start":2022,"end":null}}}
              ]}}}}
            """;

        var items = KinoboxClient.ParseSuggest(json);

        Assert.NotNull(items);
        Assert.Equal(2, items!.Count);
        Assert.Equal("https://www.kinopoisk.ru/series/1209839/", items[0].PageUrl);
        Assert.Equal(2022, items[0].Year);
        Assert.Equal("https://cdn.example/img/136x204", items[0].PosterUrl);
        Assert.Equal("https://www.kinopoisk.ru/film/417583/", items[1].PageUrl);
        Assert.Equal(2012, items[1].Year);
        Assert.Equal(7.2, items[1].Rating);
        Assert.All(items, i => Assert.Equal(KinopoiskSite.SearchCategory, i.Category));
        Assert.Empty(KinoboxClient.ParseSuggest("""{"data":{}}"""));
        Assert.Null(KinoboxClient.ParseSuggest("<html>error</html>"));
    }

    [Fact]
    public void ParseSuggest_NullNodesAreTolerated()
    {
        // the live feed answers "top": null for many queries
        Assert.Empty(KinoboxClient.ParseSuggest("""{"data":{"suggest":{"top":null}}}""", "бёрт")!);
        Assert.Empty(KinoboxClient.ParseSuggest("""{"data":{"suggest":null}}""")!);
        Assert.Empty(KinoboxClient.ParseSuggest("""
            {"data":{"suggest":{"top":{"topResult":null,"movies":[
              {"movie":null},
              {"movie":{"id":7,"title":null,"rating":{"kinopoisk":null},"gallery":{"posters":null}}}
            ]}}}}
            """, "x")!);
    }

    [Fact]
    public void ParseLegacySearch_ReadsSsrResultBlocks()
    {
        const string html = """
            <div class="search_results"><p class="header">Скорее всего, вы искали</p>
            <div class="element"><div class="right"><div class="rating ratingGreenBG" title="6.1 (12">6.1</div></div>
              <p class="pic"><img title="/images/sm_film/258933.jpg" /></p><div class="info">
              <p class="name"><a href="/film/258933/sr/1/" class="js-serp-metrika">Невероятный Бёрт Уандерстоун</a> <span class="year">2013</span></p>
              <span class="gray">The Incredible Burt Wonderstone</span></div><div class="clear"></div></div>
            <div class="element"><div class="info">
              <p class="name"><a href="/film/1168963/">Героическое путешествие (сериал)</a> <span class="year">2017 &ndash; 2024</span></p>
              <span class="gray">(фантастика)</span></div><div class="clear"></div></div>
            <div class="element"><div class="info"><p class="name"><a href="/name/1/">Персона</a></p></div><div class="clear"></div></div>
            </div>
            """;

        var items = KinoboxClient.ParseLegacySearch(html);

        Assert.Equal(2, items.Count);
        Assert.Equal("Невероятный Бёрт Уандерстоун", items[0].Title);
        Assert.Equal("https://www.kinopoisk.ru/film/258933/", items[0].PageUrl);
        Assert.Equal(2013, items[0].Year);
        Assert.Equal(6.1, items[0].Rating);
        Assert.Equal("https://st.kp.yandex.net/images/film_big/258933.jpg", items[0].PosterUrl);
        // the "(сериал)" suffix is dropped, a missing rating block reads as 0
        Assert.Equal("Героическое путешествие", items[1].Title);
        Assert.Equal(2017, items[1].Year);
        Assert.Equal(0, items[1].Rating);
        Assert.All(items, i => Assert.Equal(KinopoiskSite.SearchCategory, i.Category));
        Assert.Empty(KinoboxClient.ParseLegacySearch("<html>ничего не найдено</html>"));
    }

    [Fact]
    public void ParseSuggest_NullIdAndYearFieldsAreSkippedTolerantly()
    {
        const string json = """
            {"data":{"suggest":{"top":{
              "topResult":{"global":{"__typename":"Film","id":null,
                "title":{"russian":"Анонс","original":"Upcoming"},
                "productionYear":null}},
              "movies":[
                {"movie":{"__typename":"Film","id":null,"title":{"russian":"Без идентификатора"}}},
                {"movie":{"__typename":"TvSeries","id":843650,"title":{"russian":"Сериал"},
                  "productionYear":null,"releaseYears":{"start":null,"end":null}}},
                {"movie":{"__typename":"Film","id":263531,"title":{"russian":"С фильмом"},
                  "productionYear":2012}}
              ]}}}}
            """;

        var items = KinoboxClient.ParseSuggest(json);

        // null-id cards are skipped without an exception, years fall back to 0
        Assert.NotNull(items);
        Assert.Equal(2, items!.Count);
        Assert.All(items, i => Assert.True(i.Year is 0 or 2012));
        Assert.Equal("https://www.kinopoisk.ru/series/843650/", items[0].PageUrl);
        Assert.Equal("https://www.kinopoisk.ru/film/263531/", items[1].PageUrl);
    }

    [Fact]
    public void ParseSuggest_QueryFilterDropsFuzzySiteHits()
    {
        const string json = """
            {"data":{"suggest":{"top":{
              "topResult":{"global":{"__typename":"Film","id":1,"title":{"russian":"Мстители: Доктор Дум","original":"Avengers: Doomsday"},"productionYear":2026}},
              "movies":[
                {"movie":{"__typename":"Film","id":2,"title":{"russian":"Мстители","original":"The Avengers"},"productionYear":2012}},
                {"movie":{"__typename":"Film","id":3,"title":{"russian":"","original":"She's Still Here"},"productionYear":2020}},
                {"movie":{"__typename":"Film","id":4,"title":{"russian":"Когда меня не станет","original":"Bury Me When I'm Dead"},"productionYear":2021}},
                {"movie":{"__typename":"Film","id":5,"title":{"russian":"","original":"Vegas Avengers"},"productionYear":2019}}
              ]}}}}
            """;

        // russian match
        Assert.Equal(["https://www.kinopoisk.ru/film/1/", "https://www.kinopoisk.ru/film/2/"],
            KinoboxClient.ParseSuggest(json, "мстит")!.Select(i => i.PageUrl));
        // original-title match counts too
        Assert.Equal(["https://www.kinopoisk.ru/film/1/", "https://www.kinopoisk.ru/film/2/",
                      "https://www.kinopoisk.ru/film/5/"],
            KinoboxClient.ParseSuggest(json, "aveng")!.Select(i => i.PageUrl));
        // a typo with no literal match falls back to the site order
        Assert.Equal(5, KinoboxClient.ParseSuggest(json, "мстителii")!.Count);
        // no query — everything
        Assert.Equal(5, KinoboxClient.ParseSuggest(json)!.Count);
    }

    [Fact]
    public void ParseVeoveoContent_BuildsKinopoiskPageCard()
    {
        const string seriesJson = """
            {"id":89138,"slug":"trigger","year":2018,
             "title":"Триггер","description":"Психолог Артём Стрелецкий...",
             "posterUrl":"https://old.example.com/posters/psv_15200.jpg",
             "contentType":{"id":13,"name":"Сериалы"},
             "kinopoiskId":1100777}
            """;

        var item = KinoboxClient.ParseVeoveoContent(seriesJson);
        Assert.NotNull(item);
        Assert.Equal("https://www.kinopoisk.ru/series/1100777/", item!.PageUrl);
        Assert.Equal("Триггер", item.Title);
        Assert.Equal(2018, item.Year);
        Assert.Equal("https://old.example.com/posters/psv_15200.jpg", item.PosterUrl);
        Assert.Contains("Стрелецкий", item.Description);
        Assert.Equal("поиск", item.Category);

        const string filmJson = """
            {"id":1077,"year":2026,"title":"Возвращенец",
             "posterUrl":"", "contentType":{"id":1,"name":"Фильмы"}, "kinopoiskId":10434169}
            """;
        var film = KinoboxClient.ParseVeoveoContent(filmJson);
        Assert.NotNull(film);
        Assert.Equal("https://www.kinopoisk.ru/film/10434169/", film!.PageUrl);

        // no kinopoisk id → no usable page URL
        Assert.Null(KinoboxClient.ParseVeoveoContent("""{"title":"x","year":2020}"""));
    }
}
