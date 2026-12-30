// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System.Text.RegularExpressions;

namespace Azure.Sdk.Tools.Cli.Helpers;

/// <summary>
/// Classifies SDK package versions as preview (prerelease) or stable.
/// </summary>
public static partial class PackageVersionHelper
{
    // PEP 440 release, prerelease, post-release, and development segments.
    // Local metadata is removed before matching and does not change release kind.
    [GeneratedRegex(@"\Av?(?:[0-9]+!)?[0-9]+(?:\.[0-9]+)*" +
        @"(?<prerelease>[-_.]?(?:alpha|beta|preview|pre|rc|a|b|c)[-_.]?[0-9]*)?" +
        @"(?:-[0-9]+|[-_.]?(?:post|rev|r)[-_.]?[0-9]*)?" +
        @"(?<development>[-_.]?dev[-_.]?[0-9]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PythonPackageVersionRegex();

    /// <summary>
    /// Returns true if <paramref name="version"/> is a preview version. Python versions follow PEP 440;
    /// other languages follow SemVer, where a prerelease has a hyphen before any build metadata.
    /// Stable post-releases and build metadata are not previews.
    /// </summary>
    public static bool IsPreviewVersion(string? version, string language)
    {
        var publicVersion = version?.Split('+', 2)[0] ?? string.Empty;
        if (language.Equals("Python", StringComparison.OrdinalIgnoreCase))
        {
            var pythonVersion = PythonPackageVersionRegex().Match(publicVersion);
            if (pythonVersion.Success)
            {
                return pythonVersion.Groups["prerelease"].Success || pythonVersion.Groups["development"].Success;
            }
        }

        return publicVersion.Contains('-');
    }
}
