namespace seti5;

public class RingBuffer
{
    private readonly byte[] _data;
    private int _head;
    private int _count;

    private readonly int _capacity;

    public RingBuffer(int capacity)
    {
        if (capacity <= 0)
        {
            throw new ArgumentException("Емкость не может быть меньше или равна нулю");
        }
        _capacity = capacity;
        _data = new byte[capacity];
    }

    public int Count()
    {
        return _count;
    }

    public int FreeSpace()
    {
        return _capacity - _count;
    }

    public ReadOnlySpan<byte> GetReadSpan()
    {
        int length = Math.Min(_capacity - _head, _count);
        return new ReadOnlySpan<byte>(_data, _head, length);
    }

    public void Consume(int num)
    {
        if (num < 0)
        {
            throw new ArgumentException("Число на консьюм не может быть меньше нуля");
        }
        ReadOnlySpan<byte> span = GetReadSpan();
        if (span.Length < num)
        {
            throw new ArgumentException("Число на консьюм не может быть больше окна");
        }

        _head = (_head + num) % _capacity;
        _count -= num;
        if (_count == 0)
        {
            _head = 0;
        }
    }

    public Span<byte> GetWriteSpan()
    {
        int tail = (_head + _count) % _capacity;
        int length = Math.Min(_capacity - tail, FreeSpace());
        return new Span<byte>(_data, tail, length);
    }

    public void Commit(int num)
    {
        if (num < 0)
        {
            throw new ArgumentException("Число на коммит не может быть меньше нуля");
        }
        Span<byte> span = GetWriteSpan();
        if (span.Length < num)
        {
            throw new ArgumentException("Число на коммит не может быть больше окна");
        }

        _count += num;
    }
    
    public bool Write(ReadOnlySpan<byte> data)
    {
        if (data.Length > FreeSpace())
        {
            return false;
        }

        int written = 0;
        while (written < data.Length)
        {
            Span<byte> window = GetWriteSpan();
            int n = Math.Min(window.Length, data.Length - written);
            data.Slice(written, n).CopyTo(window);
            Commit(n);
            written += n;
        }

        return true;
    }

    public void Clear()
    {
        _head = 0;
        _count = 0;
    }

    public bool IsEmpty()
    {
        return _count == 0;
    }

    public bool IsFull()
    {
        return _count == _capacity;
    }
}