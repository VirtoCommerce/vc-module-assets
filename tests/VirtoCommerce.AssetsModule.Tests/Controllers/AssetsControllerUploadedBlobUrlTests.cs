using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.AssetsModule.Web.Controllers;
using VirtoCommerce.AssetsModule.Web.Http;
using VirtoCommerce.Platform.Core;
using Xunit;

namespace VirtoCommerce.AssetsModule.Tests.Controllers;

/// <summary>
/// An upload answers with the url of the blob it wrote. The blob is written through the file name escaped, so the url
/// answered is built from that same escaped url: built from the raw name, a name the url grammar reads otherwise
/// (an escape sequence, '#', '?', '\') was answered as another blob.
/// </summary>
[Trait("Category", "Unit")]
public class AssetsControllerUploadedBlobUrlTests
{
    private const string Boundary = "----uploadedbloburlboundary";
    private const string PublicBaseUrl = "https://cdn.example/assets/";

    private static readonly string[] _fileNames =
    [
        "a%20b.png",
        "100%25.png",
        "a#b.png",
        "a?b.png",
        @"a\b.png",
        "100%.png",
        "a b.png",
        "a+b.png",
        "a&b=c;d.png",
        "a(1)[2].png",
        "ü.png",
    ];

    private static readonly (string FolderUrl, string FolderPath)[] _folders =
    [
        ("catalog", "/assets/catalog/"),
        ("https://store.example/catalog", "/catalog/"),
        // As the Azure blob provider lists a folder on a SAS connection, and the Admin Shell uploads to it
        ("https://store.example/catalog/?sv=2022-11-02&sp=rwdl&sig=a%2Fb%3D", "/catalog/"),
    ];

    private string _writtenUrl;

    public static TheoryData<string, string, string> FileNamesInFolders()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (folderUrl, folderPath) in _folders)
        {
            foreach (var fileName in _fileNames)
            {
                data.Add(folderUrl, folderPath, fileName);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FileNamesInFolders))]
    public async Task UploadAsset_File_AnswersTheUrlOfTheBlobItWrote(string folderUrl, string folderPath, string fileName)
    {
        var controller = CreateController(Mock.Of<IHttpClientFactory>());
        controller.HttpContext.Request.ContentType = $"multipart/form-data; boundary={Boundary}";
        controller.HttpContext.Request.Body = BuildMultipartBody(fileName);

        var result = await controller.UploadAssetAsync(folderUrl);

        AssertAnswersTheBlobItWrote(result, folderPath, fileName);
    }

    // Upload by url already answered this way; both uploads now agree.
    [Theory]
    [MemberData(nameof(FileNamesInFolders))]
    public async Task UploadAsset_RemoteUrl_AnswersTheUrlOfTheBlobItWrote(string folderUrl, string folderPath, string fileName)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(PublicAddressHttpClient.Name))
            .Returns(() => new HttpClient(new ContentHandler()));

        var result = await CreateController(httpClientFactory.Object).UploadAssetAsync(folderUrl, "https://files.example/logo.png", fileName);

        AssertAnswersTheBlobItWrote(result, folderPath, fileName);
    }

    // A SAS token of the Azure blob provider is dropped from a listed folder url, so the name is not appended after
    // it. A '#' or '?' in a folder name the file system provider lists unescaped is kept, and so is an empty last
    // segment, which UrlHelperExtensions.Combine would trim.
    [Theory]
    [InlineData("https://acc.blob.core.windows.net/c/f/?sv=2022-11-02&sp=rwdl&sig=a%2Fb%3D", "https://acc.blob.core.windows.net/c/f/a%20b.png")]
    [InlineData("https://acc.blob.core.windows.net/c/f//?sv=2022-11-02&sig=c2ln", "https://acc.blob.core.windows.net/c/f//a%20b.png")]
    [InlineData("https://acc.blob.core.windows.net/c/f//", "https://acc.blob.core.windows.net/c/f//a%20b.png")]
    [InlineData("https://host/assets/C# docs", "https://host/assets/C# docs/a%20b.png")]
    [InlineData("https://host/assets/a?b", "https://host/assets/a?b/a%20b.png")]
    [InlineData("https://host/assets/a?b=c", "https://host/assets/a?b=c/a%20b.png")]
    [InlineData("catalog/?sig=c2ln", "catalog/?sig=c2ln/a%20b.png")]
    [InlineData(null, "/a%20b.png")]
    public async Task UploadAsset_ListedFolderUrl_WritesTheFileIntoThatFolder(string folderUrl, string expectedUrl)
    {
        var controller = CreateController(Mock.Of<IHttpClientFactory>());
        controller.HttpContext.Request.ContentType = $"multipart/form-data; boundary={Boundary}";
        controller.HttpContext.Request.Body = BuildMultipartBody("a b.png");

        await controller.UploadAssetAsync(folderUrl);

        _writtenUrl.Should().Be(expectedUrl);
    }

    private void AssertAnswersTheBlobItWrote(ActionResult<BlobInfo[]> result, string folderPath, string fileName)
    {
        var blob = result.Result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<BlobInfo[]>()
            .Which.Should().ContainSingle().Subject;

        blob.Name.Should().Be(fileName);
        blob.RelativeUrl.Should().Be(_writtenUrl);
        // What a store serving the url reads from its path: the uploaded name, in the folder it was uploaded to.
        Uri.UnescapeDataString(new Uri(blob.Url).AbsolutePath).Should().Be(folderPath + fileName);
    }

    private AssetsController CreateController(IHttpClientFactory httpClientFactory)
    {
        var blobProvider = new Mock<IBlobStorageProvider>();
        blobProvider
            .Setup(x => x.OpenWriteAsync(It.IsAny<string>()))
            .Callback<string>(x => _writtenUrl = x)
            .ReturnsAsync(() => new MemoryStream());

        return new AssetsController(blobProvider.Object, new PublicBaseUrlResolver(), Options.Create(new PlatformOptions()), httpClientFactory)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };
    }

    private static MemoryStream BuildMultipartBody(string fileName)
    {
        var body = $"--{Boundary}\r\n" +
                   $"Content-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\n" +
                   "Content-Type: image/png\r\n" +
                   "\r\n" +
                   "content\r\n" +
                   $"--{Boundary}--\r\n";

        return new MemoryStream(Encoding.UTF8.GetBytes(body));
    }

    // As the Azure blob and the file system providers resolve a url: an absolute one as it is, a relative one joined
    // to the public base; their escapes are kept in both.
    private sealed class PublicBaseUrlResolver : IBlobUrlResolver
    {
        public string GetAbsoluteUrl(string blobKey) =>
            Uri.TryCreate(blobKey, UriKind.Absolute, out var absoluteUrl)
                ? absoluteUrl.AbsoluteUri
                : new Uri(new Uri(PublicBaseUrl), "./" + blobKey).AbsoluteUri;
    }

    private sealed class ContentHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent("content"u8.ToArray()) });
    }
}
