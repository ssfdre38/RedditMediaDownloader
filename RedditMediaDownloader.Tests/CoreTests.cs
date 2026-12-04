using System.Text.Json;
using RedditMediaDownloader.Core.Models;
using RedditMediaDownloader.Core.Services;

namespace RedditMediaDownloader.Tests;

public sealed class RedditUrlParserTests
{
    [Theory]
    [InlineData("https://www.reddit.com/r/pics/comments/1abc2de/cool_photo/", ParsedTargetKind.Post, "1abc2de", "pics", null)]
    [InlineData("https://old.reddit.com/r/EarthPorn/comments/xyz99/mountain_view/?utm_source=share", ParsedTargetKind.Post, "xyz99", "EarthPorn", null)]
    [InlineData("https://redd.it/9zz88", ParsedTargetKind.Post, "9zz88", null, null)]
    [InlineData("https://www.reddit.com/gallery/gal123", ParsedTargetKind.Post, "gal123", null, null)]
    [InlineData("https://www.reddit.com/user/alice/comments/u555/my_art/", ParsedTargetKind.Post, "u555", null, "alice")]
    public void Parse_PostUrls_ReturnsPostId(string input, ParsedTargetKind kind, string postId, string? sub, string? user)
    {
        var result = RedditUrlParser.Parse(input);
        Assert.Equal(kind, result.Kind);
        Assert.Equal(postId, result.PostId);
        Assert.Equal(sub, result.Subreddit);
        Assert.Equal(user, result.Username);
    }

    [Theory]
    [InlineData("https://www.reddit.com/r/pics/s/AbCdEf1234", ParsedTargetKind.ShareLink)]
    [InlineData("https://v.redd.it/abc123def", ParsedTargetKind.VRedditLink)]
    [InlineData("https://i.redd.it/sample123.jpg", ParsedTargetKind.DirectMedia)]
    [InlineData("https://i.imgur.com/test99.gifv", ParsedTargetKind.DirectMedia)]
    public void Parse_SpecialAndDirectUrls_ClassifiesCorrectly(string input, ParsedTargetKind expected)
    {
        var result = RedditUrlParser.Parse(input);
        Assert.Equal(expected, result.Kind);
    }

    [Fact]
    public void Parse_SubredditUrlWithSortAndTimeframe_ExtractsParameters()
    {
        var result = RedditUrlParser.Parse("https://www.reddit.com/r/wallpapers/top/?t=month");
        Assert.Equal(ParsedTargetKind.Subreddit, result.Kind);
        Assert.Equal("wallpapers", result.Subreddit);
        Assert.Equal(RedditSort.Top, result.Sort);
        Assert.Equal(RedditTimeframe.Month, result.Timeframe);
    }

    [Fact]
    public void Parse_ShorthandSubredditAndUser_WorkCleanly()
    {
        var sub = RedditUrlParser.Parse("r/EarthPorn");
        Assert.Equal(ParsedTargetKind.Subreddit, sub.Kind);
        Assert.Equal("EarthPorn", sub.Subreddit);

        var user = RedditUrlParser.Parse("u/spez");
        Assert.Equal(ParsedTargetKind.User, user.Kind);
        Assert.Equal("spez", user.Username);
    }

    [Fact]
    public void NormalizeHelpers_StripPrefixesAndUrls()
    {
        Assert.Equal("EarthPorn", RedditUrlParser.NormalizeSubreddit("https://www.reddit.com/r/EarthPorn/hot/"));
        Assert.Equal("EarthPorn", RedditUrlParser.NormalizeSubreddit("/r/EarthPorn/"));
        Assert.Equal("EarthPorn", RedditUrlParser.NormalizeSubreddit("EarthPorn"));

        Assert.Equal("cool_user", RedditUrlParser.NormalizeUsername("https://www.reddit.com/user/cool_user/submitted/"));
        Assert.Equal("cool_user", RedditUrlParser.NormalizeUsername("u/cool_user"));
        Assert.Equal("cool_user", RedditUrlParser.NormalizeUsername("cool_user"));
    }

    [Fact]
    public void SplitBatchInput_DeduplicatesAndIgnoresComments()
    {
        var raw = """
            # comment line
            https://redd.it/abc123
            https://redd.it/abc123 https://i.redd.it/test.png

            r/pics
            """;

        var items = RedditUrlParser.SplitBatchInput(raw);
        Assert.Equal(3, items.Count);
        Assert.Equal("https://redd.it/abc123", items[0]);
        Assert.Equal("https://i.redd.it/test.png", items[1]);
        Assert.Equal("r/pics", items[2]);
    }
}

