namespace Libzora.Core;

/// <summary>
/// A device-local, filesystem-maintained identity and mutation stamp. The
/// token must change on content writes even when size and mtime are restored,
/// and on file replacement. It is not a content hash or a cloud identifier.
/// </summary>
public sealed record LocalFileChangeStamp(bool Exists, long Length, string Token);

public interface ILocalFileChangeStampSource
{
    /// <summary>
    /// Null means the filesystem/platform cannot establish a reliable stamp;
    /// callers must verify bytes instead. A missing file has Exists=false.
    /// </summary>
    LocalFileChangeStamp? Read(string path);
}
