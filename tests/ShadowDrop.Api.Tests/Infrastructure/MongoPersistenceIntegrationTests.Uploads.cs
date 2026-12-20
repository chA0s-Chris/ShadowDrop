// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Infrastructure;

using Chaos.Mongo;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using NUnit.Framework;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Tests.Uploads;

public abstract partial class MongoPersistenceIntegrationTests
{
    private const Int32 BatchLength = 16 * 255 * 1024;

    [TestCase(true)]
    [TestCase(false)]
    public async Task GridFsAbort_ShouldRemovePersistedBatchButRetainClaim(Boolean cancel)
    {
        await using var scope = await CreateIsolatedMongoScopeAsync();
        var repository = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await repository.ReserveFileIdAsync(CancellationToken.None);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chunks = Chunks(scope.Mongo);
        var failure = new IOException("source failure");
        var source = new BatchSource(new Byte[BatchLength], async token =>
        {
            (await chunks.CountDocumentsAsync(ChunkFilter(id))).Should().Be(16);
            pending.SetResult();
            if (cancel)
            {
                await Task.Delay(Timeout.Infinite, token);
            }

            throw failure;
        });
        var service = Persistence(scope, scope.Services.GetRequiredService<MongoGridFsBlobStorage>());
        var upload = service.PersistAsync(Request(id, BatchLength + 1), source, cancellation.Token);
        await Task.WhenAny(upload, pending.Task).WaitAsync(TimeSpan.FromSeconds(15));
        Func<Task> wait = () => upload.WaitAsync(TimeSpan.FromSeconds(15));
        if (cancel)
        {
            pending.Task.IsCompletedSuccessfully.Should().BeTrue();
            await cancellation.CancelAsync();
            var error = (await wait.Should().ThrowAsync<OperationCanceledException>()).Which;
            error.CancellationToken.Should().Be(cancellation.Token);
        }
        else
        {
            (await wait.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(failure);
        }

        await AssertEmptyAsync(scope.Mongo, id);
        (await repository.TryClaimReservationAsync(id, CancellationToken.None)).Should().BeFalse();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task GridFsCancellation_ShouldFinishCurrentInsertBeforeCleanup(Boolean afterEof)
    {
        using var cancellation = new CancellationTokenSource();
        var inserts = new List<(Int32 Id, String Collection, Int32 Count)>();
        var completed = new List<Int32>();
        var commands = new List<String>();
        var token = cancellation.Token;
        Action cancelRequest = cancellation.Cancel;

        void Configure(MongoClientSettings settings)
        {
            settings.ClusterConfigurator = cluster =>
            {
                cluster.Subscribe<CommandStartedEvent>(started =>
                {
                    if (started.CommandName == "insert" && started.Command["insert"].AsString.StartsWith(TestBucket, StringComparison.Ordinal))
                    {
                        var collection = started.Command["insert"].AsString;
                        inserts.Add((started.RequestId, collection, started.Command["documents"].AsBsonArray.Count));
                        if (afterEof ? collection == TestBucket + ".files" : inserts.Count == 2)
                        {
                            cancelRequest();
                        }
                    }

                    if (token.IsCancellationRequested)
                    {
                        commands.Add(started.CommandName);
                    }
                });
                cluster.Subscribe<CommandSucceededEvent>(success =>
                {
                    if (success.CommandName == "insert" && token.IsCancellationRequested)
                    {
                        completed.Add(success.RequestId);
                    }
                });
            };
        }

        await using var scope = await CreateIsolatedMongoScopeAsync(Configure);
        var repository = scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>();
        var id = await repository.ReserveFileIdAsync(CancellationToken.None);
        var storage = new InterceptingBlobStorage(scope.Services.GetRequiredService<MongoGridFsBlobStorage>());
        var length = afterEof ? 128 : (BatchLength * 2) + 1;
        var source = new BatchSource(new Byte[length]);
        var service = Persistence(scope, storage);
        var upload = () => service.PersistAsync(Request(id, length), source, token);
        var error = (await upload.Should().ThrowAsync<OperationCanceledException>()).Which;
        error.CancellationToken.Should().Be(token);
        inserts.Should().HaveCount(2);
        completed.Should().Equal(inserts[1].Id);
        inserts[1].Collection.Should().Be(TestBucket + (afterEof ? ".files" : ".chunks"));
        if (afterEof)
        {
            source.ReachedEof.Should().BeTrue();
            storage.Saved.Should().Be(new UploadBlobDescriptor(id.ToString("N"), length));
            commands.Where(c => c is "insert" or "update" or "delete").Should().Equal("insert", "delete", "delete", "update");
        }
        else
        {
            inserts.Select(x => x.Count).Should().Equal(16, 16);
            source.BytesReturned.Should().Be(2 * BatchLength);
            storage.Saved.Should().BeNull();
            UploadFailure.ShouldRetainClaim(error).Should().BeTrue();
        }

        await AssertEmptyAsync(scope.Mongo, id);
        (await repository.TryClaimReservationAsync(id, CancellationToken.None)).Should().Be(afterEof);
    }

    private static UploadPersistenceRequest Request(Guid id, Int32 length) =>
        new(id, "test.bin", length - 16, length, "application/octet-stream", "v1", "aes", length, 1, "salt", null);

    private static UploadPersistenceService Persistence(IsolatedMongoScope scope, IBlobStorage storage) =>
        new(storage, scope.Services.GetRequiredService<MongoUploadedFileMetadataRepository>(),
            scope.Services.GetRequiredService<ILogger<UploadPersistenceService>>());

    private static async Task AssertEmptyAsync(IMongoHelper mongo, Guid id)
    {
        (await Files(mongo).CountDocumentsAsync(FileFilter(id))).Should().Be(0);
        (await Chunks(mongo).CountDocumentsAsync(ChunkFilter(id))).Should().Be(0);
    }

    private sealed class BatchSource : Stream
    {
        private readonly Byte[] _content;
        private readonly Func<CancellationToken, Task>? _onEnd;

        public BatchSource(Byte[] content, Func<CancellationToken, Task>? onEnd = null)
        {
            _content = content;
            _onEnd = onEnd;
        }

        public Int32 BytesReturned { get; private set; }
        public override Boolean CanRead => true;
        public override Boolean CanSeek => false;
        public override Boolean CanWrite => false;
        public override Int64 Length => throw new NotSupportedException();
        public override Int64 Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public Boolean ReachedEof { get; private set; }
        public override void Flush() { }
        public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

        public override async ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = Math.Min(buffer.Length, _content.Length - BytesReturned);
            if (count == 0)
            {
                if (_onEnd is not null)
                {
                    await _onEnd(cancellationToken);
                }

                ReachedEof = true;
            }

            _content.AsMemory(BytesReturned, count).CopyTo(buffer);
            BytesReturned += count;
            return count;
        }

        public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(Int64 value) => throw new NotSupportedException();
        public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
    }
}
