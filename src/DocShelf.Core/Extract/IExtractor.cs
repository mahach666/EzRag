namespace DocShelf.Extract;

public interface IExtractor
{
    string Name { get; }

    /// <param name="path">The stored original (its extension tells the format).</param>
    /// <param name="outDir">Where derived files (figure crops, page renders) go; <see cref="Block.Image"/> is relative to it.</param>
    Task<ParsedDocument> ExtractAsync(string path, string outDir, ExtractOptions opts, CancellationToken ct);
}
