using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.AssetsModule.Core.Services;
using VirtoCommerce.AssetsModule.Data.Services;
using VirtoCommerce.AssetsModule.Web.Controllers;
using VirtoCommerce.Platform.Core;
using VirtoCommerce.Platform.Core.Exceptions;
using Xunit;

namespace VirtoCommerce.AssetsModule.Tests.Controllers;

/// <summary>
/// Rename used to be a copy through upload by url plus a delete, which cannot work once that download is limited to
/// public hosts and the blob store itself is internal. It is now a copy inside the store, limited to the blob's own
/// folder.
/// </summary>
[Trait("Category", "Unit")]
public class AssetsControllerRenameTests
{
    private const string SourceUrl = "https://host/assets/catalog/old.png";
    private const string RenamedUrl = "https://host/assets/catalog/new%20name.png";
    private const string NewName = "new name.png";

    private readonly Mock<IBlobStorageProvider> _blobProvider = new();
    private readonly Mock<IFileExtensionService> _fileExtensionService = new();

    public AssetsControllerRenameTests()
    {
        _fileExtensionService.Setup(x => x.IsExtensionAllowedAsync(It.IsAny<string>())).ReturnsAsync(true);
    }

    // A rename writes a new blob and removes the original, so it needs what an upload and a delete need, both. The
    // admin shows the Rename button for exactly these two permissions.
    [Fact]
    public void RenameBlob_RequiresAssetCreateAndAssetDeletePermissions()
    {
        var policies = typeof(AssetsController)
            .GetMethod(nameof(AssetsController.RenameBlobAsync))!
            .GetCustomAttributes<AuthorizeAttribute>()
            .Select(x => x.Policy);

        policies.Should().BeEquivalentTo("platform:asset:create", "platform:asset:delete");
    }

