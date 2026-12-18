using System;

namespace DorisStorageAdapter.Services.Implementation.Storage;

internal record StorageDownloadUrl(
    Uri Url,
    DateTime ExpiresAt);
