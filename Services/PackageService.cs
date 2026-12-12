using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AMD.BootCamp.WinUI.Models;

namespace AMD.BootCamp.WinUI.Services;

public sealed class PackageService
{
    /// <summary>Written into every folder this app prepares; marks the folder as safe to replace.</summary>
    public const string ManifestFileName = "BootCampStudio.manifest.json";
    private const string InProgressMarker = ".bootcampstudio-preparing";

    private readonly AppLogger _log;
    private readonly PowerShellBridge _bridge;

    public PackageService(AppLogger log, PowerShellBridge bridge)
    {
        _log = log;
        _bridge = bridge;
    }

    public async Task<PackageAuditResult> AuditAsync(
        DriverProfile profile,
        string selectedPath,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, string>? supplementalSourcePaths = null)
    {
        var root = ResolvePackageRoot(profile, selectedPath);
        var results = new List<(string Path, string Sha256)>();
        for (var index = 0; index < profile.Files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rule = profile.Files[index];
            var file = ProfileCatalog.SafeCombine(root, rule.Path);
            if (!File.Exists(file)) throw new FileNotFoundException($"Required package file is missing: {rule.Path}", file);
            var hash = await ComputeSha256Async(file, cancellationToken);
            if (!hash.Equals(rule.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"SHA-256 mismatch for {rule.Path}. Expected {rule.Sha256}, actual {hash}.");
            results.Add((rule.Path, hash));
            progress?.Report((index + 1d) / profile.Files.Count);
            _log.Info($"Verified {rule.Path}: {hash}");
        }
        var additionalSources = await AuditAdditionalSourcesAsync(profile, supplementalSourcePaths, cancellationToken);
        return new PackageAuditResult(profile, root, results, true, additionalSources);
    }

    private async Task<IReadOnlyDictionary<string, PackageSourceAuditResult>> AuditAdditionalSourcesAsync(
        DriverProfile profile,
        IReadOnlyDictionary<string, string>? sourcePaths,
        CancellationToken cancellationToken)
    {
        if (profile.AdditionalSources.Count == 0) return new Dictionary<string, PackageSourceAuditResult>();
        if (sourcePaths is null) throw new InvalidOperationException("The selected installation recipe requires an additional official AMD package.");

        var results = new Dictionary<string, PackageSourceAuditResult>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in profile.AdditionalSources)
        {
            if (!sourcePaths.TryGetValue(source.Id, out var selectedPath) || string.IsNullOrWhiteSpace(selectedPath))
                throw new InvalidOperationException($"Select the official package folder for {source.DisplayName}.");
            var root = ResolvePackageRoot(source, selectedPath);
            var files = new List<(string Path, string Sha256)>();
            foreach (var rule in source.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = ProfileCatalog.SafeCombine(root, rule.Path);
                if (!File.Exists(file)) throw new FileNotFoundException($"Required source package file is missing: {rule.Path}", file);
                var hash = await ComputeSha256Async(file, cancellationToken);
                if (!hash.Equals(rule.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"SHA-256 mismatch for {source.DisplayName}/{rule.Path}. Expected {rule.Sha256}, actual {hash}.");
                files.Add((rule.Path, hash));
                _log.Info($"Verified {source.DisplayName}/{rule.Path}: {hash}");
            }
            results.Add(source.Id, new PackageSourceAuditResult(source, root, files));
        }
        return results;
    }

    /// <summary>
    /// Finds folders below the search roots that contain the profile's INF. This walks the disk;
    /// call it from a background thread.
    /// </summary>
    public IReadOnlyList<string> DiscoverPackageRoots(DriverProfile profile, IEnumerable<string> searchRoots)
    {
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var searchRoot in searchRoots.Where(x => !string.IsNullOrWhiteSpace(x)))
        {
            var root = Path.GetFullPath(searchRoot);
            if (!Directory.Exists(root)) continue;

            foreach (var candidate in profile.PackageRootCandidates)
            {
                var direct = Path.GetFullPath(Path.Combine(root, candidate.Replace('/', Path.DirectorySeparatorChar)));
                if (File.Exists(Path.Combine(direct, profile.InfName)) && !IsPreparedOutput(direct)) matches.Add(direct);
            }

            try
            {
                // Inaccessible folders are skipped one by one instead of ending the whole search,
                // and folders this app prepared are not offered as an original package.
                var options = new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    IgnoreInaccessible = true,
                    MaxRecursionDepth = 12,
                    AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint
                };
                foreach (var inf in Directory.EnumerateFiles(root, profile.InfName, options))
                {
                    var folder = Path.GetDirectoryName(inf)!;
                    if (!IsPreparedOutput(folder)) matches.Add(folder);
                }
            }
            catch (UnauthorizedAccessException ex)
            {
                _log.Warning($"Some folders could not be searched below {root}: {ex.Message}");
            }
            catch (IOException ex)
            {
                _log.Warning($"Package search below {root} was incomplete: {ex.Message}");
            }
        }
        return matches.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsPreparedOutput(string folder) =>
        File.Exists(Path.Combine(folder, ManifestFileName)) || File.Exists(Path.Combine(folder, InProgressMarker));

