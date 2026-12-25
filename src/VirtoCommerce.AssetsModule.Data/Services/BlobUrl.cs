using System;
using System.Linq;

namespace VirtoCommerce.AssetsModule.Data.Services;

public static class BlobUrl
{
    /// <summary>
    /// An absolute url without its query when the query is a shared access signature, one with a <c>sig</c>
    /// parameter; any other url as it is. On a SAS connection the Azure Blob provider lists every folder and file with
    /// the connection's token as the query (<c>…/c/f/?sv=…&amp;sig=…</c>), and the admin sends that url back. A file
    /// name appended to it would follow the token, so the url would still name the folder. Any other '?' or '#' is
    /// kept: the file system provider lists a folder with its name unescaped, so <c>…/assets/C# docs</c> names a
    /// folder. The url is cut as written, so its path keeps its escapes.
    /// </summary>
    public static string WithoutSasToken(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return url;
        }

        var queryStart = url.IndexOf('?');
        if (queryStart < 0)
        {
            return url;
        }

        var queryEnd = url.IndexOf('#', queryStart);
        var query = queryEnd < 0 ? url[(queryStart + 1)..] : url[(queryStart + 1)..queryEnd];

        return query.Split('&').Any(x => x.StartsWith("sig=", StringComparison.Ordinal)) ? url[..queryStart] : url;
    }
}
