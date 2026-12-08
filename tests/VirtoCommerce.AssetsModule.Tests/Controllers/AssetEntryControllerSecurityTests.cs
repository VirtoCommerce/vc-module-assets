using System.Linq;
using Microsoft.AspNetCore.Authorization;
using VirtoCommerce.AssetsModule.Web.Controllers;
using VirtoCommerce.Platform.Core;
using Xunit;

namespace VirtoCommerce.AssetsModule.Tests.Controllers;

[Trait("Category", "Unit")]
public class AssetEntryControllerSecurityTests
{
    [Theory]
    [InlineData(nameof(AssetEntryController.Search))]
    [InlineData(nameof(AssetEntryController.Get))]
    public void ReadingAssetEntries_RequiresAssetRead(string actionName)
    {
        var policies = typeof(AssetEntryController).GetMethod(actionName)!
            .GetCustomAttributes(typeof(AuthorizeAttribute), inherit: true)
            .Cast<AuthorizeAttribute>()
            .Select(x => x.Policy);

        Assert.Contains(PlatformConstants.Security.Permissions.AssetRead, policies);
    }
}
