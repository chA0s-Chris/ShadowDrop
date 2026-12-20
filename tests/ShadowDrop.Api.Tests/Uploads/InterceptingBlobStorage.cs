// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Uploads;

using ShadowDrop.Api.Uploads;

internal sealed class InterceptingBlobStorage : IBlobStorage
{
    private readonly IBlobStorage _storage;

    public InterceptingBlobStorage(IBlobStorage storage) => _storage = storage;

    public Func<Task>? AfterOpen { get; init; }
    public Func<UploadBlobDescriptor, Task>? AfterSave { get; init; }
    public Func<String, Task<UploadCompensationResult>>? Compensation { get; init; }
    public Int32 OpenCount { get; private set; }
    public Int32 SaveCount { get; private set; }
    public UploadBlobDescriptor? Saved { get; private set; }

    public Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken)
        => Compensation?.Invoke(blobKey) ?? _storage.CompensateUploadAsync(blobKey, cancellationToken);

    public Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken) => _storage.DeleteIfExistsAsync(blobKey, cancellationToken);

    public async Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken)
    {
        OpenCount++;
        var stream = await _storage.OpenReadAsync(blobKey, cancellationToken);
        if (AfterOpen is not null)
        {
            await AfterOpen();
        }

        return stream;
    }

    public async Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken)
    {
        SaveCount++;
        Saved = await _storage.SaveAsync(fileId, encryptedContent, cancellationToken);
        if (AfterSave is not null)
        {
            await AfterSave(Saved);
        }

        return Saved;
    }
}
