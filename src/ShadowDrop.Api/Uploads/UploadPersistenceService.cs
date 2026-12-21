// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

using ShadowDrop.Api.Infrastructure.Security;

public sealed class UploadPersistenceService
{
    private readonly IBlobStorage _blobStorage;
    private readonly ILogger<UploadPersistenceService> _logger;
    private readonly IUploadedFileMetadataRepository _metadataRepository;

    public UploadPersistenceService(IBlobStorage blobStorage,
                                    IUploadedFileMetadataRepository metadataRepository,
                                    ILogger<UploadPersistenceService> logger)
    {
        _blobStorage = blobStorage;
        _metadataRepository = metadataRepository;
        _logger = logger;
    }

    public async Task<UploadResult> PersistAsync(UploadPersistenceRequest request, Stream encryptedContent, CancellationToken cancellationToken)
        => await PersistAsync(request,
                              encryptedContent,
                              UploadCredentialAuthorizationContext.BootstrapAdmin,
                              cancellationToken);

    public async Task<UploadResult> PersistAsync(UploadPersistenceRequest request,
                                                 Stream encryptedContent,
                                                 UploadCredentialAuthorizationContext authorizationContext,
                                                 CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(encryptedContent);
        ArgumentNullException.ThrowIfNull(authorizationContext);

        UploadBlobDescriptor? blob = null;
        var reservationClaimed = false;
        var completing = false;
        UploadedFileRecord record;

        try
        {
            reservationClaimed = authorizationContext.CredentialId is { } ownerCredentialId
                ? await _metadataRepository.TryClaimReservationAsync(request.FileId, ownerCredentialId, cancellationToken)
                : await _metadataRepository.TryClaimReservationAsync(request.FileId, cancellationToken);
            if (!reservationClaimed)
            {
                throw new UploadValidationException("The file id is invalid or no longer available.");
            }

            blob = await _blobStorage.SaveAsync(request.FileId, encryptedContent, cancellationToken);
            if (blob.WrittenLength != request.EncryptedLength)
            {
                throw new UploadValidationException("The encrypted content length does not match the declared metadata.");
            }

            record = new UploadedFileRecord(request.FileId,
                                            blob.BlobKey,
                                            request.OriginalFileName,
                                            request.PlaintextLength,
                                            request.EncryptedLength,
                                            request.ContentType,
                                            request.EncryptionFormatVersion,
                                            request.AlgorithmId,
                                            request.ChunkSize,
                                            request.ChunkCount,
                                            request.KdfSaltBase64,
                                            request.PlaintextSha256,
                                            authorizationContext.CredentialId);

            cancellationToken.ThrowIfCancellationRequested();
            // A thrown write may already have committed. Only an explicit rejection permits rollback.
            completing = true;
            if (!await _metadataRepository.TryCompleteReservationAsync(record, CancellationToken.None))
            {
                completing = false;
                throw new UploadValidationException("The file id is invalid or no longer available.");
            }
        }
        catch (Exception exception)
        {
            if (completing)
            {
                UploadFailure.TryLog(() => _logger.LogError(exception,
                                                            "Reservation completion uncertain. Preserving blob and claim pending verification. FileId: {FileId}; BlobKey: {BlobKey}",
                                                            request.FileId, blob?.BlobKey));
                throw;
            }

            UploadFailure.TryLog(() => LogFailure(exception, request.FileId, cancellationToken));

            if (reservationClaimed && UploadFailure.ShouldRetainClaim(exception))
            {
                UploadFailure.TryLog(() => _logger.LogWarning("Retaining upload claim until expiry. Retries with the same file ID will be rejected. FileId: {FileId}",
                                                              request.FileId));
            }
            else if (reservationClaimed)
            {
                await RollBackAsync(request.FileId, blob);
            }

            throw;
        }

        _logger.LogInformation(
            "Upload completed. FileId: {FileId}; BlobKey: {BlobKey}; PlaintextLength: {PlaintextLength}; EncryptedLength: {EncryptedLength}; " +
            "ChunkSize: {ChunkSize}; ChunkCount: {ChunkCount}; ContentType: {ContentType}",
            record.FileId,
            record.BlobKey,
            record.PlaintextLength,
            record.EncryptedLength,
            record.ChunkSize,
            record.ChunkCount,
            record.ContentType);

        return new UploadResult(record.FileId,
                                record.PlaintextLength,
                                record.EncryptedLength,
                                record.ChunkSize,
                                record.ChunkCount,
                                record.EncryptionFormatVersion,
                                record.AlgorithmId);
    }

    private void LogFailure(Exception exception, Guid fileId, CancellationToken cancellationToken)
    {
        switch (exception)
        {
            case UploadValidationException:
                _logger.LogWarning(exception, "Upload rejected. FileId: {FileId}", fileId);
                break;
            case UploadPayloadTooLargeException:
                _logger.LogWarning(exception, "Upload rejected because the payload exceeded the configured limit. FileId: {FileId}", fileId);
                break;
            case OperationCanceledException:
                _logger.LogInformation(exception,
                                       "Upload canceled. FileId: {FileId}; CancellationRequested: {CancellationRequested}",
                                       fileId,
                                       cancellationToken.IsCancellationRequested);
                break;
            default:
                _logger.LogError(exception, "Upload failed unexpectedly. FileId: {FileId}", fileId);
                break;
        }
    }

    private async Task RollBackAsync(Guid fileId, UploadBlobDescriptor? blob)
    {
        if (blob is not null)
        {
            try
            {
                if (await _blobStorage.CompensateUploadAsync(blob.BlobKey, CancellationToken.None) != UploadCompensationResult.Confirmed)
                {
                    UploadFailure.TryLog(() => _logger.LogError("Upload cleanup uncertain. Retaining claim for possible orphan. FileId: {FileId}; BlobKey: {BlobKey}", fileId,
                                                                blob.BlobKey));
                    return;
                }
            }
            catch (Exception exception)
            {
                UploadFailure.TryLog(() => _logger.LogError(exception, "Upload cleanup failed. Retaining claim for possible orphan. FileId: {FileId}; BlobKey: {BlobKey}", fileId,
                                                            blob.BlobKey));
                return;
            }
        }

        try
        {
            await _metadataRepository.ReleaseClaimAsync(fileId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            UploadFailure.TryLog(() => _logger.LogError(exception, "Upload claim release uncertain. FileId: {FileId}; BlobKey: {BlobKey}", fileId, blob?.BlobKey));
        }
    }
}
