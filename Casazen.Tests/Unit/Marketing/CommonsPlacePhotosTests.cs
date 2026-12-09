using System.Text.Json;
using Casazen.Infrastructure.External;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public sealed class CommonsPlacePhotosTests
{
    [Fact]
    public void Rank_DropsMapsPeopleSmallImagesAndNonPhotos()
    {
        var photos = Parse(
            Page(1, "File:Tropea panorama.jpg", 4000, 3000, categories: "Tropea|Views of Tropea"),
            Page(2, "File:Tropea locator map.png", 2400, 2000, mime: "image/png"),
            Page(3, "File:Tropea centro.jpg", 4000, 3000, categories: "Maps of Calabria"),
            Page(4, "File:Mario Bianchi 2019.jpg", 3000, 4000, categories: "Tropea Calcio players|Association football matches in Italy"),
            Page(5, "File:Stemma di Tropea.jpg", 2000, 2000),
            Page(6, "File:Tropea spiaggia.jpg", 1600, 1200),
            Page(7, "File:Tropea scogli.jpg", 1920, 800),
            Page(8, "File:Tropea scan 1890.tif", 5000, 4000, mime: "image/tiff"),
            Page(9, "File:Tropea festa.jpg", 4000, 3000, categories: "People of Tropea"),
            Page(10, "File:Tropea notte.jpg", 1440, 2560),
            Page(11, "File:Tropea Isola Bella.jpg", 3000, 2000, categories: "Blue Flag beaches in Italy"),
            Page(12, "File:Tropea verticale.png", 1080, 1920, mime: "image/png"),
            Page(13, "File:Tropea striscia.jpg", 16000, 3000),
            Page(14, "File:Tropea vicolo.jpg", 2400, 3200));

        var ranked = CommonsPlacePhotos.Rank(photos.Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.Category, i)));

        Assert.Equal(["File:Tropea panorama.jpg", "File:Tropea Isola Bella.jpg", "File:Tropea vicolo.jpg"], ranked.Select(p => p.Title));
    }

    [Fact]
    public void Rank_PutsFeatured4kFirstThenTheOthersByScore()
    {
        var photos = Parse(
            Page(1, "File:A full hd.jpg", 1920, 1280),
            Page(2, "File:B 4k.jpg", 6000, 4000),
            Page(3, "File:C quality.jpg", 2400, 1600, assessments: "quality"),
            Page(4, "File:D featured 4k.jpg", 5000, 3333, assessments: "featured|quality"),
            Page(5, "File:E valued.jpg", 2000, 1333, assessments: "valued"));

        var ranked = CommonsPlacePhotos.Rank(photos.Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.Category, i)));

        Assert.Equal(["File:D featured 4k.jpg", "File:B 4k.jpg", "File:C quality.jpg", "File:E valued.jpg", "File:A full hd.jpg"],
            ranked.Select(p => p.Title));
        Assert.Equal(CommonsAssessment.Featured, ranked[0].Assessment);
        Assert.Equal((5000, 3333), (ranked[0].Width, ranked[0].Height));
        Assert.Equal("https://upload.wikimedia.org/wikipedia/commons/a/ab/D_featured_4k.jpg", ranked[0].OriginalUrl);
    }

    [Theory]
    [InlineData("File:Crocifisso Giovanni Teutonico o Paolo Moerich Duomo di Salò.jpg", "")]
    [InlineData("File:Chiesa di Santa Maria Assunta volta virtù del presbiterio Manerba del Garda.jpg", "")]
    [InlineData("File:Chiesetta di Santa Lucia interno Balbiana.jpg", "")]
    [InlineData("File:Duomo di Salò.jpg", "Interior of Duomo di Salò")]
    [InlineData("File:Chiesa di San Bartholomeo - Vesio - Organ.jpg", "")]
    [InlineData("File:Basilica di Santa Croce.jpg", "Frescoes in Santa Croce (Florence)|Altars in Florence")]
    [InlineData("File:Mausoleo e tomba di Gabriele d'Annunzio.jpg", "")]
    [InlineData("File:Malcesine - memorial tablet.jpg", "")]
    [InlineData("File:David.jpg", "Statues in Piazza della Signoria")]
    [InlineData("File:Frecce tricolori Air show Valtenesi del Garda Manerba .jpg", "")]
    [InlineData("File:Garda 2019.jpg", "Airshows in Italy|Aircraft at Lake Garda")]
    [InlineData("File:Centomiglia.jpg", "Regattas on Lake Garda")]
    [InlineData("File:IMG8529-3 Hotel Astor Private Pier, Limone Sul Garda, Italy, 2017-04.jpg", "")]
    [InlineData("File:Via Tornabuoni.jpg", "Shops in Florence|Restaurants in Florence")]
    [InlineData("File:Arena di Verona.jpg", "Concerts in the Arena di Verona")]
    public void IsJunk_DropsInteriorsObjectsEventsAndBusinesses(string title, string categories) =>
        Assert.True(CommonsPlacePhotos.IsJunk(title, categories.Split('|', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("File:Boats on Lake Garda.jpg", "Boats on Lake Garda|Malcesine")]
    [InlineData("File:Barche sul lago di Garda.jpg", "Ships of Lake Garda")]
    [InlineData("File:Lake Garda - View from Monte Baldo.jpg", "Views of Lake Garda")]
    [InlineData("File:Firenze - Ponte Vecchio.jpg", "Ponte Vecchio|Arno River in Florence")]
    public void IsJunk_KeepsPlacesAndPlainBoats(string title, string categories) =>
        Assert.False(CommonsPlacePhotos.IsJunk(title, categories.Split('|', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData("File:Tropea panorama.jpg", "", true)]
    [InlineData("File:Desenzano.jpg", "Lungolago of Desenzano del Garda", true)]
    [InlineData("File:Firenze.jpg", "Views of Florence from Piazzale Michelangelo", true)]
    [InlineData("File:Salò at dusk.jpg", "Sunsets over Lake Garda", true)]
    [InlineData("File:Spiaggia di Tropea.jpg", "", true)]
    [InlineData("File:Alberobello.jpg", "Centro storico of Alberobello|Aerial photographs of Apulia", true)]
    [InlineData("File:Palazzo comunale Salò.jpg", "Town halls in Lombardy", false)]
    [InlineData("File:Michelangelo's David - right view 2.jpg", "David (Michelangelo)", false)]
    public void IsView_RecognisesViewsLandscapesAndWaterfronts(string title, string categories, bool expected) =>
        Assert.Equal(expected, CommonsPlacePhotos.IsView(title, categories.Split('|', StringSplitOptions.RemoveEmptyEntries)));

    [Theory]
    [InlineData(6000, 4000, true)]
    [InlineData(4000, 6000, true)]
    [InlineData(4912, 7360, true)]
    [InlineData(4800, 7800, false)]
    [InlineData(7785, 12776, false)]
    [InlineData(3000, 3000, true)]
    [InlineData(12000, 12000, false)]
    [InlineData(9000, 8000, false)]
    [InlineData(15850, 9933, true)]
    public void HasPlaceFrame_DropsTallFramesAndHugeSquareDetails(int width, int height, bool expected) =>
        Assert.Equal(expected, CommonsPlacePhotos.HasPlaceFrame(width, height));

    [Fact]
    public void Rank_PutsTheViewsCategoryAndViewsAboveTheGeneralCategory()
    {
        var photos = Parse(
            Page(1, "File:Palazzo comunale Salò.jpg", 7905, 6200, assessments: "featured", categories: "Town halls in Lombardy"),
            Page(2, "File:Lake Garda - View from Monte Baldo.jpg", 6000, 3000, categories: "Monte Baldo"),
            Page(3, "File:Garda dal Rocca.jpg", 6000, 4000, categories: "Garda"));
        var hits = new[]
        {
            new PlacePhotoHit(photos[0], PlacePhotoOrigin.Category, 0),
            new PlacePhotoHit(photos[1], PlacePhotoOrigin.Category, 1),
            new PlacePhotoHit(photos[2], PlacePhotoOrigin.Views, 0),
        };

        var ranked = CommonsPlacePhotos.Rank(hits);

        Assert.Equal(["File:Garda dal Rocca.jpg", "File:Lake Garda - View from Monte Baldo.jpg", "File:Palazzo comunale Salò.jpg"],
            ranked.Select(p => p.Title));
    }

    [Fact]
    public void Rank_PrefersALandscapeFrameAtTheSameQuality()
    {
        var photos = Parse(Page(1, "File:Campanile.jpg", 4000, 6000, assessments: "quality"), Page(2, "File:Lago.jpg", 6000, 4000, assessments: "quality"));

        var ranked = CommonsPlacePhotos.Rank(photos.Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.Category, i)));

        Assert.Equal(["File:Lago.jpg", "File:Campanile.jpg"], ranked.Select(p => p.Title));
    }

    [Fact]
    public void Rank_PrefersPhotosWhoseTitleNamesThePlace()
    {
        var photos = Parse(Page(1, "File:Pizzo - Chiesa.jpg", 4000, 3000), Page(2, "File:Lake_Garda_from_Malcesine.jpg", 4000, 3000));
        var names = CommonsPlacePhotos.NamesOf(new WikidataPlace("Q6414", "Lago di Garda", "Lake Garda", null, null, null));

        var ranked = CommonsPlacePhotos.Rank(photos.Select((p, i) => new PlacePhotoHit(p, PlacePhotoOrigin.Category, i)), names);

        Assert.Equal(["File:Lake_Garda_from_Malcesine.jpg", "File:Pizzo - Chiesa.jpg"], ranked.Select(p => p.Title));
    }

    [Fact]
    public void Rank_PrefersThePlaceCategoryOverFreeTextAndKeepsEachFileOnce()
    {
        var photos = Parse(Page(1, "File:Text 4k.jpg", 4000, 3000), Page(2, "File:Place.jpg", 4000, 3000), Page(3, "File:Wikidata.jpg", 4000, 3000));
        var hits = new[]
        {
            new PlacePhotoHit(photos[0], PlacePhotoOrigin.Text, 0),
            new PlacePhotoHit(photos[1], PlacePhotoOrigin.Text, 1),
            new PlacePhotoHit(photos[1], PlacePhotoOrigin.Category, 5),
            new PlacePhotoHit(photos[2], PlacePhotoOrigin.PlaceImage, 0),
        };

        var ranked = CommonsPlacePhotos.Rank(hits);

        Assert.Equal(["File:Wikidata.jpg", "File:Place.jpg", "File:Text 4k.jpg"], ranked.Select(p => p.Title));
    }

    [Theory]
    [InlineData(6000, 4000, 3840, 3840, 2560)]
    [InlineData(6000, 4000, 1920, 1920, 1280)]
    [InlineData(3000, 2000, 3840, 3000, 2000)]
    [InlineData(4000, 6000, 3840, 3840, 5760)]
    public void RenditionAt_ScalesDownToTheWidthAndNeverUp(int width, int height, int requested, int expectedWidth, int expectedHeight)
    {
        var photo = Parse(Page(1, "File:X.jpg", width, height))[0];

        Assert.Equal((expectedWidth, expectedHeight), CommonsPlacePhotos.RenditionAt(photo, requested));
    }

    [Theory]
    [InlineData("featured|quality", CommonsAssessment.Featured)]
    [InlineData("poty", CommonsAssessment.Featured)]
    [InlineData("quality", CommonsAssessment.Quality)]
    [InlineData("valued", CommonsAssessment.Valued)]
    [InlineData("", CommonsAssessment.None)]
    public void AssessmentOf_ReadsTheBestMarkOfCommons(string value, CommonsAssessment expected) =>
        Assert.Equal(expected, CommonsPlacePhotos.AssessmentOf(value));

    [Fact]
    public void PlaceQueries_SearchTheCommonsCategoryFirstAndNearThePlace()
    {
        var place = new WikidataPlace("Q1", "Lago di Garda", "Lake Garda", "Garda.jpg", 45.6333, 10.6667);

        var queries = CommonsPlacePhotos.PlaceQueries(place);

        Assert.Equal([PlacePhotoOrigin.Views, PlacePhotoOrigin.Category, PlacePhotoOrigin.Category, PlacePhotoOrigin.Nearby], queries.Select(q => q.Origin));
        Assert.StartsWith("deepcategory:\"Views of Lake Garda\" filetype:bitmap filew:>1919 -intitle:map", queries[0].Search);
        Assert.StartsWith($"deepcategory:\"Lake Garda\" {CommonsPlacePhotos.Assessed} filetype:bitmap filew:>1919", queries[1].Search);
        Assert.StartsWith("deepcategory:\"Lake Garda\" filetype:bitmap filew:>1919 -intitle:map -intitle:mappa -intitle:stemma", queries[2].Search);
        Assert.StartsWith("\"Lago di Garda\" nearcoord:5km,45.6333,10.6667 filetype:bitmap filew:>1919", queries[3].Search);
        Assert.All(queries, q => Assert.True(q.Search.Length <= CommonsPlacePhotos.MaxSearchLength));
    }

    [Fact]
    public void PlaceQueries_WithoutCategoryOrCoordinates_AreEmpty() =>
        Assert.Empty(CommonsPlacePhotos.PlaceQueries(new WikidataPlace("Q1", "Tropea", null, null, null, null)));

    [Fact]
    public void TextQueries_StripSearchSyntaxAndStayWithinTheLengthLimit()
    {
        var queries = CommonsPlacePhotos.TextQueries("Tropea insource:/a.*b/ \"Calabria\" -x");

        Assert.Equal(2, queries.Count);
        Assert.All(queries, q =>
        {
            Assert.StartsWith("Tropea insource a. b Calabria -x ", q.Search);
            Assert.Contains("filetype:bitmap filew:>1919", q.Search);
            Assert.True(q.Search.Length <= CommonsPlacePhotos.MaxSearchLength);
        });
        Assert.Contains(CommonsPlacePhotos.Assessed, queries[0].Search);
        Assert.Contains("-intitle:map", queries[1].Search);
        Assert.Empty(CommonsPlacePhotos.TextQueries(" :/* "));
    }

    [Fact]
    public void PlaceOf_SkipsPeopleAndClubsAndPrefersAGeolocatedPlace()
    {
        using var doc = JsonDocument.Parse("""
            {"entities":{
              "Q10":{"labels":{"it":{"value":"Tropea Calcio"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q476028"}}}}],
                "P373":[{"mainsnak":{"datavalue":{"value":"Tropea Calcio"}}}]}},
              "Q11":{"labels":{"it":{"value":"Cipolla rossa di Tropea"}},"claims":{"P373":[{"mainsnak":{"datavalue":{"value":"Red onion of Tropea"}}}]}},
              "Q12":{"labels":{"it":{"value":"Tropea"}},"claims":{"P31":[{"mainsnak":{"datavalue":{"value":{"id":"Q747074"}}}}],
                "P373":[{"mainsnak":{"datavalue":{"value":"Tropea"}}}],"P18":[{"mainsnak":{"datavalue":{"value":"Tropea panorama.jpg"}}}],
                "P625":[{"mainsnak":{"datavalue":{"value":{"latitude":38.6767,"longitude":15.8983}}}}]}}
            }}
            """);

        var place = CommonsPlacePhotos.PlaceOf(doc.RootElement, ["Q10", "Q11", "Q12"]);

        Assert.Equal(new WikidataPlace("Q12", "Tropea", "Tropea", "Tropea panorama.jpg", 38.6767, 15.8983), place);
    }

    [Fact]
    public void SearchIds_KeepsOnlyWikidataItems()
    {
        using var doc = JsonDocument.Parse("""{"search":[{"id":"Q1"},{"id":"P18"},{"id":"Q2"}]}""");

        Assert.Equal(["Q1", "Q2"], CommonsPlacePhotos.SearchIds(doc.RootElement));
    }

    private static List<CommonsPhoto> Parse(params string[] pages)
    {
        using var doc = JsonDocument.Parse("{\"query\":{\"pages\":[" + string.Join(",", pages) + "]}}");
        return WikimediaCommonsClient.Photos(doc.RootElement).ToList();
    }

    private static string Page(int index, string title, int width, int height, string mime = "image/jpeg", string categories = "",
        string assessments = "")
    {
        var name = title["File:".Length..].Replace(' ', '_');
        var info = new
        {
            url = $"https://upload.wikimedia.org/wikipedia/commons/a/ab/{name}",
            thumburl = $"https://upload.wikimedia.org/wikipedia/commons/thumb/a/ab/{name}/500px-{name}",
            thumbwidth = 500,
            thumbheight = 333,
            width,
            height,
            mime,
            descriptionurl = $"https://commons.wikimedia.org/wiki/{title.Replace(' ', '_')}",
            extmetadata = new
            {
                LicenseShortName = new { value = "CC BY-SA 4.0" },
                Artist = new { value = "Anna" },
                Categories = new { value = categories },
                Assessments = new { value = assessments },
            },
        };
        return JsonSerializer.Serialize(new { index, title, imageinfo = new[] { info } });
    }
}
