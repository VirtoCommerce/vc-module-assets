using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Web;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.AssetsModule.Core.Services;
using VirtoCommerce.AssetsModule.Web.Helpers;
using VirtoCommerce.AssetsModule.Web.Http;
using VirtoCommerce.AssetsModule.Web.Validators;
using VirtoCommerce.Platform.Core;
using VirtoCommerce.Platform.Core.Common;
using VirtoCommerce.Platform.Core.Exceptions;
using VirtoCommerce.Platform.Core.Swagger;
using VirtoCommerce.Platform.Data.Helpers;

using UrlHelpers = VirtoCommerce.Platform.Core.Extensions.UrlHelperExtensions;

namespace VirtoCommerce.AssetsModule.Web.Controllers
{
    [Route("api/assets")]
    public class AssetsController : Controller
    {
        private readonly IBlobStorageProvider _blobProvider;
        private readonly IBlobUrlResolver _urlResolver;
        private readonly PlatformOptions _platformOptions;
        private readonly IHttpClientFactory _httpClientFactory;

        private static readonly FormOptions _defaultFormOptions = new();

        public AssetsController(IBlobStorageProvider blobProvider, IBlobUrlResolver urlResolver, IOptions<PlatformOptions> platformOptions, IHttpClientFactory httpClientFactory)
        {
            _blobProvider = blobProvider;
            _urlResolver = urlResolver;
            _platformOptions = platformOptions.Value;
            _httpClientFactory = httpClientFactory;
        }

        /// <summary>
        /// This method used to upload files on local disk storage in special uploads folder
        /// </summary>
        /// <returns></returns>
        [HttpPost]
        [Route("localstorage")]
        [Consumes("multipart/form-data")]
        [DisableFormValueModelBinding]
        [DisableRequestSizeLimit]
        [Authorize(PlatformConstants.Security.Permissions.AssetCreate)]
        [UploadFile(AllowMultiple = false, Description = "Upload file to local disk storage in uploads folder", Required = true)]
        public async Task<ActionResult<BlobInfo[]>> UploadAssetToLocalFileSystemAsync()
        {
            var result = new List<BlobInfo>();

            if (!MultipartRequestHelper.IsMultipartContentType(Request.ContentType))
            {
                return BadRequest($"Expected a multipart request, but got {Request.ContentType}");
            }
            var uploadPath = Path.GetFullPath(_platformOptions.LocalUploadFolderPath);
            if (!Directory.Exists(uploadPath))
            {
                Directory.CreateDirectory(uploadPath);
            }

            var boundary = MultipartRequestHelper.GetBoundary(MediaTypeHeaderValue.Parse(Request.ContentType), _defaultFormOptions.MultipartBoundaryLengthLimit);
            var reader = new MultipartReader(boundary, HttpContext.Request.Body);

            var section = await reader.ReadNextSectionAsync();
            if (section != null)
            {
                var hasContentDispositionHeader = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition);

                if (hasContentDispositionHeader && MultipartRequestHelper.HasFileContentDisposition(contentDisposition))
                {
                    var fileName = contentDisposition.FileName.Value;
                    var targetFilePath = GetSafeUploadFilePath(uploadPath, fileName);

                    if (!Directory.Exists(uploadPath))
                    {
                        Directory.CreateDirectory(uploadPath);
                    }

                    await using (var targetStream = System.IO.File.Create(targetFilePath))
                    {
                        await section.Body.CopyToAsync(targetStream);
                    }

                    var blobInfo = AbstractTypeFactory<BlobInfo>.TryCreateInstance();
                    blobInfo.Name = fileName;
                    //Use only file name as Url, for further access to these files need use PlatformOptions.LocalUploadFolderPath
                    blobInfo.Url = fileName;
                    blobInfo.ContentType = MimeTypeResolver.ResolveContentType(fileName);
                    blobInfo.Size = contentDisposition.Size ?? 0;
                    result.Add(blobInfo);
                }
            }

            return Ok(result.ToArray());
        }

