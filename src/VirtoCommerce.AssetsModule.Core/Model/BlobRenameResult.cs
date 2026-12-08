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
    /// A file extension that is not allowed, or another refusal of the blob provider (its details are logged).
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

    /// <summary>
    /// An unexpected error before anything was written; the original is unchanged. The details are logged.
    /// </summary>
    Failed,
}

public class BlobRenameResult
{
    public BlobRenameStatus Status { get; set; }

    /// <summary>
    /// The renamed blob, when <see cref="Status"/> is <see cref="BlobRenameStatus.Renamed"/>.
    /// </summary>
    public BlobInfo Blob { get; set; }

    /// <summary>
    /// The reason, safe to show to the caller: written by the service, never a provider's or an exception's message,
    /// so it carries no server paths.
    /// </summary>
    public string Message { get; set; }
}
