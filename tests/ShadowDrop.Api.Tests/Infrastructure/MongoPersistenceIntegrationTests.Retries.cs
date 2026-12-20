// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NUnit.Framework;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Tests.Uploads;
using System.Net;

public abstract partial class MongoPersistenceIntegrationTests
{
    [Test]
    public async Task GridFsCompensation_ShouldKeepClaimAndChunksIfFilesDocumentDisappears()
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var uploads = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await uploads.ReserveFileIdAsync(CancellationToken.None);
        var files = Files(scope.Mongo);
        var storage = new InterceptingBlobStorage(scope.Services.GetRequiredService<MongoGridFsBlobStorage>())
        {
            AfterSave = _ => files.DeleteOneAsync(FileFilter(id))
        };
        var service = Persistence(scope, storage);
        var upload = () => service.PersistAsync(Request(id, 128), new MemoryStream([1]), CancellationToken.None);
        await upload.Should().ThrowAsync<UploadValidationException>();
        (await storage.DeleteIfExistsAsync(id.ToString("N"), CancellationToken.None)).Should().BeFalse();
        (await storage.CompensateUploadAsync(id.ToString("N"), CancellationToken.None)).Should().Be(UploadCompensationResult.Uncertain);
        await VerifyRetryAsync(scope, storage, id);
        (await Chunks(scope.Mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(1);
    }

    [Test]
    public async Task GridFsSave_ShouldPreventSameIdRetryAfterAmbiguousWrite()
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var uploads = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await uploads.ReserveFileIdAsync(CancellationToken.None);
        var storage = new InterceptingBlobStorage(scope.Services.GetRequiredService<MongoGridFsBlobStorage>());
        var service = Persistence(scope, storage);
        await storage.SaveAsync(id, new MemoryStream([1]), CancellationToken.None);
        var upload = () => service.PersistAsync(Request(id, 128), new MemoryStream([2]), CancellationToken.None);
        await upload.Should().ThrowAsync<InvalidOperationException>();
        await VerifyRetryAsync(scope, storage, id);
    }

    protected async Task VerifyFailedAbortAsync()
    {
        var logs = new AbortWarnings();
        await using var scope = await CreateIsolatedMongoScopeAsync(logs: logs);
        var storage = new InterceptingBlobStorage(scope.Services.GetRequiredService<MongoGridFsBlobStorage>());
        var uploads = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await uploads.ReserveFileIdAsync(CancellationToken.None);
        var mongo = scope.Mongo;
        var original = new IOException("injected source failure");
        var source = new BatchSource(new Byte[BatchLength], async _ =>
        {
            (await Chunks(mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(16);
            var admin = mongo.Database.Client.GetDatabase("admin");
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "configureFailPoint", "failCommand" },
                { "mode", new BsonDocument("times", 1) },
                {
                    "data", new BsonDocument
                    {
                        {
                            "failCommands", new BsonArray
                            {
                                "delete"
                            }
                        },
                        { "errorCode", 50 }
                    }
                }
            });
            throw original;
        });

        var service = Persistence(scope, storage);
        var upload = () => service.PersistAsync(Request(id, BatchLength + 1), source, CancellationToken.None);
        (await upload.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(original);
        logs.Warnings.Should().Contain(entry => entry.FileId == id && entry.Exception is MongoExecutionTimeoutException);
        (await Chunks(mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(16);
        (await Files(scope.Mongo).CountDocumentsAsync(FileFilter(id))).Should().Be(0);
        await VerifyRetryAsync(scope, storage, id);
    }

    private static async Task VerifyRetryAsync(IsolatedMongoScope scope, InterceptingBlobStorage storage, Guid id)
    {
        var settings = scope.Services.GetRequiredService<ShadowDropOptions>();
        await using var factory = new ProviderMatrixApiFactory(MetadataProvider.MongoDb, BlobStorageProvider.MongoGridFs,
                                                               settings.Mongo.ConnectionString, settings.Mongo.DatabaseName, TestBucket, uploads: true);
        await using var app = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton<IBlobStorage>(storage)));
        using var client = app.CreateClient();
        var count = storage.SaveCount;
        using var retry = await PostUploadAsync(client, id);
        retry.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        storage.SaveCount.Should().Be(count);
        var fresh = await scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>().ReserveFileIdAsync(CancellationToken.None);
        using var next = await PostUploadAsync(client, fresh);
        next.StatusCode.Should().Be(HttpStatusCode.Created);
        storage.SaveCount.Should().Be(count + 1);
    }

    // The package logs the serialized file ID. FakeLogger converts BsonBinaryData through IConvertible and throws.
    private sealed class AbortWarnings : ILoggerProvider, ILogger
    {
        public List<(Guid FileId, Exception? Exception)> Warnings { get; } = [];
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public Boolean IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, String> formatter)
        {
            if (logLevel == LogLevel.Warning && state is IEnumerable<KeyValuePair<String, Object?>> fields
                                             && fields.FirstOrDefault(x => x.Key == "FileId").Value is BsonBinaryData fileId)
            {
                Warnings.Add((fileId.ToGuid(), exception));
            }
        }

        public ILogger CreateLogger(String categoryName) => this;
    }
}
