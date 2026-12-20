// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using Chaos.Mongo;
using Chaos.Mongo.Configuration;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Infrastructure.Mongo;
using ShadowDrop.Api.Uploads;
using System.Net;
using System.Net.Http.Headers;

public abstract partial class MongoPersistenceIntegrationTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task GridFsStartup_ShouldCreateVisibleUniqueIndexBeforeFirstUpload(Boolean populated)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync(runStartup: false);
        if (populated)
        {
            await SeedLegacyFileAsync(scope);
            await Chunks(scope.Mongo).Indexes.DropAllAsync();
        }

        await scope.Services.GetRequiredService<IMongoConfiguratorRunner>().RunConfiguratorsAsync();
        await AssertReadyForUploadsAsync(scope.Services);
    }

    [Test]
    public async Task GridFsStartup_ShouldRejectUnsuitableIndexesUntilRepaired()
    {
        var cases = UseReplicaSet
            ? new[]
            {
                "partial",
                "nonunique"
            }
            : ["partial", "nonunique", "hidden"];
        foreach (var kind in cases)
        {
            await using var scope = await CreateIsolatedMongoScopeAsync(runStartup: false);
            var chunks = Chunks(scope.Mongo);
            var keys = Builders<BsonDocument>.IndexKeys.Ascending("files_id").Ascending("n");
            await chunks.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, new CreateIndexOptions<BsonDocument>
            {
                Name = "legacy",
                Unique = kind != "nonunique",
                Hidden = kind == "hidden",
                PartialFilterExpression = kind == "partial" ? Builders<BsonDocument>.Filter.Gte("n", 1) : null
            }));

            await scope.Services.GetRequiredService<IMongoConfiguratorRunner>().RunConfiguratorsAsync();
            var storage = scope.Services.GetRequiredService<MongoGridFsBlobStorage>();
            var id = Guid.NewGuid();
            var save = () => storage.SaveAsync(id, new MemoryStream([1]), CancellationToken.None);
            var rejection = (await save.Should().ThrowAsync<InvalidOperationException>()).Which;
            UploadFailure.ShouldRetainClaim(rejection).Should().BeTrue();
            (await chunks.CountDocumentsAsync(ChunkFilter(id))).Should().Be(0);
            if (kind == "hidden")
            {
                await scope.Mongo.Database.RunCommandAsync<BsonDocument>(new BsonDocument
                {
                    { "collMod", chunks.CollectionNamespace.CollectionName },
                    {
                        "index", new BsonDocument
                        {
                            { "name", "legacy" },
                            { "hidden", false }
                        }
                    }
                });
            }
            else
            {
                await chunks.Indexes.CreateOneAsync(new CreateIndexModel<BsonDocument>(keys, new CreateIndexOptions
                {
                    Name = "required",
                    Unique = true
                }));
            }

            await using var restarted = CreateMongoServiceProvider(scope.Services.GetRequiredService<ShadowDropOptions>());
            await restarted.GetRequiredService<IMongoConfiguratorRunner>().RunConfiguratorsAsync();
            await AssertReadyForUploadsAsync(restarted);
        }
    }

    [TestCase(MetadataProvider.LiteDb)]
    [TestCase(MetadataProvider.MongoDb)]
    public async Task GridFsStartup_ShouldWorkWithDatabaseReadWriteRole(MetadataProvider provider)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync(runStartup: false);
        var database = scope.Mongo.Database;
        var name = database.DatabaseNamespace.DatabaseName;
        var password = Guid.NewGuid().ToString("N");
        await database.RunCommandAsync<BsonDocument>(new BsonDocument
        {
            { "createUser", "shadowdrop" },
            { "pwd", password },
            {
                "roles", new BsonArray
                {
                    "readWrite"
                }
            }
        });
        var server = new MongoUrl(_container.GetConnectionString()).Server;
        var url = $"mongodb://shadowdrop:{password}@{server.Host}:{server.Port}/?authSource={name}&directConnection=true";
        const String bucket = "role_check";
        await using var factory = new ProviderMatrixApiFactory(provider, BlobStorageProvider.MongoGridFs, url, name, bucket, uploads: true);
        using var client = factory.CreateClient();
        using var ready = await client.GetAsync("/health/ready");
        ready.StatusCode.Should().Be(HttpStatusCode.OK);
        var repository = factory.Services.GetRequiredService<IUploadedFileMetadataRepository>();
        var id = await repository.ReserveFileIdAsync(CancellationToken.None);
        using var response = await PostUploadAsync(client, id);
        response.StatusCode.Should().Be(HttpStatusCode.Created);
        var record = await repository.GetAsync(id, CancellationToken.None);
        record.Should().NotBeNull();
        record.BlobKey.Should().Be(id.ToString("N"));
        (await database.GetCollection<BsonDocument>(bucket + ".files").Find(FileFilter(id)).SingleAsync())["filename"].AsString.Should().Be(record.BlobKey);
        var storage = factory.Services.GetRequiredService<IBlobStorage>();
        await using var stream = await storage.OpenReadAsync(record.BlobKey, CancellationToken.None);
        var data = new Byte[160];
        await stream.ReadExactlyAsync(data);
        data.Should().Equal(Enumerable.Range(0, 160).Select(i => (Byte)i));
        (await storage.DeleteIfExistsAsync(record.BlobKey, CancellationToken.None)).Should().BeTrue();
    }

    [Test]
    public async Task ExpiredMongoClaim_ShouldBeUnusableUntilPrunedByNextReservation()
    {
        var uploads = _services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var rows = _mongo.GetCollection<MongoUploadedFileDocument>();
        var id = await uploads.ReserveFileIdAsync(CancellationToken.None);
        (await uploads.TryClaimReservationAsync(id, CancellationToken.None)).Should().BeTrue();
        await rows.UpdateOneAsync(x => x.FileId == id, Builders<MongoUploadedFileDocument>.Update.Set(x => x.ReservedAtUnixTimeMilliseconds, 0));
        await uploads.ReleaseClaimAsync(id, CancellationToken.None);
        (await uploads.TryClaimReservationAsync(id, CancellationToken.None)).Should().BeFalse();
        (await uploads.TryCompleteReservationAsync(CreateUploadedFile(id, id.ToString("N"), 1), CancellationToken.None)).Should().BeFalse();
        (await rows.Find(x => x.FileId == id).SingleAsync()).IsClaimed.Should().BeTrue();
        await uploads.ReserveFileIdAsync(CancellationToken.None);
        (await rows.Find(x => x.FileId == id).AnyAsync()).Should().BeFalse();
    }

    private static async Task AssertReadyForUploadsAsync(IServiceProvider services)
    {
        var mongo = services.GetRequiredService<IMongoHelper>();
        using var cursor = await Chunks(mongo).Indexes.ListAsync();
        var indexes = await cursor.ToListAsync();
        var keys = new BsonDocument
        {
            { "files_id", 1 },
            { "n", 1 }
        };
        indexes.Should().Contain(index => index["key"] == keys && index.GetValue("unique", false).AsBoolean
                                                               && !index.GetValue("hidden", false).AsBoolean && !index.Contains("partialFilterExpression") &&
                                                               !index.Contains("buildUUID"));
        var storage = services.GetRequiredService<MongoGridFsBlobStorage>();
        var id = Guid.NewGuid();
        var blob = await storage.SaveAsync(id, new MemoryStream([42]), CancellationToken.None);
        blob.BlobKey.Should().Be(id.ToString("N"));
    }

    private static async Task<HttpResponseMessage> PostUploadAsync(HttpClient client, Guid id)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/uploads");
        request.Content = ApiWalkingSkeletonTests.CreateUploadForReservation(id);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-bootstrap-token");
        return await client.SendAsync(request);
    }
}
