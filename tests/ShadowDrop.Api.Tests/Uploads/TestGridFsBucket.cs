// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Uploads;

using Chaos.Mongo.GridFS;
using MongoDB.Bson;
using MongoDB.Driver;

internal sealed class TestGridFsBucket : IGridFSBucket<BsonDocument, Guid>
{
    public Func<Guid, CancellationToken, Task> Delete { get; init; } = (_, _) => throw new NotSupportedException();
    public Func<Stream, CancellationToken, Task<GridFSFile<BsonDocument, Guid>>> Upload { get; init; } = (_, _) => throw new NotSupportedException();
    public String BucketName => throw new NotSupportedException();
    public IMongoCollection<GridFSFile<BsonDocument, Guid>> Files => throw new NotSupportedException();

    public Task DeleteAsync(Guid id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) => Delete(id, cancellationToken);

    public Task<Int64> DeleteOrphanedChunksAsync(Guid id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Byte[]> DownloadAsBytesAsync(Guid id, Int64? maximumLength = null, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<Byte[]> DownloadAsBytesByNameAsync(String filename, Int32 revision = -1, Int64? maximumLength = null, IClientSessionHandle? session = null,
                                                   CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task DownloadToStreamAsync(Guid id, Stream destination, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task DownloadToStreamByNameAsync(String filename, Stream destination, Int32 revision = -1, IClientSessionHandle? session = null,
                                            CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task DropAsync(IClientSessionHandle? session = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task EnsureIndexesAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<GridFSDownloadStream<BsonDocument, Guid>> OpenDownloadStreamAsync(Guid id, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<GridFSDownloadStream<BsonDocument, Guid>> OpenDownloadStreamByNameAsync(String filename, Int32 revision = -1, IClientSessionHandle? session = null,
                                                                                        CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<GridFSUploadStream<BsonDocument, Guid>> OpenUploadStreamAsync(Guid id, String filename, GridFSUploadOptions<BsonDocument>? options = null,
                                                                              IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task RenameAsync(Guid id, String newFilename, IClientSessionHandle? session = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<GridFSFile<BsonDocument, Guid>> ReplaceFromBytesAsync(IClientSessionHandle session, Guid id, ReadOnlyMemory<Byte> content,
                                                                      GridFSUploadOptions<BsonDocument>? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<GridFSFile<BsonDocument, Guid>> ReplaceFromStreamAsync(IClientSessionHandle session, Guid id, Stream source, GridFSUploadOptions<BsonDocument>? options = null,
                                                                       CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<GridFSFile<BsonDocument, Guid>> UploadFromBytesAsync(Guid id, String filename, ReadOnlyMemory<Byte> content, GridFSUploadOptions<BsonDocument>? options = null,
                                                                     IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<GridFSFile<BsonDocument, Guid>> UploadFromStreamAsync(Guid id, String filename, Stream source, GridFSUploadOptions<BsonDocument>? options = null,
                                                                      IClientSessionHandle? session = null, CancellationToken cancellationToken = default) =>
        Upload(source, cancellationToken);
}
