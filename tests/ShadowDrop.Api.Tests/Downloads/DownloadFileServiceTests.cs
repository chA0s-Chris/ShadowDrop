// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Tests.Downloads;

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using NUnit.Framework;
using ShadowDrop.Api.Downloads;
using ShadowDrop.Api.Shares;
using ShadowDrop.Api.Uploads;
using ShadowDrop.Contracts;
using ShadowDrop.Crypto;
using System.Reflection;
using System.Security.Cryptography;

public sealed class DownloadFileServiceTests
{
    [Test]
    public async Task DirectHttpDecryptingStreamCreateAsync_ShouldZeroShareSecretWhenInitializationFails()
    {
        var fileId = Guid.NewGuid();
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var uploadedFile = new UploadedFileRecord(fileId,
                                                  "blob-key",
                                                  "cipher.bin",
                                                  payload.Plaintext.LongLength,
                                                  payload.Ciphertext.LongLength,
                                                  "application/octet-stream",
                                                  FormatConstants.EncryptionFormatVersion,
                                                  FormatConstants.Aes256GcmAlgorithmId,
                                                  payload.ChunkSize,
                                                  payload.ChunkCount,
                                                  payload.KdfSaltBase64,
                                                  payload.PlaintextSha256);
        var wrongShareSecret = Enumerable.Repeat((Byte)42, 32).ToArray();

        var act = async () => await CreateDirectHttpDecryptingStreamAsync(encryptedStream,
                                                                          uploadedFile,
                                                                          wrongShareSecret,
                                                                          CancellationToken.None);

        await act.Should().ThrowAsync<CryptographicException>();
        wrongShareSecret.Should().OnlyContain(value => value == 0);
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task DirectHttpDecryptingStreamDisposeAsync_ShouldZeroRetainedContentKeyAndShareSecret()
    {
        var fileId = Guid.NewGuid();
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var uploadedFile = new UploadedFileRecord(fileId,
                                                  "blob-key",
                                                  "cipher.bin",
                                                  payload.Plaintext.LongLength,
                                                  payload.Ciphertext.LongLength,
                                                  "application/octet-stream",
                                                  FormatConstants.EncryptionFormatVersion,
                                                  FormatConstants.Aes256GcmAlgorithmId,
                                                  payload.ChunkSize,
                                                  payload.ChunkCount,
                                                  payload.KdfSaltBase64,
                                                  payload.PlaintextSha256);
        var shareSecret = Convert.FromBase64String(payload.KeyMaterialBase64);

        var stream = await CreateDirectHttpDecryptingStreamAsync(encryptedStream,
                                                                 uploadedFile,
                                                                 shareSecret,
                                                                 CancellationToken.None);
        var contentKey = GetPrivateField<ContentKey>(stream, "_contentKey");
        var keyMaterial = GetContentKeyBytes(contentKey);

        keyMaterial.Should().Contain(value => value != 0);

        await stream.DisposeAsync();

        shareSecret.Should().OnlyContain(value => value == 0);
        keyMaterial.Should().OnlyContain(value => value == 0);
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task DirectHttpDecryptingStreamDispose_ShouldZeroRetainedContentKeyAndShareSecret()
    {
        var fileId = Guid.NewGuid();
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var uploadedFile = new UploadedFileRecord(fileId,
                                                  "blob-key",
                                                  "cipher.bin",
                                                  payload.Plaintext.LongLength,
                                                  payload.Ciphertext.LongLength,
                                                  "application/octet-stream",
                                                  FormatConstants.EncryptionFormatVersion,
                                                  FormatConstants.Aes256GcmAlgorithmId,
                                                  payload.ChunkSize,
                                                  payload.ChunkCount,
                                                  payload.KdfSaltBase64,
                                                  payload.PlaintextSha256);
        var shareSecret = Convert.FromBase64String(payload.KeyMaterialBase64);

        var stream = await CreateDirectHttpDecryptingStreamAsync(encryptedStream,
                                                                 uploadedFile,
                                                                 shareSecret,
                                                                 CancellationToken.None);
        var contentKey = GetPrivateField<ContentKey>(stream, "_contentKey");
        var keyMaterial = GetContentKeyBytes(contentKey);

        stream.Dispose();

        shareSecret.Should().OnlyContain(value => value == 0);
        keyMaterial.Should().OnlyContain(value => value == 0);
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task DirectHttpDecryptingStream_ShouldReuseDerivedContentKeyAcrossChunks()
    {
        var fileId = Guid.NewGuid();
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var shareSecret = Convert.FromBase64String(payload.KeyMaterialBase64);

        await using var decryptingStream = await CreateDirectHttpDecryptingStreamAsync(encryptedStream,
                                                                                       CreateUploadedFileRecord(fileId, payload),
                                                                                       shareSecret,
                                                                                       CancellationToken.None);
        var initialContentKey = GetPrivateField<ContentKey>(decryptingStream, "_contentKey");

        var firstReadBuffer = new Byte[payload.ChunkSize - 5];
        var secondReadBuffer = new Byte[payload.ChunkSize];
        var firstRead = await decryptingStream.ReadAsync(firstReadBuffer, CancellationToken.None);
        var secondRead = await decryptingStream.ReadAsync(secondReadBuffer, CancellationToken.None);

        firstRead.Should().Be(firstReadBuffer.Length);
        secondRead.Should().Be(secondReadBuffer.Length);
        GetPrivateField<ContentKey>(decryptingStream, "_contentKey").Should().BeSameAs(initialContentKey);
        GetContentKeyBytes(initialContentKey).Should().Contain(value => value != 0);
    }

    [Test]
    public async Task ResolveAsync_ShouldDecryptDirectHttpContentWithoutBufferingFullPlaintext()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   payload.Plaintext.LongLength,
                                   payload.Ciphertext.LongLength,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   payload.ChunkSize,
                                   payload.ChunkCount,
                                   payload.KdfSaltBase64,
                                   payload.PlaintextSha256));
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                payload.KeyMaterialBase64,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Success);
        result.Resolution.Should().NotBeNull();
        result.Resolution.ContentStream.Should().NotBeOfType<MemoryStream>();
        encryptedStream.Position.Should().Be(payload.ChunkSize + 16);

