using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using VirtoCommerce.Platform.Core;
using VirtoCommerce.Platform.Core.Settings;

namespace VirtoCommerce.AssetsModule.Core.Services;

public class FileExtensionService : IFileExtensionService
{
    private readonly StringComparer _ignoreCase = StringComparer.OrdinalIgnoreCase;
    private readonly string _whiteListSettingName = PlatformConstants.Settings.Security.FileExtensionsWhiteList.Name;
    private readonly string _blackListSettingName = PlatformConstants.Settings.Security.FileExtensionsBlackList.Name;

    private readonly ISettingsManager _settingsManager;
    private readonly PlatformOptions _platformOptions;

    public FileExtensionService(IOptions<PlatformOptions> platformOptions, ISettingsManager settingsManager)
    {
        _platformOptions = platformOptions.Value;
        _settingsManager = settingsManager;
    }

    public virtual async Task<bool> IsExtensionAllowedAsync(string path)
    {
        // Both the extension as given and the one a file system would store must pass: a blob store keeps the
        // name as given, a file system may not.
        var extensions = new[] { Path.GetExtension(path), Path.GetExtension(GetStoredFileName(path)) };
        var whiteList = await GetWhiteListAsync();

        if (whiteList.Count != 0)
        {
            return extensions.All(x => whiteList.Contains(x, _ignoreCase));
        }

        var blackList = await GetBlackListAsync();
        return blackList.Count == 0 || !extensions.Any(x => blackList.Contains(x, _ignoreCase));
    }


    /// <summary>
    /// The file name as the file system stores it, so that the extension checked is the one the file gets.
    /// </summary>
    /// <remarks>
    /// Windows drops trailing dots and spaces from a file name, and on NTFS "name.ext:stream" writes a stream of
    /// "name.ext". The extension of this name is checked in addition to the extension of the name as given.
    /// </remarks>
    protected virtual string GetStoredFileName(string path)
    {
        var fileName = Path.GetFileName(path);
        if (string.IsNullOrEmpty(fileName))
        {
            return fileName;
        }

        var streamSeparator = fileName.IndexOf(':');
        if (streamSeparator >= 0 && OperatingSystem.IsWindows())
        {
            fileName = fileName[..streamSeparator];
        }

        return fileName.TrimEnd().TrimEnd('.', ' ').TrimEnd();
    }

    public Task<IList<string>> GetWhiteListAsync()
    {
        return CombineSettingValuesAsync(_whiteListSettingName, _platformOptions.FileExtensionsWhiteList);
    }

    public Task<IList<string>> GetBlackListAsync()
    {
        return CombineSettingValuesAsync(_blackListSettingName, _platformOptions.FileExtensionsBlackList);
    }

    protected async Task<IList<string>> CombineSettingValuesAsync(string settingName, IList<string> otherValues)
    {
        var setting = await _settingsManager.GetObjectSettingAsync(settingName);

        var blackList = setting.AllowedValues.OfType<string>()
            .Union(otherValues, _ignoreCase)
            .OrderBy(x => x)
            .ToList()
            .AsReadOnly();

        return blackList;
    }
}