    [Theory]
    [InlineData("../escaped.png")]
    [InlineData("other/new.png")]
    [InlineData(@"other\new.png")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("")]
    public async Task RenameBlob_NewNameIsNotAPlainFileName_ReturnsBadRequestWithoutWriting(string newName)
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = newName });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task RenameBlob_FolderUrl_ReturnsBadRequestWithoutWriting()
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = "https://host/assets/catalog/", NewName = NewName });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        VerifyNothingWritten();
    }

    // The providers unescape the url, so an encoded separator or a '..' would read the source from another folder,
    // on the file-system provider even from a sibling of the storage root.
    [Theory]
    [InlineData("..%2Fassets-private%2Fsecret.txt")]
    [InlineData("https://host/assets/catalog/..%2F..%2Fsecret.txt")]
    [InlineData("https://host/assets/catalog/sub%5Csecret.txt")]
    [InlineData(@"https://host/assets/catalog\secret.txt")]
    [InlineData("https://host/assets/catalog/../secret.txt")]
    [InlineData("https://host/assets/catalog/%2e%2e/secret.txt")]
    // The Azure provider decodes an absolute url twice, and its second decoding also reads %uXXXX.
    [InlineData("https://host/assets/catalog/sub%252Fsecret.txt")]
    [InlineData("https://host/assets/catalog/%252E%252E/other/secret.txt")]
    [InlineData("https://host/assets/catalog/%25255C%25252E%25252E/secret.txt")]
    [InlineData("https://host/assets/catalog/sub%u002fsecret.txt")]
    [InlineData("https://host/assets/catalog/sub%25u002fsecret.txt")]
    public async Task RenameBlob_SourceUrlWithHiddenFolderStep_ReturnsBadRequestWithoutReading(string url)
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = url, NewName = NewName });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _blobProvider.Verify(x => x.OpenReadAsync(It.IsAny<string>()), Times.Never);
        VerifyNothingWritten();
    }

    // The admin renames a file by its listed url, which on a SAS connection of the Azure blob provider carries the
    // token, its signature often with an encoded '/', refused before as a hidden folder step.
    [Theory]
    [InlineData("?sv=2022-11-02&sp=rwdl&sig=a%2Fb%3D")]
    [InlineData("?sv=2022-11-02&sig=c2ln&se=2099-01-01T00%3A00%3A00Z")]
    public async Task RenameBlob_SourceUrlWithASasToken_RenamesTheFileItsPathNames(string token)
    {
        SetupCopyableSource();

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl + token, NewName = NewName });

        result.Result.Should().BeOfType<OkObjectResult>();
        _blobProvider.Verify(x => x.RemoveAsync(new[] { SourceUrl }), Times.Once);
        _blobProvider.Verify(x => x.OpenReadAsync(It.Is<string>(url => url.Contains('?'))), Times.Never);
    }

    // The file system provider lists a folder with its name unescaped: a '#' or '?' in it is part of the path.
    [Theory]
    [InlineData("https://host/assets/C# docs")]
    [InlineData("https://host/assets/a?b")]
    public async Task RenameBlob_FolderNamedWithAHashOrAQuestionMark_RenamesInThatFolder(string folderUrl)
    {
        var sourceUrl = $"{folderUrl}/old.png";
        _blobProvider.Setup(x => x.GetBlobInfoAsync(sourceUrl)).ReturnsAsync(new BlobInfo { Url = sourceUrl });
        _blobProvider.Setup(x => x.OpenReadAsync(sourceUrl)).ReturnsAsync(() => new MemoryStream());
        _blobProvider.Setup(x => x.OpenWriteAsync($"{folderUrl}/new%20name.png")).ReturnsAsync(() => new MemoryStream());

        var result = await RenameAsync(new BlobRenameRequest { Url = sourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<OkObjectResult>();
        _blobProvider.Verify(x => x.RemoveAsync(new[] { sourceUrl }), Times.Once);
    }

    // With the token the url did not end with '/', and passed for a file
    [Fact]
    public async Task RenameBlob_FolderUrlWithASasToken_ReturnsBadRequestWithoutWriting()
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = "https://host/assets/catalog/?sv=2022-11-02&sp=rwdl&sig=c2ln", NewName = NewName });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task RenameBlob_CopyFails_RemovesThePartialCopyAndKeepsTheSource()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(new FailingStream());
        _blobProvider.Setup(x => x.OpenWriteAsync(RenamedUrl)).ReturnsAsync(new MemoryStream());

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        objectResult.Value.ToString().Should().Contain("original is unchanged").And.NotContain("connection reset");
        _blobProvider.Verify(x => x.RemoveAsync(new[] { RenamedUrl }), Times.Once);
        _blobProvider.Verify(x => x.RemoveAsync(new[] { SourceUrl }), Times.Never);
    }

    // A target that was never opened is never removed: on the file system, a write onto a folder of that name fails,
    // and removing that path would delete the folder with everything in it.
    [Fact]
    public async Task RenameBlob_TargetCannotBeOpened_RemovesNothing()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream());
        _blobProvider.Setup(x => x.OpenWriteAsync(RenamedUrl)).ThrowsAsync(new UnauthorizedAccessException(@"Access to the path 'C:\storage\catalog\new name.png' is denied."));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        objectResult.Value.ToString().Should().NotContain("storage");
        _blobProvider.Verify(x => x.RemoveAsync(It.IsAny<string[]>()), Times.Never);
    }

    [Fact]
    public async Task RenameBlob_PartialCopyCannotBeRemoved_StillReportsTheCopyFailure()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(new FailingStream());
        _blobProvider.Setup(x => x.OpenWriteAsync(RenamedUrl)).ReturnsAsync(new MemoryStream());
        _blobProvider.Setup(x => x.RemoveAsync(new[] { RenamedUrl })).ThrowsAsync(new IOException("locked"));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<ObjectResult>().Which.Value.ToString().Should().Contain("original is unchanged");
    }

    // A folder of that name is looked up directly, not by listing the whole parent folder.
    [Fact]
    public async Task RenameBlob_FolderWithTheNewNameExists_ReturnsConflictWithoutWriting()
    {
        SetupBlob(SourceUrl);
        var folderContent = new BlobEntrySearchResult { Results = [new BlobInfo { Name = "inside.png" }] };
        _blobProvider.Setup(x => x.SearchAsync("https://host/assets/catalog/archive", null)).ReturnsAsync(folderContent);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = "archive" });

        result.Result.Should().BeOfType<ConflictObjectResult>();
        _blobProvider.Verify(x => x.SearchAsync("https://host/assets/catalog", It.IsAny<string>()), Times.Never);
        VerifyNothingWritten();
    }

    // On a case-insensitive store the copy would be written onto the source itself and empty it.
    [Theory]
    [InlineData("OLD.png")]
    [InlineData("old.png")]
    public async Task RenameBlob_SameNameOrOnlyLetterCaseDiffers_ReturnsConflictWithoutWriting(string newName)
    {
        _blobProvider.Setup(x => x.GetBlobInfoAsync(SourceUrl)).ReturnsAsync(new BlobInfo { Url = SourceUrl, Name = "old.png" });

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = newName });

        result.Result.Should().BeOfType<ConflictObjectResult>();
        VerifyNothingWritten();
    }

    // Whether a name is taken is the store's answer: on a case-sensitive store 'Other.png' is free next to 'other.png'.
    [Fact]
    public async Task RenameBlob_NameDiffersInCaseFromAnotherFileTheStoreKeepsApart_Renames()
    {
        SetupCopyableSource("https://host/assets/catalog/Other.png");
        _blobProvider.Setup(x => x.GetBlobInfoAsync("https://host/assets/catalog/other.png")).ReturnsAsync(new BlobInfo { Name = "other.png" });

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = "Other.png" });

        result.Result.Should().BeOfType<OkObjectResult>();
        _blobProvider.Verify(x => x.RemoveAsync(new[] { SourceUrl }), Times.Once);
    }

    // Combine("", name) would give "/name": a url without a folder keeps none.
    [Fact]
    public async Task RenameBlob_UrlWithoutAFolder_RenamesWithoutAddingOne()
    {
        _blobProvider.Setup(x => x.GetBlobInfoAsync("old.png")).ReturnsAsync(new BlobInfo { Url = "old.png" });
        _blobProvider.Setup(x => x.OpenReadAsync("old.png")).ReturnsAsync(() => new MemoryStream());
        _blobProvider.Setup(x => x.OpenWriteAsync("new.png")).ReturnsAsync(() => new MemoryStream());

        var result = await RenameAsync(new BlobRenameRequest { Url = "old.png", NewName = "new.png" });

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BlobInfo>().Which.Url.Should().Be("new.png");
        _blobProvider.Verify(x => x.RemoveAsync(new[] { "old.png" }), Times.Once);
    }

    [Fact]
    public async Task RenameBlob_SourceCannotBeRemoved_SaysTheCopyExists()
    {
        SetupCopyableSource();
        _blobProvider.Setup(x => x.RemoveAsync(new[] { SourceUrl })).ThrowsAsync(new IOException("locked"));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        objectResult.Value.ToString().Should().Contain("was copied as").And.Contain("could not be removed").And.NotContain("locked");
    }

    // An Ok without a value answers 204 with no body, and the admin would report a rename that happened as a failure.
    [Fact]
    public async Task RenameBlob_RenamedBlobNotReadBack_StillReturnsItsNameAndUrl()
    {
        SetupCopyableSource();

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var blob = result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BlobInfo>().Subject;
        blob.Name.Should().Be(NewName);
        blob.Url.Should().Be(RenamedUrl);
    }

    [Fact]
    public async Task RenameBlob_EmptyBody_ReturnsBadRequest()
    {
        var result = await RenameAsync(null);

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task RenameBlob_SourceMissing_ReturnsNotFoundWithoutWriting()
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<NotFoundObjectResult>();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task RenameBlob_DestinationExists_ReturnsConflictWithoutWriting()
    {
        SetupBlob(SourceUrl);
        SetupBlob(RenamedUrl);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<ConflictObjectResult>();
        VerifyNothingWritten();
    }

    [Fact]
    public async Task RenameBlob_ValidName_CopiesIntoTheSameFolderDeletesTheSourceAndReturnsTheRenamedBlob()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes("content")));
        var written = new KeepOpenStream();
        _blobProvider.Setup(x => x.OpenWriteAsync(RenamedUrl)).ReturnsAsync(written);
        var renamed = new BlobInfo { Url = RenamedUrl, Name = NewName };
        _blobProvider
            .Setup(x => x.RemoveAsync(new[] { SourceUrl }))
            .Callback(() => _blobProvider.Setup(x => x.GetBlobInfoAsync(RenamedUrl)).ReturnsAsync(renamed))
            .Returns(Task.CompletedTask);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeSameAs(renamed);
        Encoding.UTF8.GetString(written.ToArray()).Should().Be("content");
        _blobProvider.Verify(x => x.RemoveAsync(new[] { SourceUrl }), Times.Once);
        _blobProvider.Verify(x => x.MoveAsyncPublic(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    // A forbidden file extension is refused before anything is read or written, with the service's own message.
    [Fact]
    public async Task RenameBlob_ExtensionNotAllowed_ReturnsTheReasonWithoutWriting()
    {
        SetupBlob(SourceUrl);
        _fileExtensionService.Setup(x => x.IsExtensionAllowedAsync("new.exe")).ReturnsAsync(false);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = "new.exe" });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        objectResult.Value.ToString().Should().Contain("'.exe' is not allowed");
        _blobProvider.Verify(x => x.OpenReadAsync(It.IsAny<string>()), Times.Never);
        VerifyNothingWritten();
    }

    // Any other refusal of the provider is answered without its message, which may carry a server path.
    [Fact]
    public async Task RenameBlob_ProviderRefuses_ReturnsAGenericReasonAndKeepsTheSource()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream());
        _blobProvider
            .Setup(x => x.OpenWriteAsync(It.IsAny<string>()))
            .ThrowsAsync(new PlatformException(@"Invalid path C:storagecatalog
ew name.png"));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        objectResult.Value.ToString().Should().Contain("refused").And.NotContain("C:\\").And.NotContain("Invalid path");
        _blobProvider.Verify(x => x.RemoveAsync(It.IsAny<string[]>()), Times.Never);
    }

    // A failure of the provider while checking, e.g. a storage SDK error, is a 500 with a body, not an unhandled exception.
    [Fact]
    public async Task RenameBlob_ProviderFailsWhileChecking_ReturnsServerErrorWithoutWriting()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.SearchAsync(It.IsAny<string>(), It.IsAny<string>())).ThrowsAsync(new IOException(@"\fileservershare is unreachable"));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status500InternalServerError);
        objectResult.Value.ToString().Should().Contain("original is unchanged").And.NotContain("fileserver");
        VerifyNothingWritten();
    }

    // The rename has happened once the source is removed: a failed read-back still answers with the renamed blob.
    [Fact]
    public async Task RenameBlob_ReadBackFails_StillReturnsTheRenamedBlob()
    {
        SetupCopyableSource();
        _blobProvider
            .Setup(x => x.RemoveAsync(new[] { SourceUrl }))
            .Callback(() => _blobProvider.Setup(x => x.GetBlobInfoAsync(RenamedUrl)).ThrowsAsync(new IOException("timeout")))
            .Returns(Task.CompletedTask);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = NewName });

        result.Result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<BlobInfo>().Which.Url.Should().Be(RenamedUrl);
    }

    private void SetupBlob(string url)
    {
        _blobProvider.Setup(x => x.GetBlobInfoAsync(url)).ReturnsAsync(new BlobInfo { Url = url });
    }

    private void SetupCopyableSource(string renamedUrl = RenamedUrl)
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes("content")));
        _blobProvider.Setup(x => x.OpenWriteAsync(renamedUrl)).ReturnsAsync(() => new MemoryStream());
    }

    private void VerifyNothingWritten()
    {
        _blobProvider.Verify(x => x.OpenWriteAsync(It.IsAny<string>()), Times.Never);
        _blobProvider.Verify(x => x.RemoveAsync(It.IsAny<string[]>()), Times.Never);
        _blobProvider.Verify(x => x.MoveAsyncPublic(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private Task<ActionResult<BlobInfo>> RenameAsync(BlobRenameRequest request) =>
        CreateController().RenameBlobAsync(request, new BlobRenameService(_blobProvider.Object, _fileExtensionService.Object, NullLogger<BlobRenameService>.Instance));

    private AssetsController CreateController() =>
        new(_blobProvider.Object, Mock.Of<IBlobUrlResolver>(), Options.Create(new PlatformOptions()), Mock.Of<IHttpClientFactory>())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private sealed class FailingStream : MemoryStream
    {
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            Task.FromException(new IOException("connection reset"));
    }

    // The controller disposes the target stream; the copied bytes are read back after that.
    private sealed class KeepOpenStream : MemoryStream
    {
        protected override void Dispose(bool disposing)
        {
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
