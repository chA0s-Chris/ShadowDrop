// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using Chaos.Mongo.GridFS;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using ShadowDrop.Api.Infrastructure.Mongo;
using ShadowDrop.Api.Shares;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Tests.Uploads;

public abstract partial class MongoPersistenceIntegrationTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task InterruptedGridFsDelete_ShouldLeaveChunksForInvestigationAfterCleanupRetry(Boolean shareCleanup)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var services = scope.Services;
        var uploads = services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var shares = services.GetRequiredService<MongoShareMetadataRepository>();
        var claims = scope.Mongo.GetCollection<MongoShareOperationClaimDocument>();
        var id = await CompleteGridFsUploadAsync(uploads, services.GetRequiredService<MongoGridFsBlobStorage>());
        var shareId = Guid.NewGuid();
        if (shareCleanup)
        {
            await shares.CreateAsync(CreateShare(shareId, $"expired-{id:N}", id, DateTimeOffset.UtcNow.AddDays(-1)), CancellationToken.None);
        }
        else
        {
            await scope.Mongo.GetCollection<MongoUploadedFileDocument>().UpdateOneAsync(x => x.FileId == id,
                                                                                        Builders<MongoUploadedFileDocument>.Update.Set(x => x.CompletedAtUnixTimeMilliseconds, 0));
        }

        var bucket = services.GetRequiredService<IGridFSBucket<BsonDocument, Guid>>();
        var attempts = 0;
        var interrupted = new TestGridFsBucket
        {
            Delete = async (key, token) =>
            {
                if (++attempts == 1)
                {
                    await bucket.Files.DeleteOneAsync(x => x.Id == key, token);
                    throw new IOException("lost connection before chunk deletion");
                }

                await bucket.DeleteAsync(key, cancellationToken: token);
            }
        };
        var storage = new MongoGridFsBlobStorage(interrupted, services.GetRequiredService<ILogger<MongoGridFsBlobStorage>>());
        var cleanup = new ShareCleanupService(shares, uploads, services.GetRequiredService<MongoShareOperationClaimRepository>(),
                                              storage, TimeProvider.System, services.GetRequiredService<ILogger<ShareCleanupService>>());
        var sweep = CreateSweepService(services, OptionsWithRetention(TimeSpan.FromDays(1)), storage);

        async Task<(Int32 Failures, Int32 Missing)> RunAsync()
        {
            if (shareCleanup)
            {
                var result = await cleanup.RunAsync(CancellationToken.None);
                return (result.Failures, result.BlobsAlreadyMissing);
            }

            var swept = await sweep.RunAsync(CancellationToken.None);
            return (swept.Failures, swept.BlobsAlreadyMissing);
        }

        (await RunAsync()).Should().Be((1, 0));
        (await Files(scope.Mongo).CountDocumentsAsync(FileFilter(id))).Should().Be(0);
        (await Chunks(scope.Mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(1);
        (await uploads.GetAsync(id, CancellationToken.None)).Should().NotBeNull();
        (await uploads.GetStorageStatsAsync(CancellationToken.None)).TotalEncryptedBytes.Should().Be(4);
        (await claims.CountDocumentsAsync(x => x.FileIds.Contains(id))).Should().Be(1);

        (await RunAsync()).Should().Be((0, 1));
        attempts.Should().Be(2);
        (await uploads.GetStorageStatsAsync(CancellationToken.None)).TotalEncryptedBytes.Should().Be(0);
        (await uploads.GetAsync(id, CancellationToken.None)).Should().BeNull();
        (await shares.GetAsync(shareId, CancellationToken.None)).Should().BeNull();
        (await claims.CountDocumentsAsync(x => x.FileIds.Contains(id))).Should().Be(0);
        (await Chunks(scope.Mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(1);
    }
}
