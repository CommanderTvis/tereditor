namespace Tereditor.Host.Core;

internal interface ITerminalProcess : IAsyncDisposable
{
    string Id { get; }
    int Pid { get; }
    string? CurrentDirectory { get; }
    bool IsBusy { get; }
    // True while the terminal reads a secret: canonical input with echo off.
    bool IsPasswordInput => false;
    Task<int> Exit { get; }
    // Each chunk is owned by the reader, which releases it once nothing it handed the chunk to still reads it.
    IAsyncEnumerable<TerminalChunk> ReadAsync(CancellationToken cancellationToken = default);
    ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default);
    ValueTask ResizeAsync(int columns, int rows, CancellationToken cancellationToken = default);
    // The grid's size in pixels too (0: unknown), for the window size programs read to size images. Processes without one ignore it.
    ValueTask ResizeWithPixelsAsync(int columns, int rows, int pixelWidth, int pixelHeight, CancellationToken cancellationToken = default) =>
        ResizeAsync(columns, rows, cancellationToken);
    ValueTask KillAsync(CancellationToken cancellationToken = default);
}