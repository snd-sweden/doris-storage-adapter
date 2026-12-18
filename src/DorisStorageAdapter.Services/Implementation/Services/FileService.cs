using DorisStorageAdapter.BagIt;
using DorisStorageAdapter.BagIt.Fetch;
using DorisStorageAdapter.BagIt.Info;
using DorisStorageAdapter.BagIt.Manifest;
using DorisStorageAdapter.Services.Contract;
using DorisStorageAdapter.Services.Contract.Exceptions;
using DorisStorageAdapter.Services.Contract.Models;
using DorisStorageAdapter.Services.Implementation.Configuration;
using DorisStorageAdapter.Services.Implementation.IO;
using DorisStorageAdapter.Services.Implementation.Locking;
using DorisStorageAdapter.Services.Implementation.Services.Audit;
using DorisStorageAdapter.Services.Implementation.Services.Bags;
using DorisStorageAdapter.Services.Implementation.Services.Locking;
using DorisStorageAdapter.Services.Implementation.Services.Validation;
using DorisStorageAdapter.Services.Implementation.Storage;
using Microsoft.Extensions.Options;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DorisStorageAdapter.Services.Implementation.Services;

internal sealed class FileService(
    ILockProvider lockProvider,
    DatasetVersionValidator datasetVersionValidator,
    DatasetVersionLocks datasetVersionLocks,
    BagContextFactory bagContextFactory,
    IOptions<SystemConfiguration> systemConfiguration,
    AuditedOperationRunner audit) : IFileService
{
    private readonly ILockProvider _lockProvider = lockProvider;
    private readonly DatasetVersionLocks _datasetVersionLocks = datasetVersionLocks;
    private readonly DatasetVersionValidator _datasetVersionValidator = datasetVersionValidator;
    private readonly BagContextFactory _bagContextFactory = bagContextFactory;
    private readonly SystemConfiguration _systemConfiguration = systemConfiguration.Value;
    private readonly AuditedOperationRunner _audit = audit;

    public const string UploadMarkerFilePrefix = "_upload-";

    public Task<FileMetadata> StoreAsync(
        DatasetVersion datasetVersion,
        string filePath,
        Stream data,
        long size,
        CancellationToken cancellationToken) =>
        _audit.RunAsync(
            new AuditOperation
            {
                Action = "UploadFile",
                DatasetVersion = datasetVersion,
                Target = filePath,

                Details = new Dictionary<string, object>
                {
                    ["Size"] = size
                }
            },
            async (state, ct) =>
            {
                var result = await StoreCoreAsync(
                    datasetVersion,
                    filePath,
                    data,
                    size,
                    ct);

                if (result.Sha256 != null)
                {
                    state.Details["Sha256"] =
                        Convert.ToHexStringLower(result.Sha256);
                }

                return result;
            },
            cancellationToken);

    public async Task<FileMetadata> StoreCoreAsync(
        DatasetVersion datasetVersion,
        string filePath,
        Stream data,
        long size,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        ArgumentNullException.ThrowIfNull(data);
        ArgumentOutOfRangeException.ThrowIfNegative(size);
        _datasetVersionValidator.ThrowIfInvalid(datasetVersion);
        ThrowIfInvalidFilePath(filePath);

        await using var datasetVersionLock = await _datasetVersionLocks
            .AcquireSharedLockOrThrowAsync(datasetVersion, cancellationToken);

        await using var fileLock = await AcquireFileLockOrThrowAsync(
            datasetVersion, filePath, cancellationToken);

        var bagContext = _bagContextFactory.Create(datasetVersion);
        await ThrowIfHasBeenPublishedAsync(bagContext, cancellationToken);

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        // Store marker file indicating upload is in progress.
        // Used to detect unfinished uploads.
        string markerFileName = GetUploadMarkerFileName(pathInBag);
        bool markerFileAlreadyExists = await bagContext
            .GetFileMetadataAsync(markerFileName, cancellationToken) != null;

        using (var markerFileContent = new MemoryStream(Encoding.UTF8.GetBytes(pathInBag)))
        {
            await bagContext.StoreFileAsync(
                path: markerFileName,
                data: markerFileContent,
                size: markerFileContent.Length,
                cancellationToken: cancellationToken);
        }

        byte[] checksumBytes;
        long bytesRead;

        try
        {
            await using var hashStream = new CountedHashStream(data, leaveOpen: true);

            await bagContext.StoreFileAsync(
                path: pathInBag,
                data: hashStream,
                size: size,
                cancellationToken: cancellationToken);

            checksumBytes = hashStream.GetHash();
            bytesRead = hashStream.BytesRead;
        }
        catch when (!markerFileAlreadyExists)
        {
            // Cancelled or failed, try deleting marker file (only if it did not already exist
            // when entering method).
            try
            {
                await bagContext.DeleteFileAsync(markerFileName, CancellationToken.None);
            }
#pragma warning disable CA1031 // Do not catch general exception types
            catch { }
#pragma warning restore CA1031

            throw;
        }

        // Do not cancel the operation from this point on,
        // since the file has been successfully stored.

        var checksum = new Checksum(checksumBytes);

        async Task<bool> FetchTargetMatchesChecksumAsync(BagItFetchItem fetchItem)
        {
            (var referencedBagContext, string referencedPathInBag) =
                ResolvePath(bagContext, fetchItem);

            var referencedManifest = await referencedBagContext
                .LoadBagItElementAsync<BagItPayloadManifest>(CancellationToken.None);

            return
                referencedManifest.TryGetItem(referencedPathInBag, out var item) &&
                item.Checksum == checksum;
        }

        await using (await AcquireBagStructureLockAsync(datasetVersion, CancellationToken.None))
        {
            var fetch = await bagContext
                .LoadBagItElementAsync<BagItFetch>(CancellationToken.None);

            var manifest = await bagContext
                .LoadBagItElementAsync<BagItPayloadManifest>(CancellationToken.None);

            bool manifestUpdated = manifest.AddOrUpdateItem(new(pathInBag, checksum));

            if (fetch.TryGetItem(pathInBag, out var fetchItem))
            {
                // File is present in fetch.

                if (!manifestUpdated &&
                    await FetchTargetMatchesChecksumAsync(fetchItem))
                {
                    // Fetch item has the same checksum as the uploaded file,
                    // and the item's checksum in the manifest of the version referenced
                    // by the item also matches.
                    // Keep the fetch item and delete the uploaded file.
                    await bagContext.DeleteFileAsync(pathInBag, CancellationToken.None);
                }
                else
                {
                    // Fetch item has a different checksum than uploaded file,
                    // remove from fetch.txt.
                    fetch.RemoveItem(pathInBag);
                    await bagContext.StoreBagItElementAsync(fetch, CancellationToken.None);
                }
            }

            if (manifestUpdated)
            {
                await bagContext.StoreBagItElementAsync(manifest, CancellationToken.None);
            }
        }

        // Delete file marking that upload is in progress.
        await bagContext.DeleteFileAsync(markerFileName, CancellationToken.None);

        return new(
            ContentType: GetMimeType(filePath),
            DateCreated: null,
            DateModified: null,
            Path: filePath,
            Sha256: checksumBytes,
            Size: bytesRead);
    }

    public Task DeleteAsync(
        DatasetVersion datasetVersion,
        string filePath,
        CancellationToken cancellationToken) =>
        _audit.RunAsync(
            new AuditOperation
            {
                Action = "DeleteFile",
                DatasetVersion = datasetVersion,
                Target = filePath
            },
            (_, ct) =>
                DeleteCoreAsync(
                    datasetVersion,
                    filePath,
                    ct),
            cancellationToken);

    public async Task DeleteCoreAsync(
        DatasetVersion datasetVersion,
        string filePath,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);
        _datasetVersionValidator.ThrowIfInvalid(datasetVersion);
        ThrowIfInvalidFilePath(filePath);

        await using var datasetVersionLock = await _datasetVersionLocks
            .AcquireSharedLockOrThrowAsync(datasetVersion, cancellationToken);

        await using var fileLock = await AcquireFileLockOrThrowAsync(
            datasetVersion, filePath, cancellationToken);

        var bagContext = _bagContextFactory.Create(datasetVersion);
        await ThrowIfHasBeenPublishedAsync(bagContext, cancellationToken);

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        await bagContext.DeleteFileAsync(
            path: pathInBag,
            cancellationToken: cancellationToken);

        // Do not cancel the operation from this point on,
        // since the file has been successfully deleted.

        async Task LoadAndUpdateBagItElementAsync<T>(Func<T, bool> action)
            where T : IBagItElement<T>
        {
            var element = await bagContext.LoadBagItElementAsync<T>(CancellationToken.None);

            if (action(element))
            {
                await bagContext.StoreBagItElementAsync(element, CancellationToken.None);
            }
        }

        await using (await AcquireBagStructureLockAsync(datasetVersion, CancellationToken.None))
        {
            await LoadAndUpdateBagItElementAsync<BagItPayloadManifest>(
                manifest => manifest.RemoveItem(pathInBag));

            await LoadAndUpdateBagItElementAsync<BagItFetch>(
                fetch => fetch.RemoveItem(pathInBag));
        }

        // Delete file marking that upload is in progress.
        await bagContext.DeleteFileAsync(GetUploadMarkerFileName(pathInBag), CancellationToken.None);
    }

    public Task ImportAsync(
        DatasetVersion datasetVersion,
        string fromVersion,
        CancellationToken cancellationToken) =>
        _audit.RunAsync(
            new AuditOperation
            {
                Action = "ImportFiles",
                DatasetVersion = datasetVersion,

                Details = new Dictionary<string, object>
                {
                    ["FromVersion"] = fromVersion
                }
            },
            (_, ct) =>
                ImportCoreAsync(
                    datasetVersion,
                    fromVersion,
                    ct),
           cancellationToken);

    public async Task ImportCoreAsync(
       DatasetVersion datasetVersion,
       string fromVersion,
       CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(fromVersion);
        _datasetVersionValidator.ThrowIfInvalid(datasetVersion);

        var fromDatasetVersion = new DatasetVersion(
            datasetVersion.Identifier, fromVersion, datasetVersion.TenantId);
        _datasetVersionValidator.ThrowIfInvalid(fromDatasetVersion);

        if (datasetVersion == fromDatasetVersion)
        {
            // Importing from and to the same version, do nothing.
            return;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);
        var fromBagContext = _bagContextFactory.Create(fromDatasetVersion);

        if (!await fromBagContext.HasBeenPublishedAsync(cancellationToken))
        {
            // fromVersion is not published, do nothing.
            return;
        }

        await using var datasetVersionLock = await _datasetVersionLocks
           .AcquireExclusiveLockOrThrowAsync(datasetVersion, cancellationToken);

        await ThrowIfHasBeenPublishedAsync(bagContext, cancellationToken);

        async Task<BagItFetch> PrepareFetchAsync()
        {
            var fetch = await fromBagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);

            await foreach (var file in fromBagContext.ListPayloadFilesAsync(cancellationToken))
            {
                fetch.AddOrUpdateItem(new(
                    file.Path, file.Size, bagContext.CreateFetchUrl(fromBagContext, file.Path)));
            }

            return fetch;
        }

        if (await bagContext.ListPayloadFilesAsync(cancellationToken)
            .GetAsyncEnumerator(cancellationToken).MoveNextAsync())
        {
            // Payload files present, do nothing.
            return;
        }

        var fetch = await PrepareFetchAsync();
        var manifest = await fromBagContext.LoadBagItElementAsync<BagItPayloadManifest>(cancellationToken);

        await bagContext.StoreBagItElementAsync(fetch, cancellationToken);
        await bagContext.StoreBagItElementAsync(manifest, CancellationToken.None);
    }

    public async Task<FileDownloadData?> GetDataAsync(
        DatasetVersion datasetVersion,
        string filePath,
        FileAccessScope scope,
        ByteRange? byteRange,
        CancellationToken cancellationToken)
    {
        if (scope == FileAccessScope.Public)
        {
            // Do not audit public downloads.

            return await GetDataCoreAsync(
                datasetVersion,
                filePath,
                scope,
                byteRange,
                cancellationToken);
        }

        var details = new Dictionary<string, object>
        {
            ["AccessScope"] = scope
        };

        if (byteRange != null)
        {
            details["ByteRange"] = $"{byteRange.From}-{byteRange.To}";
        }

        return await _audit.StartAsync(
            new AuditOperation
            {
                Action = "DownloadFile",
                DatasetVersion = datasetVersion,
                Target = filePath,
                Details = details
            },
            async (auditHandle, ct) =>
            {
                var fileData = await GetDataCoreAsync(
                    datasetVersion,
                    filePath,
                    scope,
                    byteRange,
                    ct);

                if (fileData == null)
                {
                    return null;
                }

                auditHandle.State.Details["TotalSize"] = fileData.Size;
                auditHandle.State.Details["ReturnedSize"] = fileData.StreamLength;

                return fileData with
                {
                    Stream = new AuditedReadStream(
                        fileData.Stream,
                        auditHandle,
                        fileData.StreamLength)
                };
            },
            cancellationToken);
    }

    public async Task<FileDownloadData?> GetDataCoreAsync(
        DatasetVersion datasetVersion,
        string filePath,
        FileAccessScope scope,
        ByteRange? byteRange,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!IsValidFilePath(filePath))
        {
            return null;
        }

        if (!_datasetVersionValidator.IsValid(datasetVersion))
        {
            return null;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);

        bool allow = await IsReadAccessToFilesAllowedAsync(
            bagContext, scope, cancellationToken);

        if (!allow)
        {
            return null;
        }

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);
        (bagContext, pathInBag) = ResolvePath(bagContext, fetch, pathInBag);

        var data = await bagContext.GetFileDataAsync(
            pathInBag, byteRange, cancellationToken);

        if (data != null)
        {
            return new(
                ContentType: GetMimeType(filePath),
                Size: data.Size,
                Stream: data.Stream,
                StreamLength: data.StreamLength);
        }

        return null;
    }

    public async Task<Uri?> GenerateDownloadUrlAsync(
        DatasetVersion datasetVersion,
        string filePath,
        FileAccessScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!IsValidFilePath(filePath))
        {
            return null;
        }

        if (!_datasetVersionValidator.IsValid(datasetVersion))
        {
            return null;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);

        bool allow = await IsReadAccessToFilesAllowedAsync(
            bagContext, scope, cancellationToken);

        if (!allow)
        {
            return null;
        }

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);
        (bagContext, pathInBag) = ResolvePath(bagContext, fetch, pathInBag);

        var result = await bagContext.GenerateDownloadUrlAsync(
            pathInBag,
            TimeSpan.FromMinutes(1),
            new()
            {
                AsAttachment = true,
                ContentType = GetMimeType(filePath),
                FileName = filePath.Split('/').Last()
            },
            false,
            cancellationToken);

        return result?.Url;
    }

    public async Task<FileDownloadResult?> GetDownloadAsync(
        DatasetVersion datasetVersion, 
        string filePath, 
        FileAccessScope scope, 
        ByteRange? byteRange, 
        bool headOnly, 
        CancellationToken cancellationToken)
    {
        // Lägg till audit

        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!IsValidFilePath(filePath))
        {
            return null;
        }

        if (!_datasetVersionValidator.IsValid(datasetVersion))
        {
            return null;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);

        bool allow = await IsReadAccessToFilesAllowedAsync(
            bagContext, scope, cancellationToken);

        if (!allow)
        {
            return null;
        }

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);
        (bagContext, pathInBag) = ResolvePath(bagContext, fetch, pathInBag);

        var url = await bagContext.GenerateDownloadUrlAsync(
            pathInBag,
            scope == FileAccessScope.Public
                ? TimeSpan.FromHours(1)
                : TimeSpan.FromSeconds(30),
            new()
            {
                AsAttachment = true,
                ContentType = GetMimeType(filePath),
                FileName = filePath.Split('/').Last()
            },
            headOnly,
            cancellationToken);

        if (url != null)
        {
            return new FileDownloadUrl(
                url.Url,
                url.ExpiresAt);
        }

        // Slå ihop logiken så att FileDownloadData bara skapas på ett ställe?
        if (headOnly)
        {
            var metadata = await bagContext.GetFileMetadataAsync(
                pathInBag, cancellationToken);

            if (metadata != null)
            {
                return new FileDownloadData(
                    ContentType: GetMimeType(filePath),
                    Size: metadata.Size,
                    Stream: Stream.Null,
                    StreamLength: 0);
            }
        }
        else
        {
            var data = await bagContext.GetFileDataAsync(
                pathInBag, byteRange, cancellationToken);

            if (data != null)
            {
                return new FileDownloadData(
                    ContentType: GetMimeType(filePath),
                    Size: data.Size,
                    Stream: data.Stream,
                    StreamLength: data.StreamLength);
            }
        }

        return null;
    }

    public async Task<FileMetadata?> GetMetaDataAsync(
        DatasetVersion datasetVersion,
        string filePath,
        FileAccessScope scope,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentException.ThrowIfNullOrEmpty(filePath);

        if (!IsValidFilePath(filePath))
        {
            return null;
        }

        if (!_datasetVersionValidator.IsValid(datasetVersion))
        {
            return null;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);

        bool allow = await IsReadAccessToFilesAllowedAsync(
            bagContext, scope, cancellationToken);

        if (!allow)
        {
            return null;
        }

        string pathInBag = BagPathLayout.ToPathInBag(filePath);

        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);
        (bagContext, pathInBag) = ResolvePath(bagContext, fetch, pathInBag);

        var metadata = await bagContext.GetFileMetadataAsync(pathInBag, cancellationToken);

        if (metadata != null)
        {
            return new(
                ContentType: GetMimeType(filePath),
                DateCreated: metadata.DateCreated,
                DateModified: metadata.DateModified,
                Sha256: null,
                Path: filePath,
                Size: metadata.Size);
        }

        return null;
    }

    public async IAsyncEnumerable<FileMetadata> ListAsync(
        DatasetVersion datasetVersion,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        _datasetVersionValidator.ThrowIfInvalid(datasetVersion);

        var bagContext = _bagContextFactory.Create(datasetVersion);

        var payloadManifest = await bagContext.LoadBagItElementAsync<BagItPayloadManifest>(cancellationToken);
        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);

        Checksum? GetChecksum(string pathInBag) =>
            payloadManifest.TryGetItem(pathInBag, out var value)
                ? value.Checksum
                : null;

        var result = new List<StorageFileMetadata>();

        foreach (var referenceGroup in bagContext.GroupFetchReferences(fetch))
        {
            var referencedBagContext = _bagContextFactory.Create(referenceGroup.ReferencedBagStoragePath);
            var referencesByPath = referenceGroup.References.ToDictionary(r => r.PathInBag, StringComparer.Ordinal);

            await foreach (var file in referencedBagContext.ListPayloadFilesAsync(cancellationToken))
            {
                if (referencesByPath.TryGetValue(file.Path, out var reference))
                {
                    result.Add(file with { Path = reference.Item.FilePath });
                }
            }
        }

        await foreach (var file in bagContext.ListPayloadFilesAsync(cancellationToken))
        {
            result.Add(file);
        }

        foreach (var file in result.OrderBy(f => f.Path, StringComparer.InvariantCulture))
        {
            yield return new(
                ContentType: GetMimeType(file.Path),
                DateCreated: file.DateCreated,
                DateModified: file.DateModified,
                Path: BagPathLayout.FromPathInBag(file.Path),
                Sha256: GetChecksum(file.Path)?.Bytes.ToArray(),
                Size: file.Size);
        }
    }

    public Task<bool> TryWriteDataAsZipAsync(
        DatasetVersion datasetVersion,
        string? path,
        Stream stream,
        FileAccessScope scope,
        CancellationToken cancellationToken)
    {
        if (scope == FileAccessScope.Public)
        {
            // Do not audit public downloads.

            return TryWriteDataAsZipCoreAsync(
                datasetVersion,
                path,
                stream,
                scope,
                new(),
                cancellationToken);
        }

        var details = new Dictionary<string, object>()
        {
            ["AccessScope"] = scope,
        };

        if (!string.IsNullOrEmpty(path))
        {
            details[$"Path"] = path;
        }

        return _audit.StartAsync(
            new AuditOperation
            {
                Action = "DownloadZip",
                DatasetVersion = datasetVersion,
                Details = details
            },
            async (auditHandle, ct) =>
            {
                bool written = await TryWriteDataAsZipCoreAsync(
                    datasetVersion,
                    path,
                    stream,
                    scope,
                    auditHandle.State,
                    cancellationToken);

                if (written)
                {
                    await auditHandle.CompleteAsync(AuditOutcome.Success);
                }

                return written;
            },
           cancellationToken);
    }

    public async Task<bool> TryWriteDataAsZipCoreAsync(
        DatasetVersion datasetVersion,
        string? path,
        Stream stream,
        FileAccessScope scope,
        AuditExecutionState auditState,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(datasetVersion);
        ArgumentNullException.ThrowIfNull(stream);

        if (!_datasetVersionValidator.IsValid(datasetVersion))
        {
            return false;
        }

        var bagContext = _bagContextFactory.Create(datasetVersion);

        bool allowed = await IsReadAccessToFilesAllowedAsync(
           bagContext, scope, cancellationToken);

        if (!allowed)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(path))
        {
            path = path.TrimEnd('/');

            if (!PathValidation.HasOnlyValidComponents(path))
            {
                return false;
            }

            path += '/';
        }

        int sent = 0;
        long totalBytesRead = 0;

        void UpdateAuditCounts()
        {
            auditState.Details["CompletedFileCount"] = sent;
            auditState.Details["BytesRead"] = totalBytesRead;
        }

        UpdateAuditCounts();

        var payloadManifest = await bagContext
            .LoadBagItElementAsync<BagItPayloadManifest>(cancellationToken);

        var toSend = new List<(string BagFilePath, string ZipFilePath)>();

        foreach (var manifestItem in payloadManifest.Items)
        {
            string filePath = BagPathLayout.FromPathInBag(manifestItem.FilePath);

            if (string.IsNullOrEmpty(path))
            {
                toSend.Add((manifestItem.FilePath, filePath));
            }
            else if (filePath.StartsWith(path, StringComparison.Ordinal))
            {
                toSend.Add((manifestItem.FilePath, filePath[path.Length..]));
            }
        }

        auditState.Details["SelectedFileCount"] = toSend.Count;

        if (!string.IsNullOrEmpty(path) && toSend.Count == 0)
        {
            return false;
        }

        static Task<Stream> CreateZipEntryStreamAsync(
            ZipArchive zipArchive,
            string path,
            CancellationToken cancellationToken)
        {
            var entry = zipArchive.CreateEntry(path, CompressionLevel.NoCompression);
            return entry.OpenAsync(cancellationToken);
        }

        var fetch = await bagContext.LoadBagItElementAsync<BagItFetch>(cancellationToken);
        await using var zipArchive = await ZipArchive.CreateAsync(
            stream,
            ZipArchiveMode.Create,
            leaveOpen: true,
            entryNameEncoding: null,
            cancellationToken: cancellationToken);

        foreach (var (bagFilePath, zipFilePath) in toSend)
        {
            (var fromBagContext, string pathInBag) =
                ResolvePath(bagContext, fetch, bagFilePath);

            var fileData = await fromBagContext
                .GetFileDataAsync(pathInBag, null, cancellationToken)
                ?? throw new DatasetIntegrityException(
                    "A file declared in the payload manifest could not be found.",
                    [new("Missing payload file.", bagFilePath)]);

            await using (var fileStream = fileData.Stream)
            {
                await using var entryStream = await CreateZipEntryStreamAsync(
                    zipArchive, zipFilePath, cancellationToken);

                await fileStream.CopyToAsync(entryStream, cancellationToken);
            }

            sent++;
            totalBytesRead += fileData.Size;
            UpdateAuditCounts();
        }

        return true;
    }

    private static bool IsValidFilePath(string filePath) =>
        PathValidation.HasOnlyValidComponents(filePath);

    private static string GetMimeType(string filePath) =>
        MimeTypes.GetMimeType(filePath);

    private static void ThrowIfInvalidFilePath(
        string filePath,
        [CallerArgumentExpression(nameof(filePath))] string? paramName = null)
    {
        if (!IsValidFilePath(filePath))
        {
            throw new ValidationException([new(
                Target: paramName,
                Message: "Invalid path.")]);
        }
    }

    private (BagContext BagContext, string PathInBag) ResolvePath(
        BagContext bagContext, BagItFetchItem item)
    {
        var reference = bagContext.ParseFetchReference(item);
        return (_bagContextFactory.Create(reference.ReferencedBagStoragePath), reference.PathInBag);
    }

    private (BagContext BagContext, string PathInBag) ResolvePath(
        BagContext bagContext, BagItFetch fetch, string pathInBag)
    {
        if (fetch.TryGetItem(pathInBag, out var item))
        {
            return ResolvePath(bagContext, item);
        }

        return (bagContext, pathInBag);
    }

    private static async Task ThrowIfHasBeenPublishedAsync(BagContext bagContext, CancellationToken cancellationToken)
    {
        if (await bagContext.HasBeenPublishedAsync(cancellationToken))
        {
            throw new DatasetStatusException();
        }
    }

    private async Task<bool> IsReadAccessToFilesAllowedAsync(
        BagContext bagContext, FileAccessScope scope, CancellationToken cancellationToken)
    {
        switch (scope)
        {
            case FileAccessScope.Public:
                if (_systemConfiguration.DatasetAccessMode == DatasetAccessMode.Open &&
                    await bagContext.HasBeenPublishedAsync(cancellationToken))
                {
                    var bagInfo = await bagContext.LoadBagItElementAsync<BagItInfo>(cancellationToken);

                    return bagInfo.GetAccessRight() == AccessRight.Public &&
                           bagInfo.GetDatasetVersionStatus() == DatasetVersionStatus.Published;
                }

                break;

            case FileAccessScope.Draft:
                return !await bagContext.HasBeenPublishedAsync(cancellationToken);
        }

        return false;
    }

    private async ValueTask<IAsyncDisposable> AcquireFileLockOrThrowAsync(
       DatasetVersion datasetVersion,
       string filePath,
       CancellationToken cancellationToken)
    {
        return await _lockProvider.TryAcquireAsync(
            LockKeys.DatasetVersionFile(datasetVersion, filePath), cancellationToken) ??
            throw new ConflictException();
    }

    private ValueTask<IAsyncDisposable> AcquireBagStructureLockAsync(
        DatasetVersion datasetVersion,
        CancellationToken cancellationToken) =>
        _lockProvider.AcquireAsync(LockKeys.BagStructure(datasetVersion), cancellationToken);

    private static string GetUploadMarkerFileName(string filePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(filePath));
        return UploadMarkerFilePrefix + Convert.ToHexStringLower(hash);
    }
}
