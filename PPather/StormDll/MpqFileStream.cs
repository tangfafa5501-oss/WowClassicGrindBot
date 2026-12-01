using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace StormDll;

public sealed class MpqFileStream : Stream
{
    private const int ERROR_HANDLE_EOF = 38;

    public const int MaxStackLimit = 1024;

    private readonly long length;
    private readonly byte[]? memoryBuffer;

    private nint fileHandle;
    private long position;

    public MpqFileStream(nint fileHandle)
    {
        this.fileHandle = fileHandle;

        long low = Archive.SFileGetFileSize(fileHandle, out long high);
        length = (high << 32) | low;
    }

    public MpqFileStream(byte[] memoryBuffer)
    {
        this.memoryBuffer = memoryBuffer;
        length = memoryBuffer.Length;
    }

    public sealed override bool CanRead => true;
    public sealed override bool CanSeek => true;
    public sealed override bool CanWrite => false;

    public sealed override long Length => length;

    public sealed override long Position
    {
        get => position;
        set => Seek(value, SeekOrigin.Begin);
    }

    public sealed override void Flush() { }

    public sealed override int Read(byte[] buffer, int offset, int count)
    {
        if (offset > buffer.Length || (offset + count) > buffer.Length)
            throw new ArgumentException();

        if (count < 0)
            throw new ArgumentOutOfRangeException(nameof(count));

        if (memoryBuffer != null)
        {
            int avail = (int)Math.Min(count, length - position);
            if (avail <= 0)
                return 0;

            Buffer.BlockCopy(memoryBuffer, (int)position, buffer, offset, avail);
            position += avail;
            return avail;
        }

        Span<byte> span = buffer.AsSpan(offset);
        bool success = Archive.SFileReadFile(fileHandle, span, count, out long bytesRead);
        position += bytesRead;

        if (!success)
        {
            int lastError = Marshal.GetLastWin32Error();
            if (lastError != ERROR_HANDLE_EOF)
                throw new Win32Exception(lastError);
        }

        return unchecked((int)bytesRead);
    }

    public sealed override int Read(Span<byte> buffer)
    {
        if (memoryBuffer != null)
        {
            int avail = (int)Math.Min(buffer.Length, length - position);
            if (avail <= 0)
                return 0;

            memoryBuffer.AsSpan((int)position, avail).CopyTo(buffer);
            position += avail;
            return avail;
        }

        // Never ask StormLib for more than the caller's span can hold - it
        // writes straight into the buffer, so passing the file length would
        // overrun any span shorter than the file.
        long toRead = Math.Min(buffer.Length, length - position);
        if (toRead <= 0)
        {
            return 0;
        }

        if (!Archive.SFileReadFile(fileHandle, buffer, toRead, out long bytesRead))
        {
            int lastError = Marshal.GetLastWin32Error();
            if (lastError != ERROR_HANDLE_EOF)
                throw new Win32Exception(lastError);
        }

        position += bytesRead;

        return unchecked((int)bytesRead);
    }

    public sealed override long Seek(long offset, SeekOrigin origin)
    {
        if (memoryBuffer != null)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            position = Math.Clamp(target, 0, length);
            return position;
        }

        if (origin == SeekOrigin.Current && offset < 0)
        {
            offset = Position + offset;
            origin = SeekOrigin.Begin;
        }

        uint low, high;
        low = unchecked((uint)(offset & 0xffffffffu));
        high = unchecked((uint)(offset >> 32));

        uint result = Archive.SFileSetFilePointer(fileHandle, low, ref high, origin);
        if (result == Archive.SFILE_INVALID_SIZE)
            throw new IOException("SFileSetFilePointer failed");

        return position = result;
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        throw new NotSupportedException();
    }

    public sealed override void Close()
    {
        base.Close();

        if (memoryBuffer != null || fileHandle == nint.Zero)
            return;

        _ = Archive.SFileCloseFile(fileHandle);
        fileHandle = nint.Zero;
    }

    public void ReadAllBytesTo(byte[] buffer)
    {
        if (memoryBuffer != null)
        {
            Buffer.BlockCopy(memoryBuffer, 0, buffer, 0, (int)length);
            position = length;
            return;
        }

        _ = Read(buffer, 0, (int)length);
    }
}
