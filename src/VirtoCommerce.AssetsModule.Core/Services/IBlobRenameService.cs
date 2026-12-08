using System.Threading.Tasks;
using VirtoCommerce.AssetsModule.Core.Assets;

namespace VirtoCommerce.AssetsModule.Core.Services;

/// <summary>
/// Renames a blob within its own folder, through the registered blob storage provider.
/// </summary>
public interface IBlobRenameService
{
    Task<BlobRenameResult> RenameAsync(BlobRenameRequest request);
}
