using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Azure.Sdk.Tools.Cli.Models;
using Azure.Sdk.Tools.Cli.Services;
using Microsoft.Extensions.Logging.Abstractions;
using static Azure.Sdk.Tools.Cli.Helpers.PackageInfoHelper;

namespace Azure.Sdk.Tools.Cli.Helpers;

public sealed class SdkPackageMetadataHelper(HttpClient http, string token)
{
    internal const string ManagementPlane = "management-plane";
    internal const string DataPlane = "data-plane";
    internal const string UnknownPlane = "unknown";
    private sealed record ChangedPackages(HashSet<string> Packages, HashSet<string> KnownAtHead, List<string> Issues);

    private const int MaxDirectoryEntries = 1000;
    private const string GenerationLocationFile = "tsp-location.yaml";
    private readonly Dictionary<(string Repository, string Commit, string Directory), Task<string?>> _generationLocations = [];
    internal readonly record struct SdkSnapshot(string Repository, string HeadSha, SdkLanguage Language, string BaseRepository, string BaseSha, PackageInfo? LocalPackage = null);

    public async Task<PackageInfo> ReadLocalGenerationEvidenceAsync(PackageInfo package, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.GetFullPath(package.PackagePath);
        if (!Directory.Exists(path))
        {
            throw new DirectoryNotFoundException("The local SDK package directory does not exist.");
        }
        var relativePath = string.IsNullOrEmpty(package.RepoRoot) ? Path.GetFileName(path) : Path.GetRelativePath(package.RepoRoot, path).Replace('\\', '/');
        package.DirectoryPath = relativePath;
        var sdk = new SdkSnapshot("", "", package.Language, "", "", package);
        try
        {
            return await PopulateGenerationMetadataAsync(package, sdk, ct);
        }
        finally
        {
            package.GeneratedMetadataContents = null;
        }
    }

    internal async Task<(IReadOnlyList<PackageInfo> Packages, IReadOnlyList<string> Issues)> DiscoverPackagesAsync(
        string prPath, SdkSnapshot sdk, CancellationToken ct)
    {
        var changedPackages = await GetChangedPackagesAsync(prPath, sdk, ct);
        if (changedPackages is null)
        {
            return ([], ["The changed-file listing reached GitHub's 3000-file limit; package discovery is incomplete."]);
        }
        var packages = new List<PackageInfo>();
        foreach (var packagePath in changedPackages.Packages.Order(StringComparer.Ordinal))
        {
            // Deleted and renamed source packages still count if their directory survives at this head.
            bool? exists = changedPackages.KnownAtHead.Contains(packagePath) ? true : await PackageExistsAtHeadAsync(packagePath, sdk, ct);
            if (exists == false)
            {
                continue;
            }
            var package = new PackageInfo { DirectoryPath = packagePath, Language = sdk.Language, SdkType = SdkType.Unknown };
            if (exists is null)
            {
                package.MetadataIssues = [$"{packagePath}: SDK package directory could not be established at the checked head."];
            }
            packages.Add(package);
        }
        return (packages, changedPackages.Issues);
    }

    internal async Task<PackageInfo> PopulateGenerationMetadataAsync(PackageInfo package, SdkSnapshot sdk, CancellationToken ct)
    {
        package.MetadataFiles = [];
        package.ResolvedApiVersions = [];
        package.MetadataIssues = [];
        package.ResourceTypes = [];
        package.TypeSpecLocation = null;
        package.PinnedTypeSpecConfiguration = null;
        package.SpecProjectPath = null;
        package.SdkType = SdkType.Unknown;
        await PopulateTypeSpecLocationAsync(package, sdk, ct);
        if (package.TypeSpecLocation is null || package.SdkType != SdkType.Management)
        {
            return package;
        }
        package.ApiVersions = [];
        await PopulatePackageApiVersionsAsync(package, sdk, ct);
        return package;
    }

    private async Task<bool?> PackageExistsAtHeadAsync(string package, SdkSnapshot sdk, CancellationToken ct)
    {
        var encoded = string.Join('/', package.Split('/').Select(Uri.EscapeDataString));
        var listing = await ReadGitHubAsync($"repos/{sdk.Repository}/contents/{encoded}?ref={sdk.HeadSha}", ct);
        return listing switch { null => false, JsonArray => true, _ => null };
    }

    private async Task PopulateTypeSpecLocationAsync(PackageInfo package, SdkSnapshot sdk, CancellationToken ct)
    {
        var path = $"{package.DirectoryPath}/{GenerationLocationFile}";
        var text = sdk.LocalPackage is null
            ? await ReadGenerationLocationTextAsync(sdk.Repository, sdk.HeadSha, package.DirectoryPath, ct)
            : await ReadLocalFileAsync(Path.Combine(sdk.LocalPackage.PackagePath, GenerationLocationFile), ct);
        if (text is null)
        {
            package.MetadataIssues = [$"{package.DirectoryPath}: missing SDK generation metadata ({path})."];
            return;
        }
        try
        {
            var location = GeneratedSdkMetadataHelper.ParseTypeSpecLocation(text);
            var directory = location.Directory;
            var commit = location.Commit;
            var repository = NormalizeSpecRepository(location.Repository);
            // Validate provenance before a data-plane hint can make the check not applicable.
            if (!IsSpecificationProjectDirectory(directory) || !GeneratedSdkMetadataHelper.IsCommitSha(commit) || repository is null)
            {
                package.MetadataIssues = [$"{package.DirectoryPath}: missing or invalid TypeSpec directory, pinned spec commit, or spec repository."];
                return;
            }
            package.TypeSpecLocation = new TypeSpecLocation(directory, commit, repository);
            package.SpecProjectPath = directory;
            var configuration = await ReadFileAsync(repository, commit, $"{directory}/tspconfig.yaml", ct);
            package.SdkType = TypeSpecProject.ClassifySdkType(configuration ?? "", out var parsedConfiguration);
            package.PinnedTypeSpecConfiguration = parsedConfiguration;
            if (package.SdkType == SdkType.Unknown)
            {
                package.MetadataIssues = [$"{package.DirectoryPath}: API plane is missing or unresolved in the pinned project configuration."];
            }
        }
        catch (Exception exception) when (exception is YamlDotNet.Core.YamlException or FormatException)
        {
            package.MetadataIssues = [$"{package.DirectoryPath}: invalid YAML generation metadata."];
        }
    }

    private static bool IsSpecificationProjectDirectory(string directory)
    {
        var segments = directory.Split('/');
        return segments.Length > 1 && segments[0] == "specification" &&
            segments.Skip(1).All(segment => !string.IsNullOrWhiteSpace(segment) && segment is not "." and not ".." && !segment.Contains('\\'));
    }