    /// <param name="stage">Receives "copy", "patch" and "sign" as each phase starts.</param>
    public async Task<PrepareResult> PrepareAsync(
        PackageAuditResult audit,
        string requestedDestination,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? stage = null)
        => await PrepareCoreAsync(audit, requestedDestination, progress, signPackage: true, cancellationToken, stage);

    public async Task<PrepareResult> PrepareUnsignedForValidationAsync(
        PackageAuditResult audit,
        string requestedDestination,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
        => await PrepareCoreAsync(audit, requestedDestination, progress, signPackage: false, cancellationToken);

    private async Task<PrepareResult> PrepareCoreAsync(
        PackageAuditResult audit,
        string requestedDestination,
        IProgress<double>? progress,
        bool signPackage,
        CancellationToken cancellationToken,
        IProgress<string>? stage = null)
    {
        if (!audit.IsValid) throw new InvalidOperationException("The source package has not passed verification.");
        if (string.IsNullOrWhiteSpace(requestedDestination)) throw new ArgumentException("Choose an output folder.");
        var destination = ResolveDestination(requestedDestination, audit.PackageRoot);
        try
        {
            return await PrepareIntoAsync(audit, destination, progress, signPackage, cancellationToken, stage);
        }
        catch
        {
            // A half-copied or unsigned folder is of no use and is close to 2 GB: do not leave it behind.
            TryDeleteDirectory(destination);
            throw;
        }
    }

    private async Task<PrepareResult> PrepareIntoAsync(
        PackageAuditResult audit,
        string destination,
        IProgress<double>? progress,
        bool signPackage,
        CancellationToken cancellationToken,
        IProgress<string>? stage)
    {
        stage?.Report("copy");
        _log.Info($"Copying package to {destination}");
        Directory.CreateDirectory(destination);
        var marker = Path.Combine(destination, InProgressMarker);
        await File.WriteAllTextAsync(marker, DateTimeOffset.Now.ToString("O"), cancellationToken);
        await CopyDirectoryAsync(audit.PackageRoot, destination, progress, cancellationToken);

        foreach (var copy in audit.Profile.SourceFileCopies)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (audit.AdditionalSources is null || !audit.AdditionalSources.TryGetValue(copy.SourceId, out var sourceAudit))
                throw new InvalidOperationException($"The audited package source '{copy.SourceId}' is required for this recipe.");
            var source = ProfileCatalog.SafeCombine(sourceAudit.PackageRoot, copy.SourcePath);
            var sourceHash = await ComputeSha256Async(source, cancellationToken);
            if (!sourceHash.Equals(copy.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Copied source hash changed: {copy.SourceId}/{copy.SourcePath}");
            var target = ProfileCatalog.SafeCombine(destination, copy.DestinationPath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, true);
            _log.Info($"Copied original file from {copy.SourceId}/{copy.SourcePath} to {copy.DestinationPath}");
        }

        stage?.Report("patch");
        await Task.Run(() =>
        {
            for (var i = 0; i < audit.Profile.Patches.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ApplyPatch(destination, audit.Profile.Patches[i]);
                progress?.Report(0.72 + (i + 1d) / audit.Profile.Patches.Count * 0.12);
            }
        }, cancellationToken);

        foreach (var rule in audit.Profile.Files.Where(x => !string.IsNullOrWhiteSpace(x.PatchedSha256)))
        {
            var path = ProfileCatalog.SafeCombine(destination, rule.Path);
            var hash = await ComputeSha256Async(path, cancellationToken);
            if (!hash.Equals(rule.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Patched SHA-256 mismatch for {rule.Path}. Expected {rule.PatchedSha256}, actual {hash}.");
        }

        await ValidateRuntimeFileAssertionsAsync(audit.Profile, destination, cancellationToken);

        var manifestPath = Path.Combine(destination, ManifestFileName);
        var manifest = new
        {
            ToolVersion = "1.1.1",
            ProfileId = audit.Profile.Id,
            audit.Profile.MarketingVersion,
            audit.Profile.PackageVersion,
            audit.Profile.DriverVersion,
            HardwareIds = audit.Profile.SupportedHardwareIds,
            PreparedAt = DateTimeOffset.Now,
            SourceHashes = audit.Files.ToDictionary(x => x.Path, x => x.Sha256),
            AdditionalSourceHashes = audit.AdditionalSources?.ToDictionary(
                x => x.Key, x => x.Value.Files.ToDictionary(y => y.Path, y => y.Sha256)),
            audit.Profile.InstallationMode,
            SourceFileCopies = audit.Profile.SourceFileCopies
        };
        await File.WriteAllTextAsync(manifestPath,
            JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), cancellationToken);

        // The marker must be gone before the catalog is built: the catalog lists every file.
        File.Delete(marker);

        var thumbprint = string.Empty;
        if (signPackage)
        {
            stage?.Report("sign");
            progress?.Report(0.86);
            var signArgs = new List<string>
            {
                "-PackageRoot", destination,
                "-KernelDriverPath", audit.Profile.KernelDriverPath,
                "-CatalogFile", audit.Profile.CatalogFile,
                "-CertificateSubject", audit.Profile.CertificateSubject
            };
            if (!audit.Profile.KernelDriverModified)
                signArgs.Add("-SkipKernelSigning");
            var sign = await _bridge.RunScriptAsync("Sign-Package.ps1", signArgs, cancellationToken);
            PowerShellBridge.EnsureSuccess(sign, "Driver package signing");
            thumbprint = sign.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .LastOrDefault(x => x.StartsWith("THUMBPRINT=", StringComparison.OrdinalIgnoreCase))?
                .Split('=', 2)[1] ?? string.Empty;
        }
        progress?.Report(1);
        return new PrepareResult(destination, manifestPath, thumbprint);
    }

    public async Task ValidatePreparedAsync(DriverProfile profile, string root, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            throw new DirectoryNotFoundException($"Prepared package folder not found: {root}");

        // When KernelDriverModified is true, Authenticode signing intentionally changes the kernel
        // binary after patching, so its hash is excluded here and the PowerShell bridge verifies
        // the resulting signature instead. When KernelDriverModified is false, the kernel has no
        // patchedSha256 in the profile and is naturally excluded by the Where filter.
        foreach (var rule in profile.Files.Where(x =>
                     !string.IsNullOrWhiteSpace(x.PatchedSha256) &&
                     !(profile.KernelDriverModified && x.Path.Equals(profile.KernelDriverPath, StringComparison.OrdinalIgnoreCase))))
        {
            var hash = await ComputeSha256Async(ProfileCatalog.SafeCombine(root, rule.Path), cancellationToken);
            if (!hash.Equals(rule.PatchedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Prepared file validation failed: {rule.Path}");
        }
        await ValidateRuntimeFileAssertionsAsync(profile, root, cancellationToken);
        await ValidatePreparedCatalogAsync(profile, root, cancellationToken);
    }

    private async Task ValidatePreparedCatalogAsync(DriverProfile profile, string root, CancellationToken cancellationToken)
    {
        var validate = await _bridge.RunScriptAsync("Assert-PackageCatalog.ps1",
        [
            "-PackageRoot", root,
            "-CatalogFile", profile.CatalogFile,
            "-InstallationMode", profile.InstallationMode,
            "-CertificateSubject", profile.CertificateSubject
        ], cancellationToken);
        PowerShellBridge.EnsureSuccess(validate, "Prepared package catalog policy validation");

        var validateArgs = new List<string>
        {
            "-ValidateOnly",
            "-PackageRoot", root,
            "-KernelDriverPath", profile.KernelDriverPath,
            "-CatalogFile", profile.CatalogFile,
            "-CertificateSubject", profile.CertificateSubject
        };
        if (!profile.KernelDriverModified)
            validateArgs.Add("-SkipKernelSigning");
        var signValidate = await _bridge.RunScriptAsync("Sign-Package.ps1", validateArgs, cancellationToken);
        PowerShellBridge.EnsureSuccess(signValidate, "Prepared package signature validation");
    }

    private static string ResolvePackageRoot(DriverProfile profile, string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath)) throw new ArgumentException("Select an AMD package folder.");
        var basePath = File.Exists(selectedPath) ? Path.GetDirectoryName(selectedPath)! : selectedPath;
        if (!Directory.Exists(basePath)) throw new DirectoryNotFoundException(basePath);
        foreach (var candidate in profile.PackageRootCandidates)
        {
            var root = Path.GetFullPath(Path.Combine(basePath, candidate.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(Path.Combine(root, profile.InfName))) return root;
        }
        throw new DirectoryNotFoundException($"No package root matching profile {profile.Id} was found below {basePath}.");
    }

    private static string ResolvePackageRoot(PackageSourceDefinition source, string selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath)) throw new ArgumentException($"Select an AMD package folder for {source.DisplayName}.");
        var basePath = File.Exists(selectedPath) ? Path.GetDirectoryName(selectedPath)! : selectedPath;
        if (!Directory.Exists(basePath)) throw new DirectoryNotFoundException(basePath);
        foreach (var candidate in source.PackageRootCandidates)
        {
            var root = Path.GetFullPath(Path.Combine(basePath, candidate.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(Path.Combine(root, source.InfName))) return root;
        }
        throw new DirectoryNotFoundException($"No package root matching source {source.DisplayName} was found below {basePath}.");
    }

    private static async Task ValidateRuntimeFileAssertionsAsync(
        DriverProfile profile,
        string root,
        CancellationToken cancellationToken)
    {
        foreach (var assertion in profile.RuntimeFileAssertions)
        {
            var path = ProfileCatalog.SafeCombine(root, assertion.Path);
            if (!File.Exists(path)) throw new FileNotFoundException($"Expected runtime file is missing: {assertion.Path}", path);
            var hash = await ComputeSha256Async(path, cancellationToken);
            if (!hash.Equals(assertion.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Runtime file assertion failed: {assertion.Path}. Expected {assertion.Sha256}, actual {hash}.");
        }
    }

    private void ApplyPatch(string root, PatchOperation operation)
    {
        var path = ProfileCatalog.SafeCombine(root, operation.File);
        switch (operation.Type.ToLowerInvariant())
        {
            case "textreplace":
                ApplyTextReplace(path, operation);
                break;
            case "binaryreplace":
                ApplyBinaryReplace(path, operation);
                break;
            case "binaryinsert":
                ApplyBinaryInsert(path, operation);
                break;
            default:
                throw new InvalidDataException($"Unknown patch type: {operation.Type}");
        }
        _log.Info($"Applied {operation.Type} to {operation.File}");
    }

    private static void ApplyTextReplace(string path, PatchOperation operation)
    {
        var search = operation.Search ?? throw new InvalidDataException("TextReplace search text is missing.");
        var replacement = operation.Replacement ?? throw new InvalidDataException("TextReplace replacement text is missing.");
        var text = File.ReadAllText(path, Encoding.ASCII);
        var count = CountOccurrences(text, search);
        if (count != operation.ExpectedOccurrences)
            throw new InvalidDataException($"Expected {operation.ExpectedOccurrences} occurrences in {operation.File}, found {count}.");
        File.WriteAllText(path, text.Replace(search, replacement, StringComparison.Ordinal), Encoding.ASCII);
    }

    private static void ApplyBinaryReplace(string path, PatchOperation operation)
    {
        var expected = Convert.FromHexString(operation.ExpectedHex ?? throw new InvalidDataException("ExpectedHex is missing."));
        var replacement = Convert.FromHexString(operation.ReplacementHex ?? throw new InvalidDataException("ReplacementHex is missing."));
        if (expected.Length != replacement.Length) throw new InvalidDataException("BinaryReplace lengths differ.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = operation.Offset;
        var actual = new byte[expected.Length];
        stream.ReadExactly(actual);
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException($"Binary precondition failed at 0x{operation.Offset:X} in {operation.File}.");
        stream.Position = operation.Offset;
        stream.Write(replacement);
    }

    private static void ApplyBinaryInsert(string path, PatchOperation operation)
    {
        var insert = Convert.FromHexString(operation.DataHex ?? throw new InvalidDataException("DataHex is missing."));
        var original = File.ReadAllBytes(path);
        if (operation.Offset < 0 || operation.Offset > original.LongLength) throw new InvalidDataException("BinaryInsert offset is outside the file.");
        var result = new byte[original.Length + insert.Length];
        Buffer.BlockCopy(original, 0, result, 0, checked((int)operation.Offset));
        Buffer.BlockCopy(insert, 0, result, checked((int)operation.Offset), insert.Length);
        Buffer.BlockCopy(original, checked((int)operation.Offset), result,
            checked((int)operation.Offset) + insert.Length, original.Length - checked((int)operation.Offset));
        foreach (var update in operation.Int32Updates)
        {
            var actual = BitConverter.ToInt32(result, checked((int)update.Offset));
            if (actual != update.ExpectedValue)
                throw new InvalidDataException($"Int32 precondition failed at 0x{update.Offset:X} in {operation.File}.");
            BitConverter.GetBytes(update.Value).CopyTo(result, checked((int)update.Offset));
        }
        File.WriteAllBytes(path, result);
    }

    private static int CountOccurrences(string text, string value)
    {
        var count = 0;
        for (var index = 0; (index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0; index += value.Length) count++;
        return count;
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash);
    }

    /// <summary>
    /// A folder this app prepared earlier (it carries the manifest) is replaced, so repeated runs
    /// do not pile up multi-gigabyte copies. Any other non-empty folder is left alone and a
    /// timestamped sibling is used instead.
    /// </summary>
    private string ResolveDestination(string requested, string sourceRoot)
    {
        var full = Path.GetFullPath(requested).TrimEnd(Path.DirectorySeparatorChar);
        var source = Path.GetFullPath(sourceRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (source.Equals(full, StringComparison.OrdinalIgnoreCase) ||
            source.StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            full.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The output folder must be outside the original AMD package folder.");
        }

        if (!Directory.Exists(full) || !Directory.EnumerateFileSystemEntries(full).Any()) return full;
        if (!IsPreparedOutput(full)) return $"{full}-{DateTime.Now:yyyyMMdd-HHmmss}";

        _log.Info($"Replacing the previously prepared package at {full}");
        DeleteDirectory(full);
        return full;
    }

    private static void DeleteDirectory(string path)
    {
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            var attributes = File.GetAttributes(file);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        }
        Directory.Delete(path, recursive: true);
    }

    private void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) DeleteDirectory(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.Warning($"The incomplete output folder could not be removed ({path}): {ex.Message}");
        }
    }

    private static async Task CopyDirectoryAsync(
        string source,
        string destination,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var files = Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).ToList();
        Directory.CreateDirectory(destination);
        for (var index = 0; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(source, files[index]);
            var target = Path.Combine(destination, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using var input = new FileStream(files[index], FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
            await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
            await input.CopyToAsync(output, 1024 * 1024, cancellationToken);
            progress?.Report((index + 1d) / Math.Max(1, files.Count) * 0.70);
        }
    }
}
