namespace EzRag.Indexing;

/// <summary>
/// What a file is doing right now. These are codes, not sentences, so that the web page can show them in the
/// language of the user. A code may be followed by a space and "done/total".
/// </summary>
public static class Stages
{
    public const string Queued = "queued";
    public const string Reading = "reading";

    public static string Embedding(int done, int total) => $"embedding {done}/{total}";

    public static string Describing(int done, int total) => $"describing {done}/{total}";
}
