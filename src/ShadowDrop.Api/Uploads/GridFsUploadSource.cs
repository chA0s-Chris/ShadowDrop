// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

/// <summary>Observes request cancellation at source reads, keeping the bucket's writes and abort independent of it.</summary>
internal sealed class GridFsUploadSource : Stream
{
    private readonly CancellationToken _requestToken;
    private readonly Stream _source;

    public GridFsUploadSource(Stream source, CancellationToken requestToken)
    {
        _source = source;
        _requestToken = requestToken;
    }

    public override Boolean CanRead => _source.CanRead;

    public override Boolean CanSeek => false;
    public override Boolean CanWrite => false;

    public Boolean DeliveredData { get; private set; }
    public Exception? Failure { get; private set; }
    public override Int64 Length => throw new NotSupportedException();
    public override Int64 Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public Boolean ReadAttempted { get; private set; }
    public override void Flush() { }
    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

    public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        ReadAttempted = true;
        try
        {
            _requestToken.ThrowIfCancellationRequested();
            var count = await _source.ReadAsync(buffer, _requestToken);
            _requestToken.ThrowIfCancellationRequested();
            DeliveredData |= count > 0;
            return count;
        }
        catch (Exception exception)
        {
            Failure = exception;
            throw;
        }
    }

    public override Int64 Seek(Int64 offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(Int64 value) => throw new NotSupportedException();
    public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();
}