        /// <summary>
        /// Resolves the target path for an uploaded file within the upload folder and rejects any
        /// attempt to escape it. Blocks both rooted file names (Path.Combine discards the folder when
        /// the second argument is rooted) and "../"-based traversal.
        /// </summary>
        private static string GetSafeUploadFilePath(string uploadFolderPath, string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
            {
                throw new PlatformException("Invalid upload file name.");
            }

            if (Path.IsPathRooted(fileName))
            {
                throw new PlatformException($"Invalid upload file name '{fileName}'.");
            }

            var uploadRoot = Path.GetFullPath(uploadFolderPath);
            var targetFilePath = Path.GetFullPath(Path.Combine(uploadRoot, fileName));

            var rootWithSeparator = uploadRoot.EndsWith(Path.DirectorySeparatorChar)
                ? uploadRoot
                : uploadRoot + Path.DirectorySeparatorChar;

            if (!targetFilePath.StartsWith(rootWithSeparator, StringComparison.Ordinal))
            {
                throw new PlatformException($"Invalid upload file name '{fileName}'.");
            }

            return targetFilePath;
        }

        /// <summary>
        /// Upload assets to the folder
        /// </summary>
        /// <remarks>
        /// Request body contains a single file when no <paramref name="url"/> is provided.
        /// When <paramref name="url"/> is specified, the file is streamed from the remote URL instead.
        /// </remarks>
        /// <param name="folderUrl">Parent folder url (relative or absolute).</param>
        /// <param name="url">Url for uploaded remote resource (optional)</param>
        /// <param name="name">File name</param>
        /// <returns></returns>
        [HttpPost]
        [Route("")]
        [DisableFormValueModelBinding]
        [DisableRequestSizeLimit]
        [UploadFile(AllowMultiple = false, Description = "Upload file to local disk storage in uploads folder", Required = false)]
        [Authorize(PlatformConstants.Security.Permissions.AssetCreate)]
        public async Task<ActionResult<BlobInfo[]>> UploadAssetAsync([FromQuery] string folderUrl, [FromQuery] string url = null, [FromQuery] string name = null)
        {
            if (url == null && !MultipartRequestHelper.IsMultipartContentType(Request.ContentType))
            {
                return BadRequest($"Expected a multipart request, but got {Request.ContentType}");
            }

            var result = new List<BlobInfo>();
            try
            {
                if (url != null)
                {
                    var fileName = name ?? HttpUtility.UrlDecode(Path.GetFileName(url));
                    var fileUrl = UrlHelpers.Combine(folderUrl ?? "", Uri.EscapeDataString(fileName));
                    var client = _httpClientFactory.CreateClient(PublicAddressHttpClient.Name);
                    await using var remoteStream = await client.GetStreamAsync(url);
                    await using var blobStream = await _blobProvider.OpenWriteAsync(fileUrl);

                    await remoteStream.CopyToAsync(blobStream);
                    var blobInfo = AbstractTypeFactory<BlobInfo>.TryCreateInstance();
                    blobInfo.Name = fileName;
                    blobInfo.RelativeUrl = fileUrl;
                    blobInfo.Url = _urlResolver.GetAbsoluteUrl(fileUrl);
                    result.Add(blobInfo);
                }
                else
                {
                    var boundary = MultipartRequestHelper.GetBoundary(MediaTypeHeaderValue.Parse(Request.ContentType), _defaultFormOptions.MultipartBoundaryLengthLimit);
                    var reader = new MultipartReader(boundary, HttpContext.Request.Body);

                    var section = await reader.ReadNextSectionAsync();
                    if (section != null)
                    {
                        var hasContentDispositionHeader = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var contentDisposition);

                        if (hasContentDispositionHeader && MultipartRequestHelper.HasFileContentDisposition(contentDisposition))
                        {
                            var fileName = contentDisposition.FileName.Value;
                            var targetFilePath = UrlHelpers.Combine(folderUrl ?? "", Uri.EscapeDataString(fileName));
                            var rawTargetFilePath = UrlHelpers.Combine(folderUrl ?? "", fileName);

                            await using (var targetStream = await _blobProvider.OpenWriteAsync(targetFilePath))
                            {
                                await section.Body.CopyToAsync(targetStream);
                            }

                            var blobInfo = AbstractTypeFactory<BlobInfo>.TryCreateInstance();
                            blobInfo.Name = fileName;
                            blobInfo.RelativeUrl = targetFilePath;
                            blobInfo.Url = _urlResolver.GetAbsoluteUrl(rawTargetFilePath);
                            blobInfo.ContentType = MimeTypeResolver.ResolveContentType(fileName);
                            blobInfo.Size = contentDisposition.Size ?? 0;
                            result.Add(blobInfo);
                        }
                    }
                }
            }
            catch (HttpRequestException ex)
            {
                // A refused or failed connection carries no status code.
                return new ObjectResult(new { ex.Message }) { StatusCode = (int?)ex.StatusCode ?? StatusCodes.Status400BadRequest };
            }
            catch (PlatformException exc)
            {
                return new ObjectResult(new { exc.Message }) { StatusCode = StatusCodes.Status405MethodNotAllowed };
            }