        var buffer = new Byte[19];
        await using var plaintextStream = result.Resolution.ContentStream;
        using var plaintext = new MemoryStream();
        while (true)
        {
            var bytesRead = await plaintextStream.ReadAsync(buffer, CancellationToken.None);
            if (bytesRead == 0)
            {
                break;
            }

            await plaintext.WriteAsync(buffer.AsMemory(0, bytesRead), CancellationToken.None);
        }

        plaintext.ToArray().Should().Equal(payload.Plaintext);
        encryptedStream.Position.Should().Be(payload.Ciphertext.LongLength);
        // Disposing explicitly is the action under test; the using still cleans up when an earlier assertion fails.
        // ReSharper disable once DisposeOnUsingVariable
        await plaintextStream.DisposeAsync();
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task ResolveAsync_ShouldDecryptDirectHttpRangeEndingBeforeActualFinalChunk()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                payload.KeyMaterialBase64,
                                                                new RequestedByteRange(64, 79)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Success);
        result.Resolution.Should().NotBeNull();
        await using var plaintextStream = result.Resolution.ContentStream;
        using var plaintext = new MemoryStream();
        await plaintextStream.CopyToAsync(plaintext, CancellationToken.None);

        plaintext.ToArray().Should().Equal(payload.Plaintext.Skip(64).Take(16));
    }

    [Test]
    public async Task ResolveAsync_ShouldDisposeEncryptedStreamWhenDirectHttpStreamCreationFails()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   payload.Plaintext.LongLength,
                                   payload.Ciphertext.LongLength,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   payload.ChunkSize,
                                   payload.ChunkCount,
                                   payload.KdfSaltBase64,
                                   payload.PlaintextSha256));
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                Convert.ToBase64String(Enumerable.Repeat((Byte)42, 32).ToArray()),
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRequest);
        result.Resolution.Should().BeNull();
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task ResolveAsync_ShouldLogWarningWithoutTokenValues_WhenBearerTokenIsWrong()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "valid-share-token";
        var correctBearerToken = "correct-bearer-token-12345";
        var wrongBearerToken = "wrong-bearer-token-67890";
        var shareId = Guid.NewGuid();
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(shareId,
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            new DownloadBearerTokenRecord(TokenHashing.ComputeHashBase64(correctBearerToken), DateTimeOffset.UtcNow.AddHours(1)),
                            [new ShareFileEntryRecord(fileId, "file.bin", null)]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "file.bin",
                                   128,
                                   160,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   64,
                                   2,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)value).ToArray()),
                                   new String('a', 64)));
        var blobStorage = new StubBlobStorage(new MemoryStream([], false));
        var collector = new FakeLogCollector();
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System,
                                          new FakeLogger<DownloadFileService>(collector));

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                wrongBearerToken,
                                                                null,
                                                                null,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Forbidden);
        var logRecords = collector.GetSnapshot();
        logRecords.Should().ContainSingle();
        logRecords[0].Level.Should().Be(LogLevel.Warning);
        logRecords[0].StructuredState.Should().Contain(pair => pair.Key == "ShareId" && pair.Value == shareId.ToString());
        var values = logRecords[0].StructuredState!.Select(pair => pair.Value).ToArray();
        values.Should().NotContain(value => value != null && value.Contains(wrongBearerToken));
        values.Should().NotContain(value => value != null && value.Contains(correctBearerToken));
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnForbidden_WhenBearerTokenIsExpired()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "valid-share-token";
        var bearerToken = "valid-bearer-token-12345";
        var now = DateTimeOffset.UtcNow;
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            now,
                            now.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            new DownloadBearerTokenRecord(TokenHashing.ComputeHashBase64(bearerToken), now.AddMinutes(-5)),
                            [new ShareFileEntryRecord(fileId, "file.bin", null)]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "file.bin",
                                   128,
                                   160,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   64,
                                   2,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)value).ToArray()),
                                   new String('a', 64)));
        var blobStorage = new StubBlobStorage(new MemoryStream([], false));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                bearerToken,
                                                                null,
                                                                null,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Forbidden);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnForbidden_WhenBearerTokenIsWrong()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "valid-share-token";
        var correctBearerToken = "correct-bearer-token-12345";
        var wrongBearerToken = "wrong-bearer-token-67890";
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            new DownloadBearerTokenRecord(TokenHashing.ComputeHashBase64(correctBearerToken), DateTimeOffset.UtcNow.AddHours(1)),
                            [new ShareFileEntryRecord(fileId, "file.bin", null)]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "file.bin",
                                   128,
                                   160,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   64,
                                   2,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)value).ToArray()),
                                   new String('a', 64)));
        var blobStorage = new StubBlobStorage(new MemoryStream([], false));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                wrongBearerToken,
                                                                null,
                                                                null,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Forbidden);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnInvalidRange_WhenCliRangeHeaderIsIncomplete()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var blobStorage = new StubBlobStorage(new TrackingReadStream(payload.Ciphertext));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                new RequestedByteRange(64, null)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRange);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnInvalidRange_WhenCliRangeHeaderIsMalformed()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var blobStorage = new StubBlobStorage(new TrackingReadStream(payload.Ciphertext));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                null,
                                                                true),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRange);
        result.Resolution.Should().BeNull();
    }

    [TestCase(64, 3, 64)]
    [TestCase(64, 3, 193)]
    [TestCase(2147483647, 9223372036854775807, 9223372036854775807)]
    public async Task ResolveAsync_ShouldReturnInvalidRequest_WhenChunkedMetadataProducesInvalidFinalChunkLength(Int32 chunkSize,
                                                                                                                 Int64 chunkCount,
                                                                                                                 Int64 plaintextLength)
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "corrupt.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   plaintextLength,
                                   Int64.MaxValue,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   chunkSize,
                                   chunkCount,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)value).ToArray()),
                                   new String('a', 64)));
        var blobStorage = new StubBlobStorage(new TrackingReadStream([0x01, 0x02, 0x03, 0x04]));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                new RequestedByteRange(0, Math.Min(plaintextLength, chunkSize) - 1)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRequest);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnInvalidRequest_WhenDirectHttpInitialSkipThrowsIOException()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var encryptedStream = new ThrowingReadStream(payload.Ciphertext, true);
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                payload.KeyMaterialBase64,
                                                                null,
                                                                new RequestedByteRange(payload.ChunkSize, payload.Plaintext.LongLength - 1)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRequest);
        result.Resolution.Should().BeNull();
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnInvalidRequest_WhenDirectHttpMetadataIsCorrupt()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "corrupt.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   payload.Plaintext.LongLength,
                                   payload.Ciphertext.LongLength,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   0,
                                   payload.ChunkCount,
                                   payload.KdfSaltBase64,
                                   payload.PlaintextSha256));
        var encryptedStream = new TrackingReadStream(payload.Ciphertext);
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                payload.KeyMaterialBase64,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.InvalidRequest);
        result.Resolution.Should().BeNull();
        encryptedStream.DisposeCount.Should().Be(1);
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnNotFound_WhenDirectHttpMetadataExistsButBlobIsMissing()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "direct-http-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            true,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var blobStorage = new MissingBlobStorage();
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.DirectHttp,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                payload.KeyMaterialBase64,
                                                                null,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.NotFound);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnNotFound_WhenStreamedCliMetadataExistsButBlobIsMissing()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   128,
                                   160,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   64,
                                   2,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)value).ToArray()),
                                   new String('a', 64)));
        var blobStorage = new MissingBlobStorage();
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                null),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.NotFound);
        result.Resolution.Should().BeNull();
    }

    [Test]
    public async Task ResolveAsync_ShouldReturnStreamedCliMetadata_ForCliMode()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        var payload = CreateDirectHttpPayload(fileId);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "renamed.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(CreateUploadedFileRecord(fileId, payload));
        var blobStorage = new StubBlobStorage(new TrackingReadStream(payload.Ciphertext));
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                new RequestedByteRange(64, 119)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Success);
        result.Resolution.Should().NotBeNull();
        result.Resolution.ResponseContentType.Should().Be(DownloadHeaderConstants.CliDownloadContentType);
        result.Resolution.FileContentType.Should().Be("application/octet-stream");
        result.Resolution.ContentStream.Should().NotBeOfType<MemoryStream>();
        result.Resolution.CliMetadata.Should().NotBeNull();

        using var content = new MemoryStream();
        await result.Resolution.ContentStream.CopyToAsync(content, CancellationToken.None);
        result.Resolution.CliMetadata.FirstChunkIndex.Should().Be(1);
        result.Resolution.CliMetadata.LastChunkIndex.Should().Be(1);
        result.Resolution.CliMetadata.RequestedRange.Should().BeEquivalentTo(new RequestedPlaintextRangeContract
        {
            Start = 64,
            End = 120
        });
        content.ToArray().Should().Equal(payload.Ciphertext.Skip(80).Take(80));
    }

    [Test]
    public async Task ResolveAsync_ShouldStreamCliBinaryPayload_ForLargeRangesWithoutPrebufferingEncryptedPayload()
    {
        var fileId = Guid.NewGuid();
        var shareToken = "cli-share-token";
        const Int32 chunkSize = 4096;
        const Int64 chunkCount = 700_000;
        var plaintextLength = chunkSize * chunkCount;
        var ciphertextLength = plaintextLength + (chunkCount * 16);
        var shareRepository = new StubShareMetadataRepository(
            new ShareRecord(Guid.NewGuid(),
                            TokenHashing.ComputeHashBase64(shareToken),
                            DateTimeOffset.UtcNow,
                            DateTimeOffset.UtcNow.AddHours(1),
                            null,
                            ShareCleanupState.Pending,
                            false,
                            null,
                            [new ShareFileEntryRecord(fileId, "cipher.bin", "large.bin")]));
        var uploadedFileRepository = new StubUploadedFileMetadataRepository(
            new UploadedFileRecord(fileId,
                                   "blob-key",
                                   "cipher.bin",
                                   plaintextLength,
                                   ciphertextLength,
                                   "application/octet-stream",
                                   FormatConstants.EncryptionFormatVersion,
                                   FormatConstants.Aes256GcmAlgorithmId,
                                   chunkSize,
                                   chunkCount,
                                   Convert.ToBase64String(Enumerable.Range(0, 32).Select(static value => (Byte)(value + 1)).ToArray()),
                                   new String('a', 64)));
        var encryptedStream = new ZeroGeneratingReadStream(ciphertextLength);
        var blobStorage = new StubBlobStorage(encryptedStream);
        var sut = new DownloadFileService(shareRepository, uploadedFileRepository, blobStorage, TimeProvider.System, NullLogger<DownloadFileService>.Instance);

        var result = await sut.ResolveAsync(new DownloadRequest(DownloadRequestMode.Cli,
                                                                shareToken,
                                                                fileId,
                                                                null,
                                                                null,
                                                                null,
                                                                new RequestedByteRange(0, plaintextLength - 1)),
                                            CancellationToken.None);

        result.Status.Should().Be(DownloadLookupStatus.Success);
        result.Resolution.Should().NotBeNull();
        result.Resolution.ContentStream.Should().NotBeOfType<MemoryStream>();
        result.Resolution.ResponseContentLength.Should().Be(ciphertextLength);
        encryptedStream.TotalBytesRead.Should().Be(0);

        var prefixBuffer = new Byte[64];
        var bytesRead = await result.Resolution.ContentStream.ReadAsync(prefixBuffer, CancellationToken.None);

        bytesRead.Should().BeGreaterThan(0);
        prefixBuffer.Take(bytesRead).Should().OnlyContain(value => value == 0);
        encryptedStream.TotalBytesRead.Should().Be(bytesRead);

        await result.Resolution.ContentStream.DisposeAsync();
        encryptedStream.WasDisposed.Should().BeTrue();
    }

    [Test]
    public async Task WithDecodedDirectHttpKeyMaterialAsync_ShouldZeroDecodedBytesWhenFailureOccursBeforeOwnershipTransfer()
    {
        var keyMaterialBase64 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(value => (Byte)value).ToArray());
        Byte[]? capturedDecodedBytes = null;

        var act = async () => await DownloadFileService.WithDecodedDirectHttpKeyMaterialAsync<Int32>(
            keyMaterialBase64,
            secretBytes =>
            {
                capturedDecodedBytes = secretBytes;
                return Task.FromException<(Int32 Result, Boolean OwnershipTransferred)>(
                    new CryptographicException("Blob open failed before ownership transfer."));
            });

        await act.Should().ThrowAsync<CryptographicException>();
        capturedDecodedBytes.Should().NotBeNull();
        capturedDecodedBytes.Should().OnlyContain(value => value == 0);
    }

    [Test]
    public async Task WithDecodedDirectHttpKeyMaterialAsync_ShouldZeroDecodedBytesWhenResultDoesNotTakeOwnership()
    {
        var keyMaterialBase64 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(value => (Byte)value).ToArray());
        Byte[]? capturedDecodedBytes = null;

        var result = await DownloadFileService.WithDecodedDirectHttpKeyMaterialAsync(
            keyMaterialBase64,
            secretBytes =>
            {
                capturedDecodedBytes = secretBytes;
                return Task.FromResult((7, false));
            });

        result.Should().Be(7);
        capturedDecodedBytes.Should().NotBeNull();
        capturedDecodedBytes.Should().OnlyContain(value => value == 0);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task DirectHttp_ShouldRejectTrailingDataOnAsyncOnlyStream(Boolean empty)
    {
        var id = Guid.NewGuid();
        var payload = CreateDirectHttpPayload(id);
        var record = CreateUploadedFileRecord(id, payload);
        if (empty)
        {
            record = record with
            {
                PlaintextLength = 0,
                EncryptedLength = 0,
                ChunkCount = 0
            };
        }

        async Task ReadAsync()
        {
            await using var encrypted = new GridFsReadStream(new MemoryStream(empty ? [1] : [.. payload.Ciphertext, 1]));
            await using var stream = await CreateDirectHttpDecryptingStreamAsync(encrypted, record,
                                                                                 Convert.FromBase64String(payload.KeyMaterialBase64), CancellationToken.None);
            await stream.CopyToAsync(Stream.Null);
        }

        var read = ReadAsync;
        await read.Should().ThrowAsync<EndOfStreamException>();
    }

    private static async Task<Stream> CreateDirectHttpDecryptingStreamAsync(Stream encryptedContent,
                                                                            UploadedFileRecord uploadedFile,
                                                                            Byte[] shareSecret,
                                                                            CancellationToken cancellationToken)
    {
        var directHttpDecryptingStreamType = typeof(DownloadFileService)
            .GetNestedType("DirectHttpDecryptingStream", BindingFlags.NonPublic);
        directHttpDecryptingStreamType.Should().NotBeNull();

        var createAsyncMethod = directHttpDecryptingStreamType
            .GetMethod("CreateAsync",
                       BindingFlags.Public | BindingFlags.Static,
                       null,
                       [typeof(Stream), typeof(UploadedFileRecord), typeof(Byte[]), typeof(RequestedPlaintextRangeContract), typeof(CancellationToken)],
                       null);
        createAsyncMethod.Should().NotBeNull();

        var createTask = (Task)createAsyncMethod.Invoke(null,
                                                        [encryptedContent, uploadedFile, shareSecret, null, cancellationToken])!;
        await createTask;

        return (Stream)createTask.GetType().GetProperty(nameof(Task<>.Result))!.GetValue(createTask)!;
    }

    private static DirectHttpPayload CreateDirectHttpPayload(Guid fileId)
    {
        var plaintext = Enumerable.Range(0, 160).Select(value => (Byte)(255 - value)).ToArray();
        var keyMaterial = Enumerable.Range(1, 32).Select(value => (Byte)value).ToArray();
        var kdfSalt = Enumerable.Range(129, 32).Select(value => (Byte)value).ToArray();
        using var shareSecret = ShareSecret.FromBytes(keyMaterial);
        var context = new FileEncryptionContext(fileId, kdfSalt);
        using var contentKey = ChunkEncryptionService.DeriveContentKey(shareSecret, context);
        using var ciphertext = new MemoryStream();
        const Int32 chunkSize = 64;
        var chunkCount = (plaintext.LongLength + chunkSize - 1) / chunkSize;

        for (var chunkIndex = 0L; chunkIndex < chunkCount; chunkIndex++)
        {
            var chunkPlaintext = plaintext.Skip((Int32)(chunkIndex * chunkSize)).Take(chunkSize).ToArray();
            var metadata = new ChunkMetadata(CryptoVersion.V1,
                                             CryptoAlgorithm.Aes256Gcm,
                                             fileId,
                                             chunkSize,
                                             chunkIndex,
                                             chunkPlaintext.Length,
                                             chunkIndex == chunkCount - 1);
            var encryptedChunk = ChunkEncryptionService.EncryptChunk(chunkPlaintext, contentKey, metadata);
            ciphertext.Write(encryptedChunk.Ciphertext);
        }

        return new DirectHttpPayload(ciphertext.ToArray(),
                                     plaintext,
                                     chunkSize,
                                     chunkCount,
                                     Convert.ToBase64String(kdfSalt),
                                     Convert.ToBase64String(keyMaterial),
                                     Convert.ToHexStringLower(SHA256.HashData(plaintext)));
    }


    private static UploadedFileRecord CreateUploadedFileRecord(Guid fileId, DirectHttpPayload payload) =>
        new(fileId,
            "blob-key",
            "cipher.bin",
            payload.Plaintext.LongLength,
            payload.Ciphertext.LongLength,
            "application/octet-stream",
            FormatConstants.EncryptionFormatVersion,
            FormatConstants.Aes256GcmAlgorithmId,
            payload.ChunkSize,
            payload.ChunkCount,
            payload.KdfSaltBase64,
            payload.PlaintextSha256);

    private static Byte[] GetContentKeyBytes(ContentKey contentKey) => GetPrivateField<Byte[]>(contentKey, "_keyMaterial");

    private static T GetPrivateField<T>(Object instance, String fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"Expected private field '{fieldName}' on {instance.GetType().FullName}.");
        var value = field.GetValue(instance);
        value.Should().BeOfType<T>();
        return (T)value;
    }

    private sealed record DirectHttpPayload(
        Byte[] Ciphertext,
        Byte[] Plaintext,
        Int32 ChunkSize,
        Int64 ChunkCount,
        String KdfSaltBase64,
        String KeyMaterialBase64,
        String PlaintextSha256);

    private sealed class MissingBlobStorage : IBlobStorage
    {
        public Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken) =>
            Task.FromException<Stream>(new FileNotFoundException("Blob file missing.", blobKey));

        public Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubBlobStorage : IBlobStorage
    {
        private readonly Stream _stream;

        public StubBlobStorage(Stream stream)
        {
            _stream = stream;
        }

        public Task<UploadCompensationResult> CompensateUploadAsync(String blobKey, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Boolean> DeleteIfExistsAsync(String blobKey, CancellationToken cancellationToken) => Task.FromResult(false);

        public Task<Stream> OpenReadAsync(String blobKey, CancellationToken cancellationToken) => Task.FromResult<Stream>(_stream);

        public Task<UploadBlobDescriptor> SaveAsync(Guid fileId, Stream encryptedContent, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubShareMetadataRepository : IShareMetadataRepository
    {
        private readonly ShareRecord _record;

        public StubShareMetadataRepository(ShareRecord record)
        {
            _record = record;
        }

        public Task<Int64> CountMatchingAsync(ShareListQuery query, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task CreateAsync(ShareRecord uploadedFileRecord, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<ShareRecord?> GetAsync(Guid shareId, CancellationToken cancellationToken) => Task.FromResult<ShareRecord?>(_record);

        public Task<ShareRecord?> GetByShareTokenHashAsync(
            String shareTokenHashBase64,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken) =>
            Task.FromResult(_record.ShareTokenHashBase64 == shareTokenHashBase64
                            && _record.RevokedAtUtc is null
                            && _record.ExpiresAtUtc > nowUtc
                                ? _record
                                : null);

        public Task<IReadOnlyList<ShareRecord>> GetCleanupCandidatesAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ShareListRepositoryPage> GetListPageAsync(ShareListQuery query, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<ShareStatusCounts> GetStatusCountsAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Boolean> TryRecordCleanupAttemptAsync(Guid shareId, ShareCleanupState cleanupState, DateTimeOffset completedAtUtc,
                                                          IReadOnlyCollection<String> failureCategories,
                                                          CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<Boolean> TryRevokeAsync(Guid shareId, DateTimeOffset revokedAtUtc, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class StubUploadedFileMetadataRepository : IUploadedFileMetadataRepository
    {
        private readonly UploadedFileRecord _record;

        public StubUploadedFileMetadataRepository(UploadedFileRecord record)
        {
            _record = record;
        }

        public Task<Int32> GetActivePendingReservationCountAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<UploadedFileRecord?> GetAsync(Guid fileId, CancellationToken cancellationToken) =>
            Task.FromResult<UploadedFileRecord?>(_record.FileId == fileId ? _record : null);

        public Task<UploadedFileStorageStats> GetStorageStatsAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task ReleaseClaimAsync(Guid fileId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Guid> ReserveFileIdAsync(CancellationToken cancellationToken) => Task.FromResult(Guid.NewGuid());

        public Task<Boolean> TryClaimReservationAsync(Guid fileId, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<Boolean> TryCompleteReservationAsync(UploadedFileRecord uploadedFileRecord, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private sealed class ThrowingReadStream : Stream
    {
        private readonly MemoryStream _innerStream;
        private readonly Boolean _throwOnReadAsync;
        private readonly Boolean _throwOnReadByte;
        private Boolean _disposeTracked;
        private Boolean _hasThrownReadAsync;
        private Boolean _hasThrownReadByte;

        public ThrowingReadStream(Byte[] content, Boolean throwOnReadAsync = false, Boolean throwOnReadByte = false)
        {
            _innerStream = new MemoryStream(content, false);
            _throwOnReadAsync = throwOnReadAsync;
            _throwOnReadByte = throwOnReadByte;
        }

        public override Boolean CanRead => true;
        public override Boolean CanSeek => false;
        public override Boolean CanWrite => false;

        public Int32 DisposeCount { get; private set; }
        public override Int64 Length => _innerStream.Length;

        public override Int64 Position
        {
            get => _innerStream.Position;
            set => throw new NotSupportedException();
        }

        public Boolean WasDisposed { get; private set; }

        public override async ValueTask DisposeAsync()
        {
            TrackDispose();
            await _innerStream.DisposeAsync();
            await base.DisposeAsync();
        }

        public override void Flush() => throw new NotSupportedException();

        public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Int32 Read(Span<Byte> buffer)
        {
            var temporaryBuffer = new Byte[buffer.Length];
            var bytesRead = ReadAsync(temporaryBuffer, 0, temporaryBuffer.Length, CancellationToken.None).GetAwaiter().GetResult();
            temporaryBuffer.AsSpan(0, bytesRead).CopyTo(buffer);
            return bytesRead;
        }

        public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
        {
            if (_throwOnReadAsync && !_hasThrownReadAsync)
            {
                _hasThrownReadAsync = true;
                return Task.FromException<Int32>(new IOException("Simulated I/O failure during direct-http setup."));
            }

            return _innerStream.ReadAsync(buffer, offset, count, cancellationToken);
        }

        public override ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_throwOnReadAsync && !_hasThrownReadAsync)
            {
                _hasThrownReadAsync = true;
                return ValueTask.FromException<Int32>(new IOException("Simulated I/O failure during direct-http setup."));
            }

            return _innerStream.ReadAsync(buffer, cancellationToken);
        }

        public override Int32 ReadByte()
        {
            if (_throwOnReadByte && !_hasThrownReadByte)
            {
                _hasThrownReadByte = true;
                throw new IOException("Simulated I/O failure during direct-http setup.");
            }

            return _innerStream.ReadByte();
        }

        public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(Int64 value) => throw new NotSupportedException();
        public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

        protected override void Dispose(Boolean disposing)
        {
            TrackDispose();
            _innerStream.Dispose();
            base.Dispose(disposing);
        }

        private void TrackDispose()
        {
            if (_disposeTracked)
            {
                return;
            }

            _disposeTracked = true;
            DisposeCount++;
            WasDisposed = true;
        }
    }

    private sealed class TrackingReadStream : MemoryStream
    {
        private Boolean _disposeTracked;

        public TrackingReadStream(Byte[] content)
            : base(content, false) { }

        public Int32 DisposeCount { get; private set; }

        public Boolean WasDisposed { get; private set; }

        public override async ValueTask DisposeAsync()
        {
            TrackDispose();
            await base.DisposeAsync();
        }

        protected override void Dispose(Boolean disposing)
        {
            TrackDispose();
            base.Dispose(disposing);
        }

        private void TrackDispose()
        {
            if (_disposeTracked)
            {
                return;
            }

            _disposeTracked = true;
            DisposeCount++;
            WasDisposed = true;
        }
    }

    private sealed class ZeroGeneratingReadStream : Stream
    {
        private Boolean _disposed;

        public ZeroGeneratingReadStream(Int64 length)
        {
            Length = length;
        }

        public override Boolean CanRead => !_disposed;
        public override Boolean CanSeek => true;
        public override Boolean CanWrite => false;
        public override Int64 Length { get; }

        public override Int64 Position { get; set; }

        public Int64 TotalBytesRead { get; private set; }
        public Boolean WasDisposed { get; private set; }

        public override ValueTask DisposeAsync()
        {
            WasDisposed = true;
            _disposed = true;
            return base.DisposeAsync();
        }

        public override void Flush() => throw new NotSupportedException();

        public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) =>
            ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();

        public override Int32 Read(Span<Byte> buffer)
        {
            var bytesToRead = (Int32)Math.Min(buffer.Length, Length - Position);
            if (bytesToRead <= 0)
            {
                return 0;
            }

            buffer[..bytesToRead].Clear();
            Position += bytesToRead;
            TotalBytesRead += bytesToRead;
            return bytesToRead;
        }

        public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
        {
            var bytesToRead = (Int32)Math.Min(buffer.Length, Length - Position);
            if (bytesToRead <= 0)
            {
                return ValueTask.FromResult(0);
            }

            buffer.Span[..bytesToRead].Clear();
            Position += bytesToRead;
            TotalBytesRead += bytesToRead;
            return ValueTask.FromResult(bytesToRead);
        }

        public override Int64 Seek(Int64 offset, SeekOrigin origin) =>
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => Position + offset,
                SeekOrigin.End => Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

        public override void SetLength(Int64 value) => throw new NotSupportedException();
        public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

        protected override void Dispose(Boolean disposing)
        {
            WasDisposed = true;
            _disposed = true;
            base.Dispose(disposing);
        }
    }
}
