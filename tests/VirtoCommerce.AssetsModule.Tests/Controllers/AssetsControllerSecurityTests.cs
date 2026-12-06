using System;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using VirtoCommerce.AssetsModule.Core.Assets;
using VirtoCommerce.AssetsModule.Core.Services;
using VirtoCommerce.AssetsModule.Web.Controllers;
using VirtoCommerce.Platform.Core;
using VirtoCommerce.Platform.Core.Exceptions;
using Xunit;

namespace VirtoCommerce.AssetsModule.Tests.Controllers
{
    /// <summary>
    /// VCST-6016 (Defect 1): the local-storage upload endpoint must not allow the
    /// multipart file name to write outside the configured upload folder.
    /// </summary>
    [Trait("Category", "Unit")]
    public class AssetsControllerSecurityTests : IDisposable
    {
        private const string Boundary = "----localstorageboundary";

        private readonly string _uploadFolder;
        private readonly Mock<IFileExtensionService> _fileExtensionService = new();

        public AssetsControllerSecurityTests()
        {
            _uploadFolder = Path.Combine(Path.GetTempPath(), "AssetsControllerSecurityTests", Guid.NewGuid().ToString("N"), "uploads");
            Directory.CreateDirectory(_uploadFolder);
            _fileExtensionService.Setup(x => x.IsExtensionAllowedAsync(It.IsAny<string>())).ReturnsAsync(true);
        }

        public void Dispose()
        {
            var testRoot = Directory.GetParent(_uploadFolder)?.FullName;
            if (testRoot != null && Directory.Exists(testRoot))
            {
                Directory.Delete(testRoot, recursive: true);
            }
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_WithTraversalFileName_DoesNotWriteOutsideUploadFolder()
        {
            // Arrange
            const string boundary = "----vcst6016boundary";
            var fileName = "../escaped-" + Guid.NewGuid().ToString("N") + ".txt";
            var controller = BuildController($"multipart/form-data; boundary={boundary}", BuildMultipartBody(boundary, fileName, "poc-content"));

            // The path the traversal name would resolve to, one level above the upload folder.
            var escapedPath = Path.GetFullPath(Path.Combine(_uploadFolder, fileName));

            // Act & Assert - a hardened endpoint rejects the name with a PlatformException...
            await Assert.ThrowsAsync<PlatformException>(() => controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object));

            // ...and nothing was written outside the upload folder.
            Assert.False(File.Exists(escapedPath), $"Arbitrary file write outside upload folder: {escapedPath}");
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_WithRootedFileName_DoesNotWriteToAbsolutePath()
        {
            // Arrange - an absolute file name; Path.Combine would otherwise discard the upload root.
            var absoluteTarget = Path.Combine(Path.GetTempPath(), "AssetsControllerSecurityTests", "rooted-" + Guid.NewGuid().ToString("N") + ".txt");
            const string boundary = "----vcst6016boundary";
            var controller = BuildController($"multipart/form-data; boundary={boundary}", BuildMultipartBody(boundary, absoluteTarget, "poc-content"));

            // Act & Assert - rejected with a PlatformException, and no file written to the absolute path.
            await Assert.ThrowsAsync<PlatformException>(() => controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object));

            Assert.False(File.Exists(absoluteTarget), $"Arbitrary file write to absolute path: {absoluteTarget}");
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_WithNormalFileName_WritesInsideUploadFolder()
        {
            // Arrange - a legitimate upload must keep working.
            const string boundary = "----vcst6016boundary";
            var fileName = "normal-" + Guid.NewGuid().ToString("N") + ".txt";
            var controller = BuildController($"multipart/form-data; boundary={boundary}", BuildMultipartBody(boundary, fileName, "hello"));

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object);

            // Assert
            Assert.IsType<OkObjectResult>(result.Result);
            Assert.True(File.Exists(Path.Combine(_uploadFolder, fileName)), "Legitimate upload must be written inside the upload folder.");
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_ExtensionNotAllowed_IsRefusedAndNotWritten()
        {
            // Arrange
            var fileName = "tool-" + Guid.NewGuid().ToString("N") + ".exe";
            _fileExtensionService.Setup(x => x.IsExtensionAllowedAsync(It.Is<string>(path => path.EndsWith(fileName)))).ReturnsAsync(false);
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", BuildMultipartBody(Boundary, fileName, "payload"));

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object);

            // Assert
            var objectResult = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status405MethodNotAllowed, objectResult.StatusCode);
            Assert.Contains("'.exe' is not allowed", objectResult.Value.ToString());
            Assert.False(File.Exists(Path.Combine(_uploadFolder, fileName)), "A file with a refused extension must not be written.");
        }