    private async Task<List<string>> ReadMetadataPathsAsync(string package, SdkSnapshot sdk, List<string> issues, CancellationToken ct)
    {
        var location = GeneratedSdkMetadataHelper.GetMetadataFileLocation(sdk.Language);
        var directory = location.Directory.Length == 0 ? package : $"{package}/{location.Directory}";
        if (string.IsNullOrEmpty(location.Pattern))
        {
            issues.Add($"{package}: SDK metadata layout is unavailable for this language.");
            return [];
        }
        if (sdk.Language != SdkLanguage.Java)
        {
            return [$"{directory}/{location.Pattern}"];
        }
        if (sdk.LocalPackage is not null)
        {
            var localPaths = sdk.LocalPackage.GeneratedMetadataContents!.Keys.Order(StringComparer.Ordinal)
                .Select(path => $"{directory}/{Path.GetFileName(path)}").ToList();
            if (localPaths.Count == 0)
            {
                issues.Add($"{package}: missing SDK generation metadata ({directory}/{location.Pattern}).");
            }
            return localPaths;
        }
        var encoded = string.Join('/', directory.Split('/').Select(Uri.EscapeDataString));
        var listing = await ReadGitHubAsync($"repos/{sdk.Repository}/contents/{encoded}?ref={sdk.HeadSha}", ct);
        if (listing is not null && (listing is not JsonArray entries || entries.Count >= MaxDirectoryEntries))
        {
            issues.Add($"{package}: Java metadata directory listing is invalid or incomplete.");
            return [];
        }
        var paths = (listing as JsonArray ?? []).Where(entry => ReadJsonString(entry?["type"]) == "file")
            .Select(entry => ReadJsonString(entry?["name"]))
            .Where(name => name.EndsWith(location.Pattern[1..], StringComparison.Ordinal) && name.IndexOfAny(['/', '\\', '\0']) < 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(name => $"{directory}/{name}").ToList();
        if (paths.Count == 0)
        {
            issues.Add($"{package}: missing SDK generation metadata ({directory}/{location.Pattern}).");
        }
        return paths;
    }

    private async Task PopulatePackageApiVersionsAsync(PackageInfo package, SdkSnapshot sdk, CancellationToken ct)
    {
        if (sdk.LocalPackage is { GeneratedMetadataContents: null } localPackage)
        {
            await GeneratedSdkMetadataHelper.PopulateApiVersionsAsync(localPackage, NullLogger.Instance, ct);
        }
        var location = package.TypeSpecLocation!;
        var packagePath = package.DirectoryPath.ToString();
        var issues = package.MetadataIssues.ToList();
        var metadataPaths = await ReadMetadataPathsAsync(packagePath, sdk, issues, ct);
        package.MetadataFiles = [$"{packagePath}/{GenerationLocationFile}", .. metadataPaths];
        var versions = new List<PackageApiVersion>();
        var resolvedVersions = new List<PackageApiVersion>();
        string? inferredProvider = null;
        foreach (var metadataPath in metadataPaths)
        {
            JsonElement metadata;
            if (sdk.LocalPackage is null)
            {
                var text = await ReadFileAsync(sdk.Repository, sdk.HeadSha, metadataPath, ct);
                if (text is null)
                {
                    issues.Add($"{packagePath}: missing SDK generation metadata ({metadataPath}).");
                    continue;
                }
                try
                {
                    using var document = JsonDocument.Parse(text);
                    metadata = document.RootElement.Clone();
                }
                catch (JsonException)
                {
                    issues.Add($"{packagePath}: invalid JSON generation metadata.");
                    continue;
                }
            }
            else
            {
                var localPath = Path.GetFullPath(Path.Combine(sdk.LocalPackage.PackagePath, metadataPath[(packagePath.Length + 1)..]));
                if (!sdk.LocalPackage.GeneratedMetadataContents!.TryGetValue(localPath, out var parsedMetadata))
                {
                    issues.Add($"{packagePath}: missing SDK generation metadata ({metadataPath}).");
                    continue;
                }
                if (!parsedMetadata.HasValue)
                {
                    throw new IOException("SDK generation metadata could not be read.");
                }
                metadata = parsedMetadata.Value;
            }
            var metadataVersions = ReadPackageApiVersions(packagePath, metadata, location, issues);
            foreach (var entry in metadataVersions)
            {
                var provider = entry.Key;
                if (provider.Length == 0)
                {
                    // Scalar apiVersion has no provider key; use the pinned TypeSpec namespace.
                    inferredProvider ??= GeneratedSdkMetadataHelper.ProviderNamespace(await ReadFileAsync(location.Repository, location.Commit, $"{location.Directory}/main.tsp", ct) ?? "");
                    provider = inferredProvider;
                }
                if (!Regex.IsMatch(provider, @"\A[\w-]+(?:\.[\w-]+)+\z") ||
                    !Regex.IsMatch(entry.Value, @"\A\d{4}-\d{2}-\d{2}(?:-[a-z0-9-]+)?\z", RegexOptions.IgnoreCase))
                {
                    issues.Add($"{packagePath}: invalid namespace/API-version entry.");
                    continue;
                }
                versions.Add(new PackageApiVersion(entry.Value, entry.Key.Length == 0 ? null : provider));
                resolvedVersions.Add(new PackageApiVersion(entry.Value, provider));
            }
        }
        if (resolvedVersions.GroupBy(version => version.Namespace, StringComparer.OrdinalIgnoreCase)
            .Any(group => group.Select(version => version.Version).Distinct(StringComparer.Ordinal).Count() > 1))
        {
            issues.Add($"{packagePath}: conflicting API versions across SDK metadata files; no latest-version selection.");
            versions.Clear();
            resolvedVersions.Clear();
        }
        package.ApiVersions = [.. DeduplicateApiVersionsByProvider(versions)
            .OrderBy(version => version.Namespace, StringComparer.Ordinal).ThenBy(version => version.Version, StringComparer.Ordinal)];
        package.ResolvedApiVersions = DeduplicateApiVersionsByProvider(resolvedVersions);
        package.MetadataIssues = [.. issues];
    }

    private static Dictionary<string, string> ReadPackageApiVersions(string package, JsonElement metadata, TypeSpecLocation location, List<string> issues)
    {
        try
        {
            if (metadata.ValueKind != JsonValueKind.Object)
            {
                issues.Add($"{package}: invalid SDK API-version metadata.");
                return [];
            }
            if (metadata.TryGetProperty("commit", out var commit) && commit.ValueKind != JsonValueKind.Null && PackageInfoHelper.ReadJsonString(commit) != location.Commit ||
                metadata.TryGetProperty("typespec_src", out var project) && project.ValueKind != JsonValueKind.Null && PackageInfoHelper.ReadJsonString(project) != location.Directory ||
                metadata.TryGetProperty("repository_url", out var repository) && repository.ValueKind != JsonValueKind.Null && NormalizeSpecRepository(PackageInfoHelper.ReadJsonString(repository)) != location.Repository)
            {
                issues.Add($"{package}: SDK metadata conflicts with {GenerationLocationFile}.");
                return [];
            }
            var versions = PackageInfoHelper.ReadApiVersionsByProvider(metadata);
            if (versions.Count == 0)
            {
                issues.Add($"{package}: missing or invalid API-version metadata (apiVersions/apiVersion).");
            }
            return versions;
        }
        catch (InvalidOperationException)
        {
            issues.Add($"{package}: conflicting API versions; no latest-version selection.");
        }
        catch (Exception exception) when (exception is JsonException or FormatException)
        {
            issues.Add($"{package}: invalid JSON generation metadata.");
        }
        return [];
    }

    private async Task<ChangedPackages?> GetChangedPackagesAsync(
        string prPath, SdkSnapshot sdk, CancellationToken ct)
    {
        const int pageSize = 100;
        const int maxPages = 30;
        var changedFiles = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var page = 1; page <= maxPages; page++)
        {
            var files = await ReadGitHubAsync($"{prPath}/files?per_page={pageSize}&page={page}", ct) as JsonArray
                ?? throw new InvalidOperationException("Changed SDK files are unavailable.");
            foreach (var file in files)
            {
                var filename = ReadJsonString(file?["filename"]);
                var status = ReadJsonString(file?["status"]);
                changedFiles[filename] = status != "removed" || changedFiles.GetValueOrDefault(filename);
                if (status == "renamed")
                {
                    changedFiles.TryAdd(ReadJsonString(file?["previous_filename"]), false);
                }
            }
            if (files.Count < pageSize)
            {
                return await FindChangedPackagesAsync(changedFiles, sdk, ct);
            }
        }
        return null;
    }

    private async Task<ChangedPackages> FindChangedPackagesAsync(Dictionary<string, bool> changedFiles, SdkSnapshot sdk, CancellationToken ct)
    {
        var packages = new HashSet<string>(StringComparer.Ordinal);
        var knownAtHead = new HashSet<string>(StringComparer.Ordinal);
        var issues = new List<string>();
        var serviceDirectoryDepth = GetServiceDirectoryDepth(sdk.Language);
        var files = changedFiles.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(file => (File: file, Directories: GetPackageDirectories(file.Key, sdk.Language)))
            .Where(entry => entry.Directories.Length > 0)
            .ToArray();
        var hasPinnedBase = GeneratedSdkMetadataHelper.IsCommitSha(sdk.BaseSha) && !string.IsNullOrEmpty(sdk.BaseRepository);
        var services = files.GroupBy(entry => string.Join('/', entry.File.Key.Split('/').Take(serviceDirectoryDepth)), StringComparer.Ordinal);
        foreach (var service in services)
        {
            await RecordMissingGenerationLocationsAsync(sdk.Repository, sdk.HeadSha, service.Key,
                service.SelectMany(entry => entry.Directories), ct);
            if (hasPinnedBase && service.Any(entry => !entry.File.Value))
            {
                await RecordMissingGenerationLocationsAsync(sdk.BaseRepository, sdk.BaseSha, service.Key,
                    service.Where(entry => !entry.File.Value).SelectMany(entry => entry.Directories), ct);
            }
        }
        foreach (var (file, directories) in files)
        {
            var package = await FindPackageRootAsync(directories, sdk.Repository, sdk.HeadSha, ct);
            if (!file.Value && hasPinnedBase)
            {
                var previousPackage = await FindPackageRootAsync(directories, sdk.BaseRepository, sdk.BaseSha, ct);
                if (previousPackage is not null && (package is null || previousPackage.StartsWith($"{package}/", StringComparison.Ordinal)))
                {
                    package = previousPackage;
                }
            }
            if (package is null)
            {
                issues.Add($"{file.Key}: package root cannot be established from {GenerationLocationFile} at the checked SDK head or pinned PR base.");
                continue;
            }
            packages.Add(package);
            if (file.Value)
            {
                knownAtHead.Add(package);
            }
        }
        return new(packages, knownAtHead, issues);
    }

