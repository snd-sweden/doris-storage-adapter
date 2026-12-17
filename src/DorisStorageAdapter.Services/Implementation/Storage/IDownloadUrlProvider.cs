using System;
using System.Threading;
using System.Threading.Tasks;

namespace DorisStorageAdapter.Services.Implementation.Storage;

internal interface IDownloadUrlProvider
{
    Task<Uri> GenerateDownloadUrlAsync(
        string filePath,
        TimeSpan expiresIn,
        StorageDownloadUrlOptions options,
        CancellationToken cancellationToken);
}
