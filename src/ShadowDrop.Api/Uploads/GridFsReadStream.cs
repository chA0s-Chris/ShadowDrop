// Copyright (c) 2026 Christian Flessa. All rights reserved.
// This file is licensed under the MIT license. See LICENSE in the project root for more information.
namespace ShadowDrop.Api.Uploads;

using Chaos.Mongo.GridFS;

internal sealed class GridFsReadStream : Stream
{
    private readonly Stream _inner;

    public GridFsReadStream(Stream inner) => _inner = inner;

    public override Boolean CanRead => _inner.CanRead;

    public override Boolean CanSeek => _inner.CanSeek;
    public override Boolean CanWrite => false;
    public override Int64 Length => _inner.Length;
    public override Int64 Position { get => _inner.Position; set => _inner.Position = value; }

    public override ValueTask DisposeAsync() => _inner.DisposeAsync();

    public override void Flush() { }
    public override Int32 Read(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

    public override Task<Int32> ReadAsync(Byte[] buffer, Int32 offset, Int32 count, CancellationToken cancellationToken)
        => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask<Int32> ReadAsync(Memory<Byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _inner.ReadAsync(buffer, cancellationToken);
        }
        catch (Exception exception) when (exception is GridFSCorruptFileException or GridFSFileChangedException)
        {
            throw new InvalidDataException("GridFS content is invalid or changed.", exception);
        }
    }

    public override Int64 Seek(Int64 offset, SeekOrigin origin) => _inner.Seek(offset, origin);
    public override void SetLength(Int64 value) => throw new NotSupportedException();
    public override void Write(Byte[] buffer, Int32 offset, Int32 count) => throw new NotSupportedException();

    protected override void Dispose(Boolean disposing)
    {
        if (disposing)
        {
            _inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
