namespace VirtoCommerce.AssetsModule.Core.Assets;

public class BlobRenameRequest
{
    public string Url { get; set; }

    /// <summary>
    /// The new file name, without a folder: the blob stays in its own folder.
    /// </summary>
    public string NewName { get; set; }
}
