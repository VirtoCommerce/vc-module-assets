using System;
using System.IO;
using System.Linq;
using FluentValidation;
using VirtoCommerce.AssetsModule.Core.Assets;

namespace VirtoCommerce.AssetsModule.Web.Validators;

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

    // The folder of the renamed blob is taken from the url as sent, while the providers unescape it: an encoded
    // separator or a '..' would point the source at another folder than the one the url shows.
    private static bool HasNoHiddenFolderSteps(string url)
    {
        var unescaped = Uri.UnescapeDataString(url);

        return unescaped.Count(x => x == '/') == url.Count(x => x == '/')
               && !unescaped.Contains('\\')
               && !unescaped.Split('/').Any(x => x == "..");
    }
}
