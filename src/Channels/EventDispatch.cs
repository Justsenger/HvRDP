namespace HvRDP.Channels;

internal static class EventDispatch
{
    internal static void Raise(Action? handler)
    {
        if (handler is null)
            return;
        foreach (Action single in handler.GetInvocationList())
        {
            try { single(); }
            catch { }
        }
    }

    internal static void Raise<T>(Action<T>? handler, T arg)
    {
        if (handler is null)
            return;
        foreach (Action<T> single in handler.GetInvocationList())
        {
            try { single(arg); }
            catch { }
        }
    }
}
