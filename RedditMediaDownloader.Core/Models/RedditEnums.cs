namespace RedditMediaDownloader.Core.Models;

public enum SourceMode
{
    PastedUrls,
    Subreddit,
    User,
    Personal
}

public enum PersonalFeedKind
{
    Saved,
    Upvoted,
    SubscribedSubreddit,
    Multireddit
}

public enum RedditSort
{
    Hot,
    New,
    Top,
    Rising
}

public enum RedditTimeframe
{
    Hour,
    Day,
    Week,
    Month,
    Year,
    All
}

public enum MediaKind
{
    Image,
    GalleryImage,
    Video,
    Gif
}

public enum NsfwFilter
{
    All,
    SfwOnly,
    NsfwOnly
}

public enum OrientationFilter
{
    Any,
    Landscape,
    Portrait,
    Square
}

public enum FolderOrganization
{
    SmartBySource,
    BySubreddit,
    ByAuthor,
    Flat,
    CustomTemplate
}

public enum WebpConversionMode
{
    KeepOriginal,
    ConvertToJpg,
    ConvertToPng
}

public enum QueueDisplayMode
{
    List,
    Grid
}

public enum WorkspaceTab
{
    Queue,
    Library
}

public enum DownloadStatus
{
    Queued,
    Downloading,
    Muxing,
    Completed,
    Skipped,
    Failed,
    Cancelled
}
