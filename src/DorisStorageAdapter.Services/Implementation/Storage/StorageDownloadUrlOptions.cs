using System.Net.Http.Headers;

namespace DorisStorageAdapter.Services.Implementation.Storage;

internal sealed record StorageDownloadUrlOptions
{
    public bool AsAttachment { get; init; } = true;
    public string? CacheControl { get; init; }
    public string? ContentType { get; init; }
    public string? FileName { get; init; }

    public string HttpContentDispositionValue
    {
        get
        {
            var disposition = new ContentDispositionHeaderValue(
                AsAttachment ? "attachment" : "inline");

            if (!string.IsNullOrWhiteSpace(FileName))
            {
                disposition.FileNameStar = FileName;
            }

            return disposition.ToString();
        }
    }
}
