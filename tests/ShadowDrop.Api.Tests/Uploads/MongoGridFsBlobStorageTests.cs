// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Uploads;

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using NUnit.Framework;
using ShadowDrop.Api.Uploads;

public sealed class MongoGridFsBlobStorageTests
{
    [TestCase(-1, false)]
    [TestCase(0, true)]
    [TestCase(1, true)]
    public async Task Save_ShouldLogAndRetainOnlyAfterReadAttempt(Int32 length, Boolean uncertain)
    {
        var id = Guid.NewGuid();
        var error = new InvalidOperationException("bucket failure");
        var bucket = new TestGridFsBucket
        {
            Upload = async (source, token) =>
            {
                token.Should().Be(CancellationToken.None);
                if (length >= 0)
                {
                    (await source.ReadAsync(new Byte[1], token)).Should().Be(length);
                }

                throw error;
            }
        };
        var logger = new FakeLogger<MongoGridFsBlobStorage>();
        var storage = new MongoGridFsBlobStorage(bucket, logger);
        using var request = new CancellationTokenSource();
        var requestToken = request.Token;
        var save = () => storage.SaveAsync(id, new MemoryStream(new Byte[Math.Max(0, length)]), requestToken);
        (await save.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(error);
        UploadFailure.ShouldRetainClaim(error).Should().Be(uncertain);
        var errors = logger.Collector.GetSnapshot().Where(x => x.Level == LogLevel.Error).ToArray();
        errors.Should().HaveCount(uncertain ? 1 : 0);
        if (uncertain)
        {
            errors.Single().Exception.Should().BeSameAs(error);
            errors.Single().Message.Should().Contain(id.ToString("N")).And.Contain("Orphan");
        }
    }

    [Test]
    public async Task Save_ShouldLeaveSourceFailuresToBucketAbort([Values] Boolean delivered, [Values] Boolean cancel, [Values] Boolean abortThrows)
    {
        using var request = new CancellationTokenSource();
        var error = new IOException("source");
        var input = new FailingSource(delivered, cancel ? request.Cancel : () => throw error);
        var bucket = new TestGridFsBucket
        {
            Upload = async (source, token) =>
            {
                try
                {
                    await source.CopyToAsync(Stream.Null, token);
                }
                catch (Exception) when (abortThrows)
                {
                    throw new InvalidOperationException("Abort warning logger failed.");
                }

                throw new InvalidOperationException("The wrapper missed the failure.");
            }
        };
        var logger = new FakeLogger<MongoGridFsBlobStorage>();
        var storage = new MongoGridFsBlobStorage(bucket, logger);
        var requestToken = request.Token;
        var save = () => storage.SaveAsync(Guid.NewGuid(), input, requestToken);
        var failure = (await save.Should().ThrowAsync<Exception>()).Which;
        if (cancel)
        {
            failure.Should().BeOfType<OperationCanceledException>().Which.CancellationToken.Should().Be(requestToken);
        }
        else
        {
            failure.Should().BeSameAs(error);
        }

        input.CanRead.Should().BeTrue();
        failure.StackTrace.Should().Contain(nameof(GridFsUploadSource));
        UploadFailure.ShouldRetainClaim(failure).Should().Be(delivered);
        logger.Collector.GetSnapshot().Should().NotContain(x => x.Level == LogLevel.Error);
    }

    [Test]
    public async Task Delete_ShouldCheckCancellationOnlyBeforeDispatch()
    {
        using var cancellation = new CancellationTokenSource();
        var id = Guid.NewGuid();
        var calls = 0;
        Action cancelRequest = cancellation.Cancel;
        var bucket = new TestGridFsBucket
        {
            Delete = (key, token) =>
            {
                calls++;
                key.Should().Be(id);
                cancelRequest();
                token.Should().Be(CancellationToken.None);
                return Task.CompletedTask;
            }
        };

        var storage = new MongoGridFsBlobStorage(bucket, new FakeLogger<MongoGridFsBlobStorage>());
        var token = cancellation.Token;
        (await storage.DeleteIfExistsAsync(id.ToString("N"), token)).Should().BeTrue();
        var retry = () => storage.DeleteIfExistsAsync(id.ToString("N"), token);
        await retry.Should().ThrowAsync<OperationCanceledException>();
        calls.Should().Be(1);
        var malformed = () => storage.DeleteIfExistsAsync(id.ToString("D"), CancellationToken.None);
        await malformed.Should().ThrowAsync<ArgumentException>();
        var open = () => storage.OpenReadAsync("invalid", CancellationToken.None);
        await open.Should().ThrowAsync<ArgumentException>();
    }

    private sealed class FailingSource : MemoryStream
    {
        private readonly Action _onEnd;

        public FailingSource(Boolean deliverData, Action onEnd) : base(deliverData ? [1] : Array.Empty<Byte>()) => _onEnd = onEnd;

        public override ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
            {
                _onEnd();
            }

            return base.ReadAsync(buffer, CancellationToken.None);
        }
    }
}
