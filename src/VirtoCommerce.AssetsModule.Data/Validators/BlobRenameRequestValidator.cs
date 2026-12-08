using System;
using System.IO;
using System.Linq;
using System.Web;
using FluentValidation;
using VirtoCommerce.AssetsModule.Core.Assets;

namespace VirtoCommerce.AssetsModule.Data.Validators;

public class BlobRenameRequestValidator : AbstractValidator<BlobRenameRequest>
{
    public BlobRenameRequestValidator()
    {
        RuleFor(x => x.Url)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage("Blob url must not be empty.")
            .Must(x => !x.EndsWith('/'))
            .WithMessage("Only a file can be renamed.")
            .Must(HasNoHiddenFolderSteps)
            .WithMessage("Blob url must not contain encoded separators, backslashes or '..' segments.");

        // A plain file name only, so the renamed blob stays in its own folder.
        RuleFor(x => x.NewName)
            .Cascade(CascadeMode.Stop)
            .NotEmpty()
            .WithMessage("New name must not be empty.")
            .Must(x => x is not "." and not "..")
            .WithMessage("New name must be a file name.")
            .Must(x => x.IndexOfAny(['/', '\\']) < 0 && x.IndexOfAny(Path.GetInvalidFileNameChars()) < 0)
            .WithMessage("New name must be a file name, without a folder or invalid characters.");
    }

    // The folder of the renamed blob is taken from the url as sent, while the providers unescape it, the Azure provider
    // twice for an absolute url: an encoded separator or a '..' would point the source at another folder than the one
    // the url shows. Every decoding level is checked, until decoding no longer changes the url.
    private const int MaxDecodingLevels = 5;

    private static bool HasNoHiddenFolderSteps(string url)
    {
        var separators = url.Count(x => x == '/');
        var current = url;

        for (var level = 0; level <= MaxDecodingLevels; level++)
        {
            if (current.Count(x => x == '/') != separators
                || current.Contains('\\')
                || current.Split('/').Any(x => x == ".."))
            {
                return false;
            }

            // HttpUtility.UrlDecode, as the Azure provider uses it: it also decodes %uXXXX, which UnescapeDataString does not.
            var decoded = HttpUtility.UrlDecode(current);
            if (decoded == current)
            {
                return true;
            }

            current = decoded;
        }

        // Still changing after this many levels: no real file name is encoded that deep.
        return false;
    }
}
