using System;
using System.Threading;
using System.Threading.Tasks;

namespace DorisStorageAdapter.Services.Implementation.Storage;

internal interface IDownloadUrlProvider
{
    Task<StorageDownloadUrl> GenerateDownloadUrlAsync(
        string filePath,
        TimeSpan expiresIn, // Baka in expireIn och headOnly i StorageDownloadUrlOptions?
        StorageDownloadUrlOptions options,
        bool headOnly,
        CancellationToken cancellationToken);
}
