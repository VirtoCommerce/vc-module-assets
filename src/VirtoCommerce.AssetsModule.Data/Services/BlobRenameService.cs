using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.AssetsModule.Core.Services;
using VirtoCommerce.AssetsModule.Data.Validators;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Exceptions;
using VirtoCommerce.Platform.Core.Extensions;

namespace VirtoCommerce.AssetsModule.Data.Services;

/// <summary>
/// A copy of exactly this blob and a delete of the original, not <see cref="IBlobStorageProvider.MoveAsyncPublic"/>:
/// the Azure provider moves every blob whose name starts with the source path, and file-system provider versions
/// before 3.1004.0 do not confine a move to its root. The original is deleted only once the copy is complete.
/// </summary>
public class BlobRenameService(
    IBlobStorageProvider blobProvider,
    IFileExtensionService fileExtensionService,
    ILogger<BlobRenameService> logger)
    : IBlobRenameService
{
    public virtual Task<BlobRenameResult> RenameAsync(BlobRenameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        return RenameValidRequestAsync(request);
    }

    private async Task<BlobRenameResult> RenameValidRequestAsync(BlobRenameRequest request)
    {
        var invalid = await ValidateAsync(request);
        if (invalid is not null)
        {
            return invalid;
        }

        var renamedUrl = GetRenamedUrl(request);

        try
        {
            var refusal = await FindRefusalAsync(request, renamedUrl);
            if (refusal is not null)
            {
                return refusal;
            }

            if (!await TryCopyAsync(request.Url, renamedUrl))
            {
                return Result(BlobRenameStatus.CopyFailed, $"The file could not be copied as '{request.NewName}'. The original is unchanged.");
            }

            if (!await TryRemoveAsync(request.Url))
            {
                return Result(BlobRenameStatus.SourceNotRemoved, $"The file was copied as '{request.NewName}', but the original could not be removed.");
            }

            return new BlobRenameResult { Status = BlobRenameStatus.Renamed, Blob = await GetRenamedBlobAsync(request.NewName, renamedUrl) };
        }
        // Only failures before anything is written get here: the copy and the removal report their own. The
        // provider's message is logged, not returned: it may carry a server path (the file-system provider's
        // "Invalid path ..."), and a provider of another module can say anything.
        catch (PlatformException ex)
        {
            logger.LogWarning(ex, "The blob storage refused to rename {Url} to {NewName}", request.Url, request.NewName);

            return Result(BlobRenameStatus.Refused, "The blob storage refused the rename. The original is unchanged.");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Blob {Url} could not be renamed to {NewName}", request.Url, request.NewName);

            return Result(BlobRenameStatus.Failed, $"The file could not be renamed as '{request.NewName}'. The original is unchanged.");
        }
    }

    protected virtual async Task<BlobRenameResult> ValidateAsync(BlobRenameRequest request)
    {
        var validation = await new BlobRenameRequestValidator().ValidateAsync(request);

        return validation.IsValid
            ? null
            : Result(BlobRenameStatus.Invalid, string.Join(" ", validation.Errors.Select(x => x.ErrorMessage)));
    }

    protected virtual string GetRenamedUrl(BlobRenameRequest request)
    {
        var folderEnd = request.Url.LastIndexOf('/');
        var escapedName = Uri.EscapeDataString(request.NewName);

        // A url without a folder stays without one: Combine("", name) would give "/name".
        return folderEnd < 0 ? escapedName : UrlHelperExtensions.Combine(request.Url[..folderEnd], escapedName);
    }

    protected virtual async Task<BlobRenameResult> FindRefusalAsync(BlobRenameRequest request, string renamedUrl)
    {
        var source = await blobProvider.GetBlobInfoAsync(request.Url);
        if (source is null)
        {
            return Result(BlobRenameStatus.NotFound, $"Blob '{request.Url}' is not found.");
        }

        // Checked here, with a message of its own, rather than left to the provider, whose refusal is not returned.
        if (!await fileExtensionService.IsExtensionAllowedAsync(request.NewName))
        {
            return Result(BlobRenameStatus.Refused, $"File extension '{Path.GetExtension(request.NewName)}' is not allowed.");
        }

        // A case-only rename is refused on every store: on a case-insensitive one the copy would be written onto
        // the source itself and empty it.
        var nameInUrl = Uri.UnescapeDataString(request.Url[(request.Url.LastIndexOf('/') + 1)..]);
        if (string.Equals(nameInUrl, request.NewName, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source.Name, request.NewName, StringComparison.OrdinalIgnoreCase))
        {
            return Result(BlobRenameStatus.NameTaken, $"'{request.NewName}' is the current name, or differs from it only in letter case.");
        }

        // Whether the name is taken is the store's own answer, with its own case rules. A non-empty folder of that
        // name counts too, looked up directly rather than by listing the parent folder. A write onto an empty
        // folder fails when the target is opened, and nothing is removed then.
        var nameTaken = await blobProvider.GetBlobInfoAsync(renamedUrl) is not null ||
                        (await blobProvider.SearchAsync(renamedUrl, null))?.Results?.Count > 0;

        return nameTaken
            ? Result(BlobRenameStatus.NameTaken, $"A file or folder named '{request.NewName}' already exists in this folder.")
            : null;
    }

    protected virtual async Task<bool> TryCopyAsync(string sourceUrl, string targetUrl)
    {
        var targetOpened = false;
        try
        {
            await using var source = await blobProvider.OpenReadAsync(sourceUrl);
            await using var target = await blobProvider.OpenWriteAsync(targetUrl);
            targetOpened = true;
            await source.CopyToAsync(target);

            return true;
        }
        catch (Exception ex) when (ex is not PlatformException || targetOpened)
        {
            logger.LogError(ex, "Blob {Url} could not be copied to {RenamedUrl}", sourceUrl, targetUrl);

            // Only what this request wrote: removing a path it never opened could delete someone else's blob,
            // and on the file system a folder of that name with everything in it.
            if (targetOpened)
            {
                await TryRemoveAsync(targetUrl);
            }

            return false;
        }
    }

    protected virtual async Task<bool> TryRemoveAsync(string url)
    {
        try
        {
            await blobProvider.RemoveAsync([url]);

            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Blob {Url} could not be removed", url);

            return false;
        }
    }

    // The rename has happened by now: a failure to read the renamed blob back must not turn it into an error.
    private async Task<BlobInfo> GetRenamedBlobAsync(string newName, string renamedUrl)
    {
        try
        {
            return await blobProvider.GetBlobInfoAsync(renamedUrl) ?? CreateBlobInfo(newName, renamedUrl);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Renamed blob {RenamedUrl} could not be read back", renamedUrl);

            return CreateBlobInfo(newName, renamedUrl);
        }
    }

    private static BlobRenameResult Result(BlobRenameStatus status, string message) =>
        new() { Status = status, Message = message };

    private static BlobInfo CreateBlobInfo(string name, string url)
    {
        var blobInfo = AbstractTypeFactory<BlobInfo>.TryCreateInstance();
        blobInfo.Name = name;
        blobInfo.Url = url;

        return blobInfo;
    }
}