            return Ok(result.ToArray());
        }

        /// <summary>
        /// Delete blobs by urls
        /// </summary>
        /// <param name="urls"></param>
        /// <returns></returns>
        [HttpDelete]
        [Route("")]
        [Authorize(PlatformConstants.Security.Permissions.AssetDelete)]
        [ProducesResponseType(typeof(void), StatusCodes.Status204NoContent)]
        public async Task<ActionResult> DeleteBlobsAsync([FromQuery] string[] urls)
        {
            if (urls.IsNullOrEmpty())
            {
                return BadRequest("Please, specify at least one asset URL to delete.");
            }

            await _blobProvider.RemoveAsync(urls);
            return NoContent();
        }

        /// <summary>
        /// SearchAsync asset folders and blobs
        /// </summary>
        /// <param name="folderUrl"></param>
        /// <param name="keyword"></param>
        /// <returns></returns>
        [HttpGet]
        [Route("")]
        [Authorize(PlatformConstants.Security.Permissions.AssetRead)]
        public async Task<ActionResult<BlobEntrySearchResult>> SearchAssetItemsAsync([FromQuery] string folderUrl = null, [FromQuery] string keyword = null)
        {
            var result = await _blobProvider.SearchAsync(folderUrl, keyword);
            return Ok(result);
        }

        /// <summary>
        /// Create new blob folder
        /// </summary>
        /// <param name="folder"></param>
        /// <returns></returns>
        [HttpPost]
        [Route("folder")]
        [Authorize(PlatformConstants.Security.Permissions.AssetCreate)]
        [ProducesResponseType(typeof(void), StatusCodes.Status204NoContent)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        public async Task<ActionResult> CreateBlobFolderAsync([FromBody] BlobFolder folder)
        {
            var validation = await new BlobFolderValidator().ValidateAsync(folder);

            if (!validation.IsValid)
            {
                return BadRequest(new
                {
                    Message = string.Join(" ", validation.Errors.Select(x => x.ErrorMessage)),
                    Errors = validation.Errors
                });
            }

            await _blobProvider.CreateFolderAsync(folder);
            return NoContent();
        }

        /// <summary>
        /// Rename a blob within its own folder
        /// </summary>
        /// <param name="request">The blob url and its new file name</param>
        /// <param name="renameService">Performs the rename; the response carries no server paths</param>
        /// <returns>The renamed blob</returns>
        [HttpPost]
        [Route("rename")]
        // A rename writes a new blob and removes the original: the permissions of an upload and of a delete, both.
        [Authorize(PlatformConstants.Security.Permissions.AssetCreate)]
        [Authorize(PlatformConstants.Security.Permissions.AssetDelete)]
        [ProducesResponseType(typeof(BlobInfo), StatusCodes.Status200OK)]
        [ProducesResponseType(StatusCodes.Status400BadRequest)]
        [ProducesResponseType(StatusCodes.Status404NotFound)]
        [ProducesResponseType(StatusCodes.Status409Conflict)]
        [ProducesResponseType(StatusCodes.Status405MethodNotAllowed)]
        [ProducesResponseType(StatusCodes.Status500InternalServerError)]
        public async Task<ActionResult<BlobInfo>> RenameBlobAsync([FromBody] BlobRenameRequest request, [FromServices] IBlobRenameService renameService)
        {
            if (request is null)
            {
                return BadRequest(new { Message = "The rename request is empty." });
            }

            var result = await renameService.RenameAsync(request);

            return result.Status switch
            {
                BlobRenameStatus.Renamed => Ok(result.Blob),
                BlobRenameStatus.Invalid => BadRequest(new { result.Message }),
                BlobRenameStatus.NotFound => NotFound(new { result.Message }),
                BlobRenameStatus.NameTaken => Conflict(new { result.Message }),
                // As an upload answers a provider's refusal, e.g. a file extension that is not allowed.
                BlobRenameStatus.Refused => new ObjectResult(new { result.Message }) { StatusCode = StatusCodes.Status405MethodNotAllowed },
                _ => StatusCode(StatusCodes.Status500InternalServerError, new { result.Message }),
            };
        }
    }
}
