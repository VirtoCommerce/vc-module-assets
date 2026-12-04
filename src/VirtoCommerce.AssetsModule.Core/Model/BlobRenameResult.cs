namespace VirtoCommerce.AssetsModule.Core.Assets;

public enum BlobRenameStatus
{
    Renamed,

    /// <summary>
    /// The url or the new name is not acceptable; nothing was read or written.
    /// </summary>
    Invalid,

    NotFound,

    /// <summary>
    /// A file or a non-empty folder with the new name exists, or the new name is the current one in other letter case.
    /// </summary>
    NameTaken,

    /// <summary>
    /// The blob provider refused the operation, e.g. a file extension that is not allowed.
    /// </summary>
    Refused,

    /// <summary>
    /// The copy failed; the original is unchanged.
    /// </summary>
    CopyFailed,

    /// <summary>
    /// The copy exists, but the original could not be removed.
    /// </summary>
    SourceNotRemoved,
}

public class BlobRenameResult
{
    public BlobRenameStatus Status { get; set; }

    /// <summary>
    /// The renamed blob, when <see cref="Status"/> is <see cref="BlobRenameStatus.Renamed"/>.
    /// </summary>
    public BlobInfo Blob { get; set; }

    /// <summary>
    /// The reason, safe to show to the caller: it carries no server paths.
    /// </summary>
    public string Message { get; set; }
}
