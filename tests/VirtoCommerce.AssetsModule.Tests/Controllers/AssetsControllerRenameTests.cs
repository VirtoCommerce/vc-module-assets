using System;
using System.IO;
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

    [Fact]
    public void RenameBlob_RequiresAssetUpdatePermission()
    {
        var policy = typeof(AssetsController)
            .GetMethod(nameof(AssetsController.RenameBlobAsync))!
            .GetCustomAttribute<AuthorizeAttribute>()!
            .Policy;

        policy.Should().Be("platform:asset:update");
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
    public async Task RenameBlob_SourceUrlWithHiddenFolderStep_ReturnsBadRequestWithoutReading(string url)
    {
        var result = await RenameAsync(new BlobRenameRequest { Url = url, NewName = NewName });

        result.Result.Should().BeOfType<BadRequestObjectResult>();
        _blobProvider.Verify(x => x.OpenReadAsync(It.IsAny<string>()), Times.Never);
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

    [Fact]
    public async Task RenameBlob_FolderWithTheNewNameExists_ReturnsConflictWithoutWriting()
    {
        SetupBlob(SourceUrl);
        var siblings = new BlobEntrySearchResult { Results = [new BlobFolder { Name = "Archive" }] };
        _blobProvider.Setup(x => x.SearchAsync("https://host/assets/catalog", null)).ReturnsAsync(siblings);

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = "archive" });

        result.Result.Should().BeOfType<ConflictObjectResult>();
        VerifyNothingWritten();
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

    // The providers refuse a destination with a forbidden file extension, as an upload does; the source stays.
    [Fact]
    public async Task RenameBlob_ProviderRefusesTheDestination_ReturnsTheReasonAndKeepsTheSource()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream());
        _blobProvider
            .Setup(x => x.OpenWriteAsync(It.IsAny<string>()))
            .ThrowsAsync(new PlatformException("File extension .exe is not allowed."));

        var result = await RenameAsync(new BlobRenameRequest { Url = SourceUrl, NewName = "new.exe" });

        var objectResult = result.Result.Should().BeOfType<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        objectResult.Value.ToString().Should().Contain("not allowed");
        _blobProvider.Verify(x => x.RemoveAsync(It.IsAny<string[]>()), Times.Never);
    }

    private void SetupBlob(string url)
    {
        _blobProvider.Setup(x => x.GetBlobInfoAsync(url)).ReturnsAsync(new BlobInfo { Url = url });
    }

    private void SetupCopyableSource()
    {
        SetupBlob(SourceUrl);
        _blobProvider.Setup(x => x.OpenReadAsync(SourceUrl)).ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes("content")));
        _blobProvider.Setup(x => x.OpenWriteAsync(RenamedUrl)).ReturnsAsync(() => new MemoryStream());
    }

    private void VerifyNothingWritten()
    {
        _blobProvider.Verify(x => x.OpenWriteAsync(It.IsAny<string>()), Times.Never);
        _blobProvider.Verify(x => x.RemoveAsync(It.IsAny<string[]>()), Times.Never);
        _blobProvider.Verify(x => x.MoveAsyncPublic(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private Task<ActionResult<BlobInfo>> RenameAsync(BlobRenameRequest request) =>
        CreateController().RenameBlobAsync(request, NullLogger<AssetsController>.Instance);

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
