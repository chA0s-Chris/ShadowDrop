// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

using Chaos.Mongo.GridFS;
using MongoDB.Bson;
using System.Runtime.ExceptionServices;

public sealed class MongoGridFsBlobStorage : IBlobStorage
{
    private readonly IGridFSBucket<BsonDocument, Guid> _bucket;
    private readonly ILogger<MongoGridFsBlobStorage> _logger;

    public MongoGridFsBlobStorage(IGridFSBucket<BsonDocument, Guid> bucket, ILogger<MongoGridFsBlobStorage> logger)
    {
        _logger = logger;
        _bucket = bucket;
    }

    private static Guid ParseBlobKey(String blobKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(blobKey);
        if (blobKey.Length != 32 || !Guid.TryParseExact(blobKey, "N", out var fileId))
        {
            throw new ArgumentException("The GridFS blob key is malformed.", nameof(blobKey));
        }

        return fileId;
    }

    public async Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken)
        => await DeleteIfExistsAsync(blobKey, cancellationToken)
            ? UploadCompensationResult.Confirmed
            : UploadCompensationResult.Uncertain;

    public async Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken)
    {
        var fileId = ParseBlobKey(blobKey);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await _bucket.DeleteAsync(fileId, cancellationToken: CancellationToken.None);
            return true;
        }
        catch (GridFSFileNotFoundException)
        {
            return false;
        }
    }

    public async Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken)
    {
        var fileId = ParseBlobKey(blobKey);
        try
        {
            return new GridFsReadStream(await _bucket.OpenDownloadStreamAsync(fileId, cancellationToken: cancellationToken));
        }
        catch (Exception exception) when (exception is GridFSCorruptFileException or GridFSFileChangedException)
        {
            throw new InvalidDataException("GridFS content is invalid or changed.", exception);
        }
        catch (GridFSFileNotFoundException exception)
        {
            throw new FileNotFoundException("The requested blob does not exist.", blobKey, exception);
        }
    }

    public async Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(encryptedContent);
        var blobKey = fileId.ToString("N");
        using var source = new GridFsUploadSource(encryptedContent, cancellationToken);
        try
        {
            var file = await _bucket.UploadFromStreamAsync(fileId, blobKey, source, cancellationToken: CancellationToken.None);
            return new UploadBlobDescriptor(blobKey, file.Length);
        }
        catch (Exception exception)
        {
            if (source.Failure is { } failure)
            {
                // GridFS does not tell us whether abort cleanup succeeded.
                if (source.DeliveredData)
                {
                    UploadFailure.RetainClaim(failure);
                }

                // A throwing warning logger during abort can mask the original read error.
                if (!ReferenceEquals(exception, failure))
                {
                    ExceptionDispatchInfo.Throw(failure);
                }
            }
            else if (source.ReadAttempted)
            {
                UploadFailure.RetainClaim(exception);
                UploadFailure.TryLog(() => _logger.LogError(exception, "GridFS write uncertain. Orphaned file or chunks may remain. BlobKey: {BlobKey}", blobKey));
            }

            throw;
        }
    }
}
