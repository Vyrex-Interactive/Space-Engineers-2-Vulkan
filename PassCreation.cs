using System;
using System.Threading.Tasks;

namespace SE2VK;

/// <summary>Creates a pass, which compiles its shaders. After an error it waits 1 s, then 2 s and so on up to 30 s,
/// because a compile at every draw would ruin the frame time.</summary>
internal sealed class PassCreation
{
    private long _next;
    private int _wait = 500;

    internal bool Waits => Environment.TickCount64 < _next;

    /// <summary>Null while it waits.</summary>
    internal T Try<T>(Func<T> create)
    {
        if (Waits)
            return default;
        try
        {
            return create();
        }
        catch
        {
            _wait = Math.Min(_wait * 2, 30_000);
            _next = Environment.TickCount64 + _wait;
            throw;
        }
    }
}

/// <summary>Creates a pipeline on another thread. After a shortage of memory it tries again, any other error is final.</summary>
internal sealed class PipelineCreation<T>(Func<T> create)
{
    private readonly PassCreation _creation = new();
    private Task<T> _task;

    internal Task<T> Task
    {
        get
        {
            lock (_creation)
                if (_task == null || _task.Exception?.InnerException is InsufficientMemoryException && !_creation.Waits)
                    _task = System.Threading.Tasks.Task.Run(() => _creation.Try(create));
            return _task;
        }
    }
}
