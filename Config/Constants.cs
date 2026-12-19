namespace PixivArtworkSync.Config;

public static class Constants
{
    public const string UpdatesDirName = "updates";
    public const string NovelDbDirName = "noveldb";
    public const string SyncDatabaseFileName = "SyncDatabase.json";
    public const string SyncStateFileName = "SyncState.json";
    public const string AuthorsFileName = "Authors.json";
    public const string DownloadedIllustsFileName = "DownloadedIllusts.bytes";
    public const string DownloadedNovelsFileName = "DownloadedNovels.bytes";

    public const string LaneIllust = "illust";
    public const string LaneNovel = "novel";

    public const string KindIllust = "illust";
    public const string KindManga = "manga";
    public const string KindUgoira = "ugoira";
    public const string KindNovel = "novel";

    // ---------------------------------------------------------------- aiType

    /// <summary>Pixiv aiType：历史作品回填，未作标注。</summary>
    public const int AiTypeUnspecified = 0;

    /// <summary>Pixiv aiType：作者明确标注为非 AI。</summary>
    public const int AiTypeNotAi = 1;

    /// <summary>Pixiv aiType：作者明确标注为 AI 生成。只有这个值才是 AI 作品。</summary>
    public const int AiTypeGenerated = 2;
}
