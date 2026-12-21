// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Uploads;

using FluentAssertions;
using LiteDB;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using NUnit.Framework;
using ShadowDrop.Api.Configuration;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Contracts;
using System.Net.Mime;

public sealed class UploadPersistenceServiceTests
{
    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldBindReservationAndCompletionToOwner()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        var ownerCredentialId = Guid.NewGuid();
        var foreignCredentialId = Guid.NewGuid();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var fileId = await repository.ReserveFileIdAsync(ownerCredentialId, CancellationToken.None);

        (await repository.TryClaimReservationAsync(fileId, foreignCredentialId, CancellationToken.None)).Should().BeFalse();
        (await repository.TryClaimReservationAsync(fileId, ownerCredentialId, CancellationToken.None)).Should().BeTrue();
        (await repository.TryCompleteReservationAsync(
            CreateRecord(fileId, "metadata/foreign.blob") with
            {
                OwnerCredentialId = foreignCredentialId
            },
            CancellationToken.None)).Should().BeFalse();
        (await repository.TryCompleteReservationAsync(
            CreateRecord(fileId, "metadata/owned.blob") with
            {
                OwnerCredentialId = ownerCredentialId
            },
            CancellationToken.None)).Should().BeTrue();

        var stored = await repository.GetAsync(fileId, CancellationToken.None);
        stored!.OwnerCredentialId.Should().Be(ownerCredentialId);
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldInitializeAndPersist_WhenDatabaseFileDoesNotExist()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        var record = CreateRecord(Guid.NewGuid(), "metadata/test.blob");

        File.Exists(options.Metadata.LiteDbPath).Should().BeFalse();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var reservedRecord = await ReserveAndCompleteAsync(repository, record);
        var storedRecord = await repository.GetAsync(reservedRecord.FileId, CancellationToken.None);

        File.Exists(options.Metadata.LiteDbPath).Should().BeTrue();
        new FileInfo(options.Metadata.LiteDbPath).Length.Should().BeGreaterThan(0);
        storedRecord.Should().BeEquivalentTo(reservedRecord);
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldPruneExpiredReservations_WhenReservingNewFileId()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var expiredReservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        ExpireReservation(options.Metadata.LiteDbPath, expiredReservationId);

        await repository.ReserveFileIdAsync(CancellationToken.None);

