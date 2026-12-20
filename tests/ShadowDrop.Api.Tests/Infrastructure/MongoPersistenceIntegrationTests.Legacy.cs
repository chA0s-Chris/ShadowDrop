// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using Chaos.Mongo;
using Chaos.Mongo.GridFS;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Shares;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Contracts;
using ShadowDrop.Tests.Uploads;
using System.Net;
using System.Net.Http.Headers;
using Native = MongoDB.Driver.GridFS;

public abstract partial class MongoPersistenceIntegrationTests
{
    private const String TestBucket = "shadowdrop_test_blobs";

    [Test]
    public async Task LegacyGridFs_ShouldServeExistingLinksAndPreserveStoredBytesUntilDelete()
    {
        await using var scope = await CreateIsolatedMongoScopeAsync(runStartup: false);
        var file = await SeedLegacyFileAsync(scope);
        var empty = await SeedLegacyFileAsync(scope, 0);
        var cliFile = await SeedLegacyFileAsync(scope, direct: false);
        var files = Files(scope.Mongo);
        var chunks = Chunks(scope.Mongo);
        var originalFiles = await files.Find(FilterDefinition<BsonDocument>.Empty).SortBy(x => x["_id"]).ToListAsync();
        var originalChunks = await chunks.Find(FilterDefinition<BsonDocument>.Empty).SortBy(x => x["_id"]).ToListAsync();
        originalFiles.Should().OnlyContain(f => !f.Contains("metadata"));
        originalChunks.Should().HaveCount(4);
        (await chunks.CountDocumentsAsync(ChunkFilter(file.Id))).Should().Be(2);
        await using var factory = OpenLegacyApi(scope);
        using var client = factory.CreateClient();
        foreach (var legacy in new[]
                 {
                     file,
                     empty
                 })
        {
            using var request = legacy.Request();
            using var full = await client.SendAsync(request);
            full.StatusCode.Should().Be(HttpStatusCode.OK);
            (await full.Content.ReadAsByteArrayAsync()).Should().Equal(legacy.Payload.Plaintext);
        }

        // The second encryption chunk occupies ciphertext offsets 80..159, crossing the 100-byte GridFS boundary.
        using var range = file.Request();
        range.Headers.Range = new RangeHeaderValue(64, 119);
        using var partial = await client.SendAsync(range);
        partial.StatusCode.Should().Be(HttpStatusCode.PartialContent);
        partial.Content.Headers.ContentRange.Should().Be(new ContentRangeHeaderValue(64, 119, 128));
        partial.Content.Headers.ContentLength.Should().Be(56);
        (await partial.Content.ReadAsByteArrayAsync()).Should().Equal(file.Payload.Plaintext[64..120]);

        using var cli = new HttpRequestMessage(HttpMethod.Get, cliFile.Url + "?mode=cli");
        cli.Headers.Range = new RangeHeaderValue(64, 119);
        using var result = await client.SendAsync(cli);
        result.StatusCode.Should().Be(HttpStatusCode.OK);
        result.Headers.GetValues(DownloadHeaderConstants.FirstChunkIndexHeaderName).Should().Equal("1");
        result.Headers.GetValues(DownloadHeaderConstants.LastChunkIndexHeaderName).Should().Equal("1");
        result.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeStartHeaderName).Should().Equal("64");
        result.Headers.GetValues(DownloadHeaderConstants.PlaintextRangeEndHeaderName).Should().Equal("120");
        (await result.Content.ReadAsByteArrayAsync()).Should().Equal(cliFile.Payload.Ciphertext[80..]);

        var storage = factory.Services.GetRequiredService<IBlobStorage>();
        await using (var stream = await storage.OpenReadAsync(file.Key, CancellationToken.None))
        {
            stream.Seek(95, SeekOrigin.Begin);
            var buffer = new Byte[20];
            await stream.ReadExactlyAsync(buffer);
            buffer.Should().Equal(file.Payload.Ciphertext[95..115]);
        }

        (await files.Find(FilterDefinition<BsonDocument>.Empty).SortBy(x => x["_id"]).ToListAsync()).Should().Equal(originalFiles);
        (await chunks.Find(FilterDefinition<BsonDocument>.Empty).SortBy(x => x["_id"]).ToListAsync()).Should().Equal(originalChunks);
        (await storage.DeleteIfExistsAsync(file.Key, CancellationToken.None)).Should().BeTrue();
        (await files.CountDocumentsAsync(FileFilter(file.Id))).Should().Be(0);
        (await chunks.CountDocumentsAsync(ChunkFilter(file.Id))).Should().Be(0);
        using var missing = await client.SendAsync(file.Request());
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task LegacyGridFs_ShouldRejectCorruptionBeforeResponse(Boolean invalidLength)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var file = await SeedLegacyFileAsync(scope);
        if (invalidLength)
        {
            await Files(scope.Mongo).UpdateOneAsync(FileFilter(file.Id), Builders<BsonDocument>.Update.Set("length", -1L));
            var storage = scope.Services.GetRequiredService<MongoGridFsBlobStorage>();
            var open = () => storage.OpenReadAsync(file.Key, CancellationToken.None);
            (await open.Should().ThrowAsync<InvalidDataException>()).Which.InnerException.Should().BeOfType<GridFSCorruptFileException>();
        }
        else
        {
            await Chunks(scope.Mongo).DeleteOneAsync(ChunkFilter(file.Id) & Builders<BsonDocument>.Filter.Eq("n", 0));
        }

