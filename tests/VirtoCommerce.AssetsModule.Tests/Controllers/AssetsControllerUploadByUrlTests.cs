using System.Net;
using System.Net.Http;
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
/// Upload by url downloads the remote file on the server. The download fails before the blob store is touched, so
/// these tests need no blob provider.
/// </summary>
[Trait("Category", "Unit")]
public class AssetsControllerUploadByUrlTests
{
    private const string FolderUrl = "catalog";

    [Fact]
    public async Task UploadAsset_RemoteUrl_DownloadsWithThePublicAddressClient()
    {
        var httpClientFactory = CreateHttpClientFactory(new HttpRequestException("refused"));

        await CreateController(httpClientFactory.Object).UploadAssetAsync(FolderUrl, "https://files.example/logo.png");

        httpClientFactory.Verify(x => x.CreateClient(PublicAddressHttpClient.Name), Times.Once);
    }

    // A refused connection carries no status code; casting it to int threw, so the caller got a 500.
    [Fact]
    public async Task UploadAsset_RemoteDownloadRefused_ReturnsBadRequest()
    {
        var httpClientFactory = CreateHttpClientFactory(new HttpRequestException("Host '10.0.0.5' is not a public address."));

        var result = await CreateController(httpClientFactory.Object).UploadAssetAsync(FolderUrl, "http://10.0.0.5/internal.png");

        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        objectResult.Value.ToString().Should().Contain("public");
    }

    // What the connection or the remote server reported stays on the server.
    [Theory]
    [InlineData("Connection refused (files.example:8443)", null)]
    [InlineData("Response status code does not indicate success: 404 (Not Found from internal-proxy-7).", HttpStatusCode.NotFound)]
    public async Task UploadAsset_RemoteDownloadFailed_DoesNotReturnTheFailureText(string failureText, HttpStatusCode? statusCode)
    {
        var httpClientFactory = CreateHttpClientFactory(new HttpRequestException(failureText, inner: null, statusCode));

        var result = await CreateController(httpClientFactory.Object).UploadAssetAsync(FolderUrl, "https://files.example:8443/logo.png");

        var objectResult = result.Result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be((int?)statusCode ?? StatusCodes.Status400BadRequest);
        objectResult.Value.ToString().Should().NotContain(failureText).And.NotContain("8443").And.NotContain("internal-proxy");
    }

    private static Mock<IHttpClientFactory> CreateHttpClientFactory(HttpRequestException failure)
    {
        var httpClientFactory = new Mock<IHttpClientFactory>();
        httpClientFactory
            .Setup(x => x.CreateClient(PublicAddressHttpClient.Name))
            .Returns(() => new HttpClient(new FailingHandler(failure)));

        return httpClientFactory;
    }

    private static AssetsController CreateController(IHttpClientFactory httpClientFactory) =>
        new(Mock.Of<IBlobStorageProvider>(), Mock.Of<IBlobUrlResolver>(), Options.Create(new PlatformOptions()), httpClientFactory)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

    private sealed class FailingHandler(HttpRequestException failure) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(failure);
    }
}
