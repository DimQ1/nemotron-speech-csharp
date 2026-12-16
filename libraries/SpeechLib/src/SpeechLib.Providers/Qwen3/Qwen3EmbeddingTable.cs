using System.IO.MemoryMappedFiles;

namespace SpeechLib.Qwen3;

internal sealed class Qwen3EmbeddingTable : IDisposable
{
    private readonly MemoryMappedFile _file;
    private readonly MemoryMappedViewAccessor _view;
    private readonly int _rows;
    private readonly int _columns;
    private readonly bool _float16;
    private unsafe byte* _data;
    private bool _disposed;

    private Qwen3EmbeddingTable(string path, int rows, int columns)
    {
        long actualBytes = new FileInfo(path).Length;
        long float16Bytes = (long)rows * columns * sizeof(ushort);
        long float32Bytes = (long)rows * columns * sizeof(float);
        if (actualBytes != float16Bytes && actualBytes != float32Bytes)
        {
            throw new InvalidDataException(
                $"Embedding table has {actualBytes} bytes, expected {float16Bytes} " +
                $"(float16) or {float32Bytes} (float32) for {rows} x {columns}.");
        }

        _float16 = actualBytes == float16Bytes;
        _rows = rows;
        _columns = columns;
        _file = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, actualBytes, MemoryMappedFileAccess.Read);
        _view = _file.CreateViewAccessor(0, actualBytes, MemoryMappedFileAccess.Read);
        AcquirePointer();
    }

    internal static Qwen3EmbeddingTable Open(string path, int rows, int columns) =>
        new(path, rows, columns);

    internal void CopyRow(int row, Span<float> destination)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)row >= (uint)_rows)
            throw new ArgumentOutOfRangeException(nameof(row));
        if (destination.Length < _columns)
            throw new ArgumentException("The destination does not fit one embedding row.", nameof(destination));

        unsafe
        {
            if (_float16)
            {
                Half* source = (Half*)(_data + (nint)row * _columns * sizeof(Half));
                for (int i = 0; i < _columns; i++)
                    destination[i] = (float)source[i];
            }
            else
            {
                float* source = (float*)(_data + (nint)row * _columns * sizeof(float));
                for (int i = 0; i < _columns; i++)
                    destination[i] = source[i];
            }
        }
    }

    private unsafe void AcquirePointer()
    {
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        if (pointer is null)
            throw new IOException("Could not map the Qwen3 embedding table.");
        _data = pointer + _view.PointerOffset;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        unsafe
        {
            if (_data is not null)
                _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _data = null;
        }

        _view.Dispose();
        _file.Dispose();
    }
}
