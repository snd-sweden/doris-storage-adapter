using System.IO;

namespace DorisStorageAdapter.Services.Contract.Models;

public sealed record FileDownloadData(
    string? ContentType,
    long Size,
    Stream Stream,
    long StreamLength) : FileDownloadResult;