// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

public interface IBlobStorage
{
    /// <summary>Compensates a returned descriptor. Only confirmed removal permits reuse of the reservation.</summary>
    Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken);

    Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken);

    Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken);

    Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken);
}