        using var verificationDatabase = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(expiredReservationId)).Should().BeNull();
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldReadLegacyOwnerlessRecords()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var record = await ReserveAndCompleteAsync(repository, CreateRecord(Guid.NewGuid(), "metadata/legacy.blob"));

        var stored = await repository.GetAsync(record.FileId, CancellationToken.None);

        stored.Should().NotBeNull();
        stored.OwnerCredentialId.Should().BeNull();
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldRejectClaimedReservationCompletion_WhenExpiredAfterClaim()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var reservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        var claimed = await repository.TryClaimReservationAsync(reservationId, CancellationToken.None);
        claimed.Should().BeTrue();

        ExpireReservation(options.Metadata.LiteDbPath, reservationId);

        var completed = await repository.TryCompleteReservationAsync(CreateRecord(reservationId, "metadata/claimed-expired.blob"), CancellationToken.None);

        completed.Should().BeFalse();
        using var verificationDatabase = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(reservationId)).Should().BeNull();
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldRejectExpiredClaimedReservationCompletion_AndPruneIt()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var reservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        (await repository.TryClaimReservationAsync(reservationId, CancellationToken.None)).Should().BeTrue();
        ExpireReservation(options.Metadata.LiteDbPath, reservationId);

        var completed = await repository.TryCompleteReservationAsync(CreateRecord(reservationId, "metadata/expired.blob"), CancellationToken.None);

        completed.Should().BeFalse();
        using var verificationDatabase = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(reservationId)).Should().BeNull();
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldRejectExpiredReservationClaim_AndPruneIt()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var expiredReservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        ExpireReservation(options.Metadata.LiteDbPath, expiredReservationId);

        var claimed = await repository.TryClaimReservationAsync(expiredReservationId, CancellationToken.None);

        claimed.Should().BeFalse();
        using var verificationDatabase = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(expiredReservationId)).Should().BeNull();
    }

    [Test]
    public async Task LiteDbUploadedFileMetadataRepository_ShouldRejectExpiredReservationCompletion_AndPruneItWithoutNewReservation()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();

        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var expiredReservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        ExpireReservation(options.Metadata.LiteDbPath, expiredReservationId);

        var completed = await repository.TryCompleteReservationAsync(CreateRecord(expiredReservationId, "metadata/expired.blob"), CancellationToken.None);

        completed.Should().BeFalse();
        using var verificationDatabase = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)verificationDatabase.GetCollection("uploaded_files").FindById(expiredReservationId)).Should().BeNull();
    }

    [Test]
    public async Task LiteDbRelease_ShouldRemoveExpiredClaim()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var id = await repository.ReserveFileIdAsync(CancellationToken.None);
        (await repository.TryClaimReservationAsync(id, CancellationToken.None)).Should().BeTrue();
        ExpireReservation(options.Metadata.LiteDbPath, id);
        await repository.ReleaseClaimAsync(id, CancellationToken.None);
        using var database = new LiteDatabase(options.Metadata.LiteDbPath);
        ((Object?)database.GetCollection("uploaded_files").FindById(id)).Should().BeNull();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PersistAsync_ShouldPreserveBlob_WhenCompletionThrows(Boolean committed)
    {
        var error = new IOException("Completion reply lost");
        var store = new PersistenceDouble
        {
            Commit = committed,
            CompletionError = error
        };
        var logger = new FakeLogger<UploadPersistenceService>();
        var sut = new UploadPersistenceService(store, store, logger);
        var request = CreateRequest(Guid.NewGuid());

        var act = () => sut.PersistAsync(request, CreateCiphertextStream(), CancellationToken.None);
        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(error);
        store.Events.Should().Equal("saved", "completion");
        store.HasBlob.Should().BeTrue();
        (store.Record is not null).Should().Be(committed);
        logger.Collector.GetSnapshot().Should().Contain(entry => entry.Level == LogLevel.Error && entry.Exception == error
                                                                                               && entry.Message.Contains(request.FileId.ToString()) &&
                                                                                               entry.Message.Contains(store.Key));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PersistAsync_ShouldOnlyCompensateCancellationBeforeCompletion(Boolean cancelBefore)
    {
        using var cancellation = new CancellationTokenSource();
        var store = new PersistenceDouble();
        if (cancelBefore)
        {
            store.AfterSave = cancellation.Cancel;
        }
        else
        {
            store.OnCompletion = cancellation.Cancel;
        }

        var sut = new UploadPersistenceService(store, store, NullLogger<UploadPersistenceService>.Instance);
        var token = cancellation.Token;
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), CreateCiphertextStream(), token);
        if (cancelBefore)
        {
            var pending = new TaskCompletionSource<UploadCompensationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            store.Compensation = pending.Task;
            var upload = act();
            store.Events.Should().Equal("saved", "compensating");
            pending.SetResult(UploadCompensationResult.Confirmed);
            Func<Task> wait = () => upload;
            await wait.Should().ThrowAsync<OperationCanceledException>();
            store.Events.Should().Equal("saved", "compensating", "compensated", "release");
            store.HasBlob.Should().BeFalse();
        }
        else
        {
            await act();
            store.Events.Should().Equal("saved", "completion");
            store.Record.Should().NotBeNull();
            store.HasBlob.Should().BeTrue();
        }

        store.Tokens.Should().OnlyContain(value => value == CancellationToken.None);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PersistAsync_ShouldWarnOnlyWhenGridFsCancellationRetainsClaim(Boolean delivered)
    {
        using var cancellation = new CancellationTokenSource();
        Action cancel = cancellation.Cancel;
        var bucket = new TestGridFsBucket
        {
            Upload = async (source, token) =>
            {
                if (delivered)
                {
                    (await source.ReadAsync(new Byte[1], token)).Should().Be(1);
                }

                cancel();
                await source.CopyToAsync(Stream.Null, token);
                throw new InvalidOperationException("The wrapper missed cancellation.");
            }
        };
        var storage = new MongoGridFsBlobStorage(bucket, NullLogger<MongoGridFsBlobStorage>.Instance);
        var store = new PersistenceDouble();
        var logger = new FakeLogger<UploadPersistenceService>();
        var sut = new UploadPersistenceService(storage, store, logger);
        var request = CreateRequest(Guid.NewGuid());
        var requestToken = cancellation.Token;
        var act = () => sut.PersistAsync(request, CreateCiphertextStream(), requestToken);

        (await act.Should().ThrowAsync<OperationCanceledException>()).Which.CancellationToken.Should().Be(requestToken);
        store.Released.Should().Be(!delivered);
        var warnings = logger.Collector.GetSnapshot().Where(entry => entry.Level == LogLevel.Warning).ToArray();
        if (delivered)
        {
            var warning = warnings.Should().ContainSingle().Which;
            warning.StructuredState.Should().Contain(pair => pair.Key == "FileId" && pair.Value == request.FileId.ToString());
            warning.Message.Should().Contain("Retaining upload claim until expiry").And.Contain("Retries with the same file ID will be rejected");
        }
        else
        {
            warnings.Should().BeEmpty();
        }
    }

    [Test]
    public async Task PersistAsync_ShouldRetainClaimAfterGridFsWriteError_WhenFailureLoggingThrows()
    {
        var store = new PersistenceDouble();
        var error = new IOException("GridFS write failed");
        var bucket = new TestGridFsBucket
        {
            Upload = async (source, token) =>
            {
                (await source.ReadAsync(new Byte[1], token)).Should().Be(1);
                throw error;
            }
        };
        var storage = new MongoGridFsBlobStorage(bucket, ThrowingLogger<MongoGridFsBlobStorage>());
        var sut = new UploadPersistenceService(storage, store, ThrowingLogger<UploadPersistenceService>());
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), CreateCiphertextStream(), CancellationToken.None);

        (await act.Should().ThrowAsync<IOException>()).Which.Should().BeSameAs(error);
        UploadFailure.ShouldRetainClaim(error).Should().BeTrue();
        store.Events.Should().BeEmpty();
    }

    [Test]
    public async Task PersistAsync_ShouldRetainClaimAfterLocalCleanupError_WhenFailureLoggingThrows()
    {
        await using var fixture = new UploadPersistenceFixture();
        var store = new PersistenceDouble();
        var storage = new LocalBlobStorage(fixture.CreateOptions(), ThrowingLogger<LocalBlobStorage>(), _ => throw new IOException("delete failed"), Directory.Delete);
        var sut = new UploadPersistenceService(storage, store, ThrowingLogger<UploadPersistenceService>());
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), new CancelingStream(CreateCiphertext()), CancellationToken.None);

        var failure = (await act.Should().ThrowAsync<OperationCanceledException>()).Which;
        failure.Message.Should().Be("Simulated interrupted request body.");
        UploadFailure.ShouldRetainClaim(failure).Should().BeTrue();
        store.Events.Should().BeEmpty();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PersistAsync_ShouldPreserveRejectionAndAttemptCleanup_WhenFailureLoggingThrows(Boolean deleteFails)
    {
        var store = new PersistenceDouble
        {
            Commit = false,
            ReleaseError = new IOException("release failed")
        };
        if (deleteFails)
        {
            store.Compensation = Task.FromException<UploadCompensationResult>(new TimeoutException());
        }

        var sut = new UploadPersistenceService(store, store, ThrowingLogger<UploadPersistenceService>());
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), CreateCiphertextStream(), CancellationToken.None);
        await act.Should().ThrowAsync<UploadValidationException>();
        if (deleteFails)
        {
            store.Events.Should().Equal("saved", "completion", "compensating");
        }
        else
        {
            store.Events.Should().Equal("saved", "completion", "compensating", "compensated", "release");
        }
    }

    [Test]
    public async Task PersistAsync_ShouldPreserveCompletionException_WhenFailureLoggingThrows()
    {
        var error = new TimeoutException();
        var store = new PersistenceDouble
        {
            CompletionError = error
        };
        var sut = new UploadPersistenceService(store, store, ThrowingLogger<UploadPersistenceService>());
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), CreateCiphertextStream(), CancellationToken.None);
        (await act.Should().ThrowAsync<TimeoutException>()).Which.Should().BeSameAs(error);
        store.Events.Should().Equal("saved", "completion");
    }

    [Test]
    public async Task PersistAsync_ShouldNeverRollBackAfterCompletion_WhenSuccessLoggingFails()
    {
        var store = new PersistenceDouble();
        var logger = new FakeLogger<UploadPersistenceService>(message =>
        {
            if (message.Contains("Upload completed"))
            {
                throw new IOException($"Log failure for {message}");
            }
        });
        var sut = new UploadPersistenceService(store, store, logger);
        var act = () => sut.PersistAsync(CreateRequest(Guid.NewGuid()), CreateCiphertextStream(), CancellationToken.None);
        await act.Should().ThrowAsync<IOException>().WithMessage("Log failure for *Upload completed*");
        store.Events.Should().Equal("saved", "completion");
        store.Record.Should().NotBeNull();
        store.HasBlob.Should().BeTrue();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PersistAsync_ShouldPreserveRejection_WhenReleaseFails(Boolean released)
    {
        var error = new IOException("Release error");
        var store = new PersistenceDouble
        {
            Commit = false,
            ReleaseError = error,
            ReleaseBeforeFailure = released
        };
        var logger = new FakeLogger<UploadPersistenceService>();
        var sut = new UploadPersistenceService(store, store, logger);
        var request = CreateRequest(Guid.NewGuid());

        var act = () => sut.PersistAsync(request, CreateCiphertextStream(), CancellationToken.None);
        await act.Should().ThrowAsync<UploadValidationException>();
        store.Events.Should().Equal("saved", "completion", "compensating", "compensated", "release");
        store.Released.Should().Be(released);
        logger.Collector.GetSnapshot().Should().Contain(entry => entry.Level == LogLevel.Error && entry.Exception == error
                                                                                               && entry.Message.Contains(request.FileId.ToString()) &&
                                                                                               entry.Message.Contains("uncertain"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task PersistAsync_ShouldRetainClaim_WhenCompensationIsUnconfirmed(Boolean timedOut)
    {
        var error = new TimeoutException();
        var store = new PersistenceDouble
        {
            Commit = false,
            Compensation = timedOut ? Task.FromException<UploadCompensationResult>(error) : Task.FromResult(UploadCompensationResult.Uncertain)
        };
        var logger = new FakeLogger<UploadPersistenceService>();
        var sut = new UploadPersistenceService(store, store, logger);
        var request = CreateRequest(Guid.NewGuid());

        var act = () => sut.PersistAsync(request, CreateCiphertextStream(), CancellationToken.None);
        var rejection = (await act.Should().ThrowAsync<UploadValidationException>()).Which;
        store.Events.Should().NotContain("release");
        var entries = logger.Collector.GetSnapshot();
        entries.Should().Contain(entry => entry.Exception == rejection);
        entries.Should().Contain(entry => entry.Level == LogLevel.Error && entry.Message.Contains(store.Key)
                                                                        && entry.Message.Contains(request.FileId.ToString()) && (!timedOut || entry.Exception == error));
    }

    [Test]
    public async Task LocalStorage_ShouldPropagateRemovalErrors_ButIgnorePruningFailures()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        var logger = new FakeLogger<LocalBlobStorage>();
        var storage = new LocalBlobStorage(options, logger, File.Delete, _ => throw new IOException("prune"));
        var denied = new LocalBlobStorage(options, logger, _ => throw new UnauthorizedAccessException(), Directory.Delete);
        var id = Guid.NewGuid();
        var descriptor = await storage.SaveAsync(id, CreateCiphertextStream(), CancellationToken.None);
        var duplicate = () => storage.SaveAsync(id, CreateCiphertextStream(), CancellationToken.None);
        await duplicate.Should().ThrowAsync<IOException>();
        var compensate = () => denied.CompensateUploadAsync(descriptor.BlobKey, CancellationToken.None);
        await compensate.Should().ThrowAsync<UnauthorizedAccessException>();
        (await storage.DeleteIfExistsAsync(descriptor.BlobKey, CancellationToken.None)).Should().BeTrue();
        logger.Collector.GetSnapshot().Should().Contain(e => e.Level == LogLevel.Warning && e.Exception is IOException);
        (await storage.DeleteIfExistsAsync(descriptor.BlobKey, CancellationToken.None)).Should().BeFalse();
    }

    [Test]
    public async Task PersistAsync_ShouldDeletePartialBlobAndReleaseClaim_WhenUploadIsCanceled()
    {
        await using var fixture = new UploadPersistenceFixture();
        var options = fixture.CreateOptions();
        var blobStorage = new LocalBlobStorage(options, NullLogger<LocalBlobStorage>.Instance);
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var sut = new UploadPersistenceService(blobStorage, repository, NullLogger<UploadPersistenceService>.Instance);
        var request = await CreateReservedRequestAsync(repository);
        await using var content = new CancelingStream(CreateCiphertext());

        // The assertion below awaits the delegate before the content stream is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = async () => await sut.PersistAsync(request, content, CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        Directory.EnumerateFiles(options.Storage.LocalRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        (await repository.TryClaimReservationAsync(request.FileId, CancellationToken.None)).Should().BeTrue();
    }

    [Test]
    public async Task PersistAsync_ShouldLogCompletionWithSizesButNoSecretMaterial()
    {
        await using var fixture = new UploadPersistenceFixture();
        await using var content = CreateCiphertextStream();
        var options = fixture.CreateOptions();
        var blobStorage = new LocalBlobStorage(options, NullLogger<LocalBlobStorage>.Instance);
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var collector = new FakeLogCollector();
        var sut = new UploadPersistenceService(blobStorage, repository, new FakeLogger<UploadPersistenceService>(collector));
        var request = await CreateReservedRequestAsync(repository);

        var result = await sut.PersistAsync(request, content, CancellationToken.None);

        var logRecords = collector.GetSnapshot();
        logRecords.Should().Contain(logRecord => logRecord.Level == LogLevel.Information && logRecord.Message.Contains("Upload completed"));
        var completionRecord = logRecords.Single(logRecord => logRecord.Message.Contains("Upload completed"));
        var values = completionRecord.StructuredState!.Select(pair => pair.Value).ToArray();
        values.Should().NotContain(value => value != null && value.Contains(request.KdfSaltBase64));
        values.Should().NotContain(value => value != null && value.Contains(request.PlaintextSha256!));
        values.Should().NotContain(value => value != null && value.Contains(request.OriginalFileName));
        completionRecord.StructuredState.Should().Contain(pair => pair.Key == "FileId" && pair.Value == result.FileId.ToString());
    }

    [Test]
    public async Task PersistAsync_ShouldRejectCompletedFileIdWithoutDeletingExistingBlob()
    {
        await using var fixture = new UploadPersistenceFixture();
        await using var initialContent = CreateCiphertextStream();
        await using var duplicateContent = new MemoryStream(Enumerable.Repeat((Byte)99, 32).ToArray(), false);
        var options = fixture.CreateOptions();
        var blobStorage = new LocalBlobStorage(options, NullLogger<LocalBlobStorage>.Instance);
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var sut = new UploadPersistenceService(blobStorage, repository, NullLogger<UploadPersistenceService>.Instance);
        var request = await CreateReservedRequestAsync(repository);

        var initialResult = await sut.PersistAsync(request, initialContent, CancellationToken.None);
        var storedRecord = await repository.GetAsync(initialResult.FileId, CancellationToken.None);
        storedRecord.Should().NotBeNull();
        var blobPath = Path.Combine(options.Storage.LocalRoot, storedRecord.BlobKey);
        var originalBlob = await File.ReadAllBytesAsync(blobPath);

        // The assertion below awaits the delegate before the content stream is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = async () => await sut.PersistAsync(request, duplicateContent, CancellationToken.None);

        await act.Should().ThrowAsync<UploadValidationException>()
                 .WithMessage("The file id is invalid or no longer available.");
        (await File.ReadAllBytesAsync(blobPath)).Should().Equal(originalBlob);
    }

    [Test]
    public async Task PersistAsync_ShouldRejectConcurrentUploadAfterAtomicClaim_WithoutCallingBlobStorageTwice()
    {
        var fileId = Guid.NewGuid();
        var repository = new AtomicClaimMetadataRepository(fileId);
        var blobStorage = new BlockingBlobStorage();
        var sut = new UploadPersistenceService(blobStorage, repository, NullLogger<UploadPersistenceService>.Instance);
        var request = CreateRequest(fileId);
        await using var firstContent = CreateCiphertextStream();
        await using var secondContent = CreateCiphertextStream();

        var firstUploadTask = sut.PersistAsync(request, firstContent, CancellationToken.None);
        await blobStorage.SaveStarted.Task;

        // The assertion below awaits the delegate before the content stream is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var secondAttempt = async () => await sut.PersistAsync(request, secondContent, CancellationToken.None);

        await secondAttempt.Should().ThrowAsync<UploadValidationException>()
                           .WithMessage("The file id is invalid or no longer available.");
        blobStorage.SaveCallCount.Should().Be(1);

        blobStorage.AllowSaveToFinish.TrySetResult();
        var result = await firstUploadTask;

        result.FileId.Should().Be(fileId);
        repository.IsCompleted.Should().BeTrue();
    }

    [Test]
    public async Task PersistAsync_ShouldRejectExpiredReservation_AndNotPersistBlob()
    {
        await using var fixture = new UploadPersistenceFixture();
        await using var content = CreateCiphertextStream();
        var options = fixture.CreateOptions();
        var blobStorage = new LocalBlobStorage(options, NullLogger<LocalBlobStorage>.Instance);
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var sut = new UploadPersistenceService(blobStorage, repository, NullLogger<UploadPersistenceService>.Instance);
        var expiredReservationId = await repository.ReserveFileIdAsync(CancellationToken.None);
        ExpireReservation(options.Metadata.LiteDbPath, expiredReservationId);

        // The assertion below awaits the delegate before the content stream is disposed.
        // ReSharper disable once AccessToDisposedClosure
        var act = async () => await sut.PersistAsync(CreateRequest(expiredReservationId), content, CancellationToken.None);

        await act.Should().ThrowAsync<UploadValidationException>()
                 .WithMessage("The file id is invalid or no longer available.");
        Directory.EnumerateFiles(options.Storage.LocalRoot, "*", SearchOption.AllDirectories).Should().BeEmpty();
        (await repository.GetAsync(expiredReservationId, CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task PersistAsync_ShouldWriteEncryptedBlobAndMetadata_WithRestrictivePermissions()
    {
        await using var fixture = new UploadPersistenceFixture();
        await using var content = CreateCiphertextStream();
        var options = fixture.CreateOptions();
        var blobStorage = new LocalBlobStorage(options, NullLogger<LocalBlobStorage>.Instance);
        using var repository = new LiteDbUploadedFileMetadataRepository(options, NullLogger<LiteDbUploadedFileMetadataRepository>.Instance);
        var sut = new UploadPersistenceService(blobStorage, repository, NullLogger<UploadPersistenceService>.Instance);
        var request = await CreateReservedRequestAsync(repository);

        var result = await sut.PersistAsync(request, content, CancellationToken.None);
        var storedRecord = await repository.GetAsync(result.FileId, CancellationToken.None);

        storedRecord.Should().NotBeNull();
        storedRecord.FileId.Should().Be(request.FileId);
        storedRecord.OriginalFileName.Should().Be(request.OriginalFileName);
        storedRecord.BlobKey.Should().NotContain(request.OriginalFileName);
        storedRecord.KdfSaltBase64.Should().Be(request.KdfSaltBase64);
        storedRecord.PlaintextSha256.Should().Be(request.PlaintextSha256);

        var blobPath = Path.Combine(options.Storage.LocalRoot, storedRecord.BlobKey);
        File.Exists(blobPath).Should().BeTrue();
        var blobContent = await File.ReadAllBytesAsync(blobPath);
        blobContent.Should().Equal(CreateCiphertext());

        if (!OperatingSystem.IsWindows())
        {
            File.GetUnixFileMode(blobPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.GetUnixFileMode(options.Metadata.LiteDbPath).Should().Be(UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private static ILogger<T> ThrowingLogger<T>() => new FakeLogger<T>(_ => throw new InvalidOperationException("log failure"));

    private static Byte[] CreateCiphertext() => Enumerable.Range(0, 256).Select(value => (Byte)value).ToArray();

    private static Stream CreateCiphertextStream() => new MemoryStream(CreateCiphertext(), false);

    private static UploadedFileRecord CreateRecord(Guid fileId, String blobKey) =>
        new(fileId,
            blobKey,
            "document.enc",
            128,
            CreateCiphertext().LongLength,
            MediaTypeNames.Application.Octet,
            FormatConstants.EncryptionFormatVersion,
            FormatConstants.Aes256GcmAlgorithmId,
            64,
            2,
            Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (Byte)value).ToArray()),
            new String('a', 64));

    private static UploadPersistenceRequest CreateRequest(Guid fileId) =>
        new(fileId,
            "document.enc",
            128,
            CreateCiphertext().LongLength,
            MediaTypeNames.Application.Octet,
            FormatConstants.EncryptionFormatVersion,
            FormatConstants.Aes256GcmAlgorithmId,
            64,
            2,
            Convert.ToBase64String(Enumerable.Range(0, 32).Select(value => (Byte)value).ToArray()),
            new String('a', 64));

    private static async Task<UploadPersistenceRequest> CreateReservedRequestAsync(IUploadedFileMetadataRepository repository)
    {
        var fileId = await repository.ReserveFileIdAsync(CancellationToken.None);
        return CreateRequest(fileId);
    }

    private static void ExpireReservation(String databasePath, Guid fileId)
    {
        using var database = new LiteDatabase(databasePath);
        var collection = database.GetCollection("uploaded_files");
        var document = collection.FindById(fileId);
        ((Object?)document).Should().NotBeNull();
        document["ReservedAtUnixTimeMilliseconds"] = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds();
        collection.Update(document);
    }

    private static async Task<UploadedFileRecord> ReserveAndCompleteAsync(IUploadedFileMetadataRepository repository, UploadedFileRecord record)
    {
        var reservedFileId = await repository.ReserveFileIdAsync(CancellationToken.None);
        (await repository.TryClaimReservationAsync(reservedFileId, CancellationToken.None)).Should().BeTrue();
        var reservedRecord = record with
        {
            FileId = reservedFileId
        };
        var completed = await repository.TryCompleteReservationAsync(reservedRecord, CancellationToken.None);
        completed.Should().BeTrue();
        return reservedRecord;
    }

    private sealed class AtomicClaimMetadataRepository : IUploadedFileMetadataRepository
    {
        private readonly Guid _reservedFileId;

        private readonly Lock _syncRoot = new();
        private Boolean _claimReleased;
        private Boolean _claimed;

        public AtomicClaimMetadataRepository(Guid reservedFileId)
        {
            _reservedFileId = reservedFileId;
        }

        public Boolean IsCompleted { get; private set; }

        public Task<Int32> GetActivePendingReservationCountAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<UploadedFileRecord?> GetAsync(Guid fileId, CancellationToken cancellationToken) => Task.FromResult<UploadedFileRecord?>(null);

        public Task<UploadedFileStorageStats> GetStorageStatsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseClaimAsync(Guid fileId, CancellationToken cancellationToken)
        {
            lock (_syncRoot)
            {
                if (fileId == _reservedFileId && _claimed && !IsCompleted)
                {
                    _claimed = false;
                    _claimReleased = true;
                }
            }

            return Task.CompletedTask;
        }

        public Task<Guid> ReserveFileIdAsync(CancellationToken cancellationToken) => Task.FromResult(_reservedFileId);

        public Task<Boolean> TryClaimReservationAsync(Guid fileId, CancellationToken cancellationToken)
        {
            lock (_syncRoot)
            {
                if (fileId != _reservedFileId || _claimed || IsCompleted || _claimReleased)
                {
                    return Task.FromResult(false);
                }

                _claimed = true;
                return Task.FromResult(true);
            }
        }

        public Task<Boolean> TryCompleteReservationAsync(UploadedFileRecord record, CancellationToken cancellationToken)
        {
            lock (_syncRoot)
            {
                if (record.FileId != _reservedFileId || !_claimed || _claimReleased)
                {
                    return Task.FromResult(false);
                }

                _claimed = false;
                IsCompleted = true;
                return Task.FromResult(true);
            }
        }
    }

    private sealed class BlockingBlobStorage : IBlobStorage
    {
        public TaskCompletionSource AllowSaveToFinish { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Int32 SaveCallCount { get; private set; }
        public TaskCompletionSource SaveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken) => throw new NotSupportedException();

        public async Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken)
        {
            SaveCallCount++;
            SaveStarted.TrySetResult();
            await AllowSaveToFinish.Task.WaitAsync(cancellationToken);
            return new UploadBlobDescriptor($"blob/{fileId:N}.blob", encryptedContent.Length);
        }
    }

    private sealed class CancelingStream : MemoryStream
    {
        private Boolean _hasRead;

        public CancelingStream(Byte[] content)
            : base(content, false) { }

        public override ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_hasRead)
            {
                throw new OperationCanceledException("Simulated interrupted request body.");
            }

            _hasRead = true;
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 32)], cancellationToken);
        }
    }

    private sealed class PersistenceDouble : IUploadedFileMetadataRepository, IBlobStorage
    {
        public Action? AfterSave { get; set; }
        public Boolean Commit { get; init; } = true;
        public Task<UploadCompensationResult> Compensation { get; set; } = Task.FromResult(UploadCompensationResult.Confirmed);
        public Exception? CompletionError { get; init; }
        public List<String> Events { get; } = [];
        public Boolean HasBlob { get; private set; }
        public String Key => "test-blob";
        public Action? OnCompletion { get; set; }
        public UploadedFileRecord? Record { get; private set; }
        public Boolean ReleaseBeforeFailure { get; init; }
        public Exception? ReleaseError { get; init; }
        public Boolean Released { get; private set; }
        public List<CancellationToken> Tokens { get; } = [];

        public async Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            Events.Add("compensating");
            var result = await Compensation;
            HasBlob = result != UploadCompensationResult.Confirmed;
            Events.Add("compensated");
            return result;
        }

        public Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken)
        {
            Events.Add("saved");
            HasBlob = true;
            AfterSave?.Invoke();
            return Task.FromResult(new UploadBlobDescriptor(Key, encryptedContent.Length));
        }

        public Task<Int32> GetActivePendingReservationCountAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UploadedFileRecord?> GetAsync(Guid fileId, CancellationToken cancellationToken) => Task.FromResult(Record);
        public Task<UploadedFileStorageStats> GetStorageStatsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseClaimAsync(Guid fileId, CancellationToken cancellationToken)
        {
            Events.Add("release");
            Tokens.Add(cancellationToken);
            if (ReleaseError is not null)
            {
                Released = ReleaseBeforeFailure;
                throw ReleaseError;
            }

            Released = true;
            return Task.CompletedTask;
        }

        public Task<Guid> ReserveFileIdAsync(CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());
        public Task<Boolean> TryClaimReservationAsync(Guid fileId, CancellationToken cancellationToken) => Task.FromResult(true);

        public Task<Boolean> TryCompleteReservationAsync(UploadedFileRecord record, CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            Events.Add("completion");
            OnCompletion?.Invoke();
            Record = Commit ? record : null;
            return CompletionError is null ? Task.FromResult(Commit) : throw CompletionError;
        }
    }

    private sealed class UploadPersistenceFixture : IAsyncDisposable
    {
        private readonly String _rootDirectory = Path.Combine(TestContext.CurrentContext.WorkDirectory,
                                                              "artifacts",
                                                              "upload-tests",
                                                              Guid.NewGuid().ToString("N"));

        public UploadPersistenceFixture()
        {
            Directory.CreateDirectory(_rootDirectory);
        }

        public ShadowDropOptions CreateOptions() =>
            new()
            {
                Metadata = new MetadataOptions
                {
                    LiteDbPath = Path.Combine(_rootDirectory, "metadata", "shadowdrop.db")
                },
                Storage = new StorageOptions
                {
                    LocalRoot = Path.Combine(_rootDirectory, "storage")
                }
            };

        public ValueTask DisposeAsync()
        {
            if (Directory.Exists(_rootDirectory))
            {
                Directory.Delete(_rootDirectory, true);
            }

            return ValueTask.CompletedTask;
        }
    }
}