    private async Task RecordMissingGenerationLocationsAsync(
        string repository, string commit, string serviceDirectory, IEnumerable<string> candidateDirectories, CancellationToken ct)
    {
        var separator = serviceDirectory.LastIndexOf('/');
        var parent = serviceDirectory[..separator];
        var name = serviceDirectory[(separator + 1)..];
        var listing = await ReadGitHubAsync($"repos/{repository}/contents/{parent}?ref={commit}", ct) as JsonArray;
        var treeSha = ReadJsonString(listing?.FirstOrDefault(entry =>
            ReadJsonString(entry?["name"]) == name && ReadJsonString(entry?["type"]) == "dir")?["sha"]);
        if (string.IsNullOrEmpty(treeSha))
        {
            return;
        }
        var tree = await ReadGitHubAsync($"repos/{repository}/git/trees/{Uri.EscapeDataString(treeSha)}?recursive=1", ct);
        if (tree?["truncated"]?.GetValue<bool>() != false || tree["tree"] is not JsonArray entries)
        {
            return;
        }
        var generationLocationFiles = entries.Where(entry => ReadJsonString(entry?["type"]) == "blob")
            .Select(entry => ReadJsonString(entry?["path"]))
            .Where(path => path == GenerationLocationFile || path.EndsWith($"/{GenerationLocationFile}", StringComparison.Ordinal))
            .Select(path => $"{serviceDirectory}/{path}").ToHashSet(StringComparer.Ordinal);
        foreach (var directory in candidateDirectories.Distinct(StringComparer.Ordinal))
        {
            if ((directory == serviceDirectory || directory.StartsWith($"{serviceDirectory}/", StringComparison.Ordinal)) &&
                !generationLocationFiles.Contains($"{directory}/{GenerationLocationFile}"))
            {
                _generationLocations.TryAdd((repository, commit, directory), Task.FromResult<string?>(null));
            }
        }
    }

    private async Task<string?> FindPackageRootAsync(IEnumerable<string> directories, string repository, string commit, CancellationToken ct)
    {
        foreach (var directory in directories)
        {
            if (await ReadGenerationLocationTextAsync(repository, commit, directory, ct) is not null)
            {
                return directory;
            }
        }
        return null;
    }

    private Task<string?> ReadGenerationLocationTextAsync(string repository, string commit, string directory, CancellationToken ct)
    {
        var key = (repository, commit, directory);
        if (!_generationLocations.TryGetValue(key, out var reading))
        {
            reading = ReadFileAsync(repository, commit, $"{directory}/{GenerationLocationFile}", ct);
            _generationLocations.Add(key, reading);
        }
        return reading;
    }

    private static string[] GetPackageDirectories(string changedFile, SdkLanguage language)
    {
        var segments = changedFile.Split('/');
        var serviceDirectoryDepth = GetServiceDirectoryDepth(language);
        if (segments.Length <= serviceDirectoryDepth + 1 || segments[0] != "sdk" || segments[1] == "test" ||
            segments.Any(segment => segment is "" or "." or ".." || segment.Contains('\\')) ||
            language == SdkLanguage.Go && segments[1] != "resourcemanager")
        {
            return [];
        }
        return Enumerable.Range(2, segments.Length - 2).Reverse()
            .Select(length => string.Join('/', segments.Take(length))).ToArray();
    }

    private static int GetServiceDirectoryDepth(SdkLanguage language) => language == SdkLanguage.Go ? 3 : 2;

    private static string? NormalizeSpecRepository(string value)
    {
        var repository = value.TrimEnd('/').Replace("https://github.com/", "", StringComparison.OrdinalIgnoreCase);
        if (repository.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            repository = repository[..^4];
        }
        return repository.Equals("Azure/azure-rest-api-specs", StringComparison.OrdinalIgnoreCase) ? "Azure/azure-rest-api-specs" :
            repository.Equals("Azure/azure-rest-api-specs-pr", StringComparison.OrdinalIgnoreCase) ? "Azure/azure-rest-api-specs-pr" : null;
    }

    private Task<JsonNode?> ReadGitHubAsync(string path, CancellationToken ct) =>
        GitHubService.ReadJsonEvidenceAsync(http, path, token, ct);

    private Task<string?> ReadFileAsync(string repository, string commit, string path, CancellationToken ct) =>
        GitHubService.ReadFileEvidenceAsync(http, repository, commit, path, token, ct);

    private static async Task<string?> ReadLocalFileAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!File.Exists(path))
        {
            return null;
        }
        return await File.ReadAllTextAsync(path, ct);
    }

}