public sealed class RedditMediaExtractorTests
{
    [Fact]
    public void ExtractFromPost_DirectImage_ExtractsImageItem()
    {
        const string json = """
        {
          "id": "p100",
          "subreddit": "EarthPorn",
          "author": "photographer",
          "title": "Sunset &amp; Mountains",
          "permalink": "/r/EarthPorn/comments/p100/sunset/",
          "over_18": false,
          "url_overridden_by_dest": "https://i.redd.it/sunset99.jpg"
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());

        var item = Assert.Single(items);
        Assert.Equal(MediaKind.Image, item.Kind);
        Assert.Equal("Sunset & Mountains", item.PostTitle);
        Assert.Equal("https://i.redd.it/sunset99.jpg", item.MediaUrl);
        Assert.Equal(".jpg", item.FileExtension);
    }

    [Fact]
    public void ExtractFromPost_Gallery_ExtractsInOrderAndUnescapesUrls()
    {
        const string json = """
        {
          "id": "gal1",
          "subreddit": "pics",
          "author": "alice",
          "title": "Trip Gallery",
          "permalink": "/r/pics/comments/gal1/trip/",
          "over_18": false,
          "is_gallery": true,
          "gallery_data": {
            "items": [
              { "media_id": "m2" },
              { "media_id": "m1" }
            ]
          },
          "media_metadata": {
            "m1": {
              "status": "valid",
              "m": "image/png",
              "s": { "u": "https://preview.redd.it/second.png?width=1080&amp;auto=webp" }
            },
            "m2": {
              "status": "valid",
              "m": "image/jpg",
              "s": { "u": "https://preview.redd.it/first.jpg?width=1080&amp;auto=webp" }
            }
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());

        Assert.Equal(2, items.Count);
        Assert.Equal(MediaKind.GalleryImage, items[0].Kind);
        Assert.Equal(1, items[0].GalleryIndex);
        Assert.Equal("https://preview.redd.it/first.jpg?width=1080&auto=webp", items[0].MediaUrl);
        Assert.EndsWith("_01.jpg", items[0].SuggestedFileName);

        Assert.Equal(2, items[1].GalleryIndex);
        Assert.Equal("https://preview.redd.it/second.png?width=1080&auto=webp", items[1].MediaUrl);
        Assert.EndsWith("_02.png", items[1].SuggestedFileName);
    }

    [Fact]
    public void ExtractFromPost_RedditVideo_ExtractsDashAndFallback()
    {
        const string json = """
        {
          "id": "vid7",
          "subreddit": "videos",
          "author": "bob",
          "title": "Cool Clip",
          "permalink": "/r/videos/comments/vid7/cool_clip/",
          "over_18": false,
          "is_video": true,
          "secure_media": {
            "reddit_video": {
              "fallback_url": "https://v.redd.it/abcd1234/DASH_720.mp4?source=fallback",
              "dash_url": "https://v.redd.it/abcd1234/DASHPlaylist.mpd?a=1&amp;b=2",
              "hls_url": "https://v.redd.it/abcd1234/HLSPlaylist.m3u8",
              "has_audio": true,
              "is_gif": false
            }
          }
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());

        var item = Assert.Single(items);
        Assert.Equal(MediaKind.Video, item.Kind);
        Assert.Equal("https://v.redd.it/abcd1234/DASHPlaylist.mpd?a=1&b=2", item.DashManifestUrl);
        Assert.True(item.HasAudio);
        Assert.Equal(".mp4", item.FileExtension);
    }

    [Fact]
    public void ExtractFromPost_ImgurGifv_ConvertsToMp4()
    {
        const string json = """
        {
          "id": "g42",
          "subreddit": "gifs",
          "author": "charlie",
          "title": "Cat Jump",
          "over_18": false,
          "url_overridden_by_dest": "https://i.imgur.com/catjump.gifv"
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());

        var item = Assert.Single(items);
        Assert.Equal(MediaKind.Gif, item.Kind);
        Assert.Equal("https://i.imgur.com/catjump.mp4", item.MediaUrl);
        Assert.Equal(".mp4", item.FileExtension);
    }

    [Fact]
    public void ExtractFromPost_Crosspost_PullsMediaFromParent()
    {
        const string json = """
        {
          "id": "xpost1",
          "subreddit": "all_media",
          "author": "crossposter",
          "title": "Crossposted Photo",
          "over_18": false,
          "url": "https://www.reddit.com/r/orig/comments/orig1/photo/",
          "crosspost_parent_list": [
            {
              "id": "orig1",
              "subreddit": "orig",
              "author": "op",
              "title": "Original Photo",
              "url_overridden_by_dest": "https://i.redd.it/origphoto.png"
            }
          ]
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());

        var item = Assert.Single(items);
        Assert.Equal("xpost1", item.PostId);
        Assert.Equal("all_media", item.Subreddit);
        Assert.Equal("https://i.redd.it/origphoto.png", item.MediaUrl);
    }

    [Fact]
    public void ExtractFromPost_TextOnlyPost_ReturnsEmpty()
    {
        const string json = """
        {
          "id": "txt1",
          "subreddit": "AskReddit",
          "author": "someone",
          "title": "What is your favorite book?",
          "is_self": true,
          "over_18": false,
          "url": "https://www.reddit.com/r/AskReddit/comments/txt1/question/"
        }
        """;

        using var doc = JsonDocument.Parse(json);
        var items = RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions());
        Assert.Empty(items);
    }

    [Fact]
    public void ExtractFromPost_NsfwFilter_RespectsSetting()
    {
        const string json = """
        {
          "id": "nsfw1",
          "subreddit": "test",
          "author": "user",
          "title": "Tagged post",
          "over_18": true,
          "url_overridden_by_dest": "https://i.redd.it/tagged.jpg"
        }
        """;

        using var doc = JsonDocument.Parse(json);
        Assert.Empty(RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions { NsfwFilter = NsfwFilter.SfwOnly }));
        Assert.Single(RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions { NsfwFilter = NsfwFilter.NsfwOnly }));
        Assert.Single(RedditMediaExtractor.ExtractFromPost(doc.RootElement, new MediaFilterOptions { NsfwFilter = NsfwFilter.All }));
    }
}

public sealed class DashAndFileNameTests
{
    [Fact]
    public void DashManifestParser_PicksHighestResolutionVideoAndBestAudio()
    {
        const string mpd = """
        <?xml version="1.0" encoding="UTF-8"?>
        <MPD xmlns="urn:mpeg:dash:schema:mpd:2011">
          <Period>
            <AdaptationSet contentType="video" mimeType="video/mp4">
              <Representation bandwidth="800000" height="480">
                <BaseURL>DASH_480.mp4</BaseURL>
              </Representation>
              <Representation bandwidth="4500000" height="1080">
                <BaseURL>DASH_1080.mp4</BaseURL>
              </Representation>
              <Representation bandwidth="2200000" height="720">
                <BaseURL>DASH_720.mp4</BaseURL>
              </Representation>
            </AdaptationSet>
            <AdaptationSet contentType="audio" mimeType="audio/mp4">
              <Representation bandwidth="64000">
                <BaseURL>DASH_AUDIO_64.mp4</BaseURL>
              </Representation>
              <Representation bandwidth="128000">
                <BaseURL>DASH_AUDIO_128.mp4</BaseURL>
              </Representation>
            </AdaptationSet>
          </Period>
        </MPD>
        """;

        var tracks = DashManifestParser.Parse(mpd, "https://v.redd.it/vid999/DASHPlaylist.mpd?a=1");

        Assert.Equal("https://v.redd.it/vid999/DASH_1080.mp4", tracks.VideoUrl);
        Assert.Equal("https://v.redd.it/vid999/DASH_AUDIO_128.mp4", tracks.AudioUrl);
        Assert.False(tracks.UsesSegmentedTemplates);
    }

    [Fact]
    public void FileNameHelper_SanitizesIllegalAndReservedNames()
    {
        Assert.Equal("_CON", FileNameHelper.SanitizeSegment("CON"));
        Assert.Equal("Hello World Test", FileNameHelper.SanitizeSegment("Hello: World? <Test>..."));
        Assert.Equal(".mp4", FileNameHelper.GetExtensionFromUrl("https://i.imgur.com/abc.gifv"));
        Assert.Equal(".jpg", FileNameHelper.GetExtensionFromUrl("https://preview.redd.it/abc?format=pjpg&auto=webp"));
    }
}