        await using var factory = OpenLegacyApi(scope);
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(file.Request());
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [TestCase(0)]
    [TestCase(64)]
    public async Task LegacyGridFs_ShouldRejectDeletionBetweenOpenAndFirstRead(Int32 length)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var file = await SeedLegacyFileAsync(scope, length);
        await using var factory = OpenLegacyApi(scope);
        var storage = scope.Services.GetRequiredService<MongoGridFsBlobStorage>();
        var files = Files(scope.Mongo);
        var intercept = new InterceptingBlobStorage(storage)
        {
            AfterOpen = () => files.DeleteOneAsync(FileFilter(file.Id))
        };
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<IBlobStorage>(intercept)));
        using var client = app.CreateClient();
        using var response = await client.SendAsync(file.Request());
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        intercept.OpenCount.Should().Be(1);
    }

    [Test]
    public async Task LegacyGridFs_ShouldFailResponseCopyAfterValidInitialBytes()
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var file = await SeedLegacyFileAsync(scope, 512 * 1024, 65536, 100000);
        await Chunks(scope.Mongo).DeleteOneAsync(ChunkFilter(file.Id) & Builders<BsonDocument>.Filter.Eq("n", 4));
        var storage = scope.Services.GetRequiredService<MongoGridFsBlobStorage>();
        await using var source = await storage.OpenReadAsync(file.Key, CancellationToken.None);
        var reading = source.CopyToAsync(Stream.Null);
        var read = () => reading;
        (await read.Should().ThrowAsync<InvalidDataException>()).Which.InnerException.Should().BeOfType<GridFSCorruptFileException>();

        await using var factory = OpenLegacyApi(scope);
        using var client = factory.CreateClient();
        using var response = await client.SendAsync(file.Request(), HttpCompletionOption.ResponseHeadersRead);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var output = new MemoryStream();
        var copying = response.Content.CopyToAsync(output);
        var copy = () => copying;
        await copy.Should().ThrowAsync<HttpRequestException>();
        output.Length.Should().BePositive().And.BeLessThan(file.Payload.Plaintext.Length);
        output.ToArray().Should().Equal(file.Payload.Plaintext.Take((Int32)output.Length));
    }

    private static ProviderMatrixApiFactory OpenLegacyApi(IsolatedMongoScope scope)
    {
        var settings = scope.Services.GetRequiredService<ShadowDropOptions>();
        return new ProviderMatrixApiFactory(MetadataProvider.MongoDb, BlobStorageProvider.MongoGridFs,
                                            settings.Mongo.ConnectionString, settings.Mongo.DatabaseName, TestBucket);
    }

    private static IMongoCollection<BsonDocument> Files(IMongoHelper mongo) => mongo.Database.GetCollection<BsonDocument>(TestBucket + ".files");
    private static IMongoCollection<BsonDocument> Chunks(IMongoHelper mongo) => mongo.Database.GetCollection<BsonDocument>(TestBucket + ".chunks");
    private static FilterDefinition<BsonDocument> FileFilter(Guid id) => Builders<BsonDocument>.Filter.Eq("_id", id);
    private static FilterDefinition<BsonDocument> ChunkFilter(Guid id) => Builders<BsonDocument>.Filter.Eq("files_id", id);

    private static async Task<LegacyFile> SeedLegacyFileAsync(IsolatedMongoScope scope, Int32 length = 128, Int32 chunkSize = 64, Int32 storedChunkSize = 100,
                                                              Boolean direct = true)
    {
        var uploads = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await uploads.ReserveFileIdAsync(CancellationToken.None);
        (await uploads.TryClaimReservationAsync(id, CancellationToken.None)).Should().BeTrue();
        var key = id.ToString("N");
        var payload = ApiWalkingSkeletonTests.CreateDirectHttpPayload(id, length, chunkSize);
        var native = new Native.GridFSBucket<Guid>(scope.Mongo.Database, new Native.GridFSBucketOptions
        {
            BucketName = TestBucket,
            ChunkSizeBytes = storedChunkSize
        });
        await native.UploadFromBytesAsync(id, key, payload.Ciphertext);
        var record = new UploadedFileRecord(id, key, "legacy.bin", length, payload.Ciphertext.Length, "application/octet-stream",
                                            FormatConstants.EncryptionFormatVersion, FormatConstants.Aes256GcmAlgorithmId, chunkSize, payload.ChunkCount,
                                            payload.KdfSaltBase64, payload.PlaintextSha256);
        (await uploads.TryCompleteReservationAsync(record, CancellationToken.None)).Should().BeTrue();
        var token = Guid.NewGuid().ToString("N");
        var share = CreateShare(Guid.NewGuid(), TokenHashing.ComputeHashBase64(token), id) with
        {
            DirectHttpEnabled = direct
        };
        await scope.Services.GetRequiredService<MongoShareMetadataRepository>().CreateAsync(share, CancellationToken.None);
        return new LegacyFile(id, $"/d/{token}/files/{id}", payload);
    }

    private sealed record LegacyFile(Guid Id, String Url, ApiWalkingSkeletonTests.DirectHttpPayload Payload)
    {
        public String Key => Id.ToString("N");

        public HttpRequestMessage Request()
        {
            var request = new HttpRequestMessage(HttpMethod.Get, Url);
            request.Headers.Add(DownloadKeyConstants.HeaderName, Payload.KeyMaterialBase64);
            return request;
        }
    }
}
