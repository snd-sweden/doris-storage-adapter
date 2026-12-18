using System;

namespace DorisStorageAdapter.Services.Contract.Models;

public sealed record FileDownloadUrl(
    Uri Url,
    DateTime ExpiresAt) : FileDownloadResult;
