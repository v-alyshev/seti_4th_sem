namespace seti5;

public class TimeoutQueue(long timeoutMs)
{
    private readonly LinkedList<(Connection Conn, long Deadline)> _list = new();
    private readonly Dictionary<Connection, LinkedListNode<(Connection Conn, long Deadline)>> _nodes = new();

    public void Add(Connection connection)
    {
        Remove(connection);
        _nodes[connection] = _list.AddLast((connection, Environment.TickCount64 + timeoutMs));
    }

    public void Remove(Connection connection)
    {
        if (_nodes.Remove(connection, out var node))
        {
            _list.Remove(node);
        }
    }

    public int GetTimeoutMicroseconds()
    {
        if (_list.First == null)
        {
            return -1;
        }

        long ms = Math.Max(0, _list.First.Value.Deadline - Environment.TickCount64);
        return (int)(ms * 1000);
    }

    public IReadOnlyList<Connection> TakeExpired()
    {
        if (_list.First == null || _list.First.Value.Deadline > Environment.TickCount64)
        {
            return Array.Empty<Connection>();
        }

        long now = Environment.TickCount64;
        var expired = new List<Connection>();
        while (_list.First != null && _list.First.Value.Deadline <= now)
        {
            var connection = _list.First.Value.Conn;
            _list.RemoveFirst();
            _nodes.Remove(connection);
            expired.Add(connection);
        }

        return expired;
    }
}