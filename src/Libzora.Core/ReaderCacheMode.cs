namespace Libzora.Core;

/// <summary>Local resource preference. Never part of a book's pagination identity.</summary>
public enum ReaderCacheMode
{
    Smart = 0,
    Compact = 1,
    Performance = 2
}