        [Fact]
        [Obsolete("Covers the overload kept for compatibility")]
        public async Task UploadAssetToLocalFileSystem_OverloadWithoutService_AppliesTheExtensionPolicy()
        {
            // Arrange
            var fileName = "tool-" + Guid.NewGuid().ToString("N") + ".exe";
            _fileExtensionService.Setup(x => x.IsExtensionAllowedAsync(It.Is<string>(path => path.EndsWith(fileName)))).ReturnsAsync(false);
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", BuildMultipartBody(Boundary, fileName, "payload"));
            controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton(_fileExtensionService.Object).BuildServiceProvider();

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync();

            // Assert
            var objectResult = Assert.IsType<ObjectResult>(result.Result);
            Assert.Equal(StatusCodes.Status405MethodNotAllowed, objectResult.StatusCode);
            Assert.False(File.Exists(Path.Combine(_uploadFolder, fileName)));
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_FileOfThatNameExists_IsConflictAndKeepsTheFile()
        {
            // Arrange
            var fileName = "import-" + Guid.NewGuid().ToString("N") + ".csv";
            var existingPath = Path.Combine(_uploadFolder, fileName);
            await File.WriteAllTextAsync(existingPath, "original", TestContext.Current.CancellationToken);
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", BuildMultipartBody(Boundary, fileName, "replacement"));

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object);

            // Assert
            var conflict = Assert.IsType<ConflictObjectResult>(result.Result);
            Assert.Contains("already exists", conflict.Value.ToString());
            Assert.Equal("original", await File.ReadAllTextAsync(existingPath, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_FileInSubfolderExists_IsConflictAndKeepsTheFile()
        {
            // Arrange
            var subfolder = "job-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(Path.Combine(_uploadFolder, subfolder));
            var existingPath = Path.Combine(_uploadFolder, subfolder, "data.csv");
            await File.WriteAllTextAsync(existingPath, "original", TestContext.Current.CancellationToken);
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", BuildMultipartBody(Boundary, subfolder + "/data.csv", "replacement"));

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object);

            // Assert
            Assert.IsType<ConflictObjectResult>(result.Result);
            Assert.Equal("original", await File.ReadAllTextAsync(existingPath, TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_UploadBreaksOff_LeavesNoPartialFile()
        {
            // Arrange: the request body ends with an error in the middle of the file content
            var fileName = "broken-" + Guid.NewGuid().ToString("N") + ".csv";
            var head = Encoding.UTF8.GetBytes($"--{Boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{fileName}\"\r\nContent-Type: text/plain\r\n\r\npartial content");
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", new BreakingStream(head));

            // Act
            await Assert.ThrowsAsync<IOException>(() => controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object));

            // Assert
            Assert.False(File.Exists(Path.Combine(_uploadFolder, fileName)), "A partial file must not stay in the upload folder.");
        }

        [Fact]
        public async Task UploadAssetToLocalFileSystem_FolderOfThatNameExists_IsConflict()
        {
            // Arrange
            var folderName = "folder-" + Guid.NewGuid().ToString("N") + ".csv";
            Directory.CreateDirectory(Path.Combine(_uploadFolder, folderName));
            var controller = BuildController($"multipart/form-data; boundary={Boundary}", BuildMultipartBody(Boundary, folderName, "content"));

            // Act
            var result = await controller.UploadAssetToLocalFileSystemAsync(_fileExtensionService.Object);

            // Assert
            Assert.IsType<ConflictObjectResult>(result.Result);
        }

        private AssetsController BuildController(string contentType, Stream body)
        {
            var platformOptions = Options.Create(new PlatformOptions { LocalUploadFolderPath = _uploadFolder });

            var controller = new AssetsController(
                Mock.Of<IBlobStorageProvider>(),
                Mock.Of<IBlobUrlResolver>(),
                platformOptions,
                Mock.Of<IHttpClientFactory>());

            var httpContext = new DefaultHttpContext();
            httpContext.Request.ContentType = contentType;
            httpContext.Request.Body = body;

            controller.ControllerContext = new ControllerContext { HttpContext = httpContext };

            return controller;
        }

        /// <summary>
        /// Serves the given bytes, then fails as a dropped connection does.
        /// </summary>
        private sealed class BreakingStream(byte[] content) : MemoryStream(content)
        {
            public override int Read(byte[] buffer, int offset, int count) => Fail(base.Read(buffer, offset, count));

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, System.Threading.CancellationToken cancellationToken) =>
                Fail(await base.ReadAsync(buffer, offset, count, cancellationToken));

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, System.Threading.CancellationToken cancellationToken = default) =>
                Fail(await base.ReadAsync(buffer, cancellationToken));

            private static int Fail(int read) => read > 0 ? read : throw new IOException("The connection was closed.");
        }

        private static Stream BuildMultipartBody(string boundary, string fileName, string content)
        {
            var builder = new StringBuilder();
            builder.Append("--").Append(boundary).Append("\r\n");
            builder.Append("Content-Disposition: form-data; name=\"file\"; filename=\"").Append(fileName).Append("\"\r\n");
            builder.Append("Content-Type: text/plain\r\n");
            builder.Append("\r\n");
            builder.Append(content).Append("\r\n");
            builder.Append("--").Append(boundary).Append("--\r\n");

            return new MemoryStream(Encoding.UTF8.GetBytes(builder.ToString()));
        }
    }
}
