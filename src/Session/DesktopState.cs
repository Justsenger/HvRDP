using HvRDP.Channels;
using HvRDP.Transport;

namespace HvRDP;

// The requested layout can outlive a connection. Presented dimensions also drive input clipping.
internal sealed class DesktopState(HvRdpSessionOptions options)
{
    internal readonly object Gate = new();
    internal volatile bool BudgetLimited;
    internal int Ready;
    internal int Width = options.Width;
    internal int Height = options.Height;

    internal void Present(int width, int height)
    {
        Volatile.Write(ref Width, width);
        Volatile.Write(ref Height, height);
        Volatile.Write(ref Ready, 1);
    }

    internal HvRdpSessionOptions Initial => options.EnhancedMode
        ? Fit(0, Width, Height, options.DesktopScale) : options;

    private HvRdpSessionOptions Fit(uint version, int width, int height, uint scale)
    {
        var size = DispChannel.FitDesktop(version, width & ~1, height, false, BudgetLimited);
        return options with { Width = size.Width, Height = size.Height, DesktopScale = scale };
    }

    // Called under Gate once all three loops have stopped, before swapping the queue.
    internal HvRdpSessionOptions? Prepare(ConnectionRun run, DispChannel display, ReconnectReason reason)
    {
        bool implicitTarget = display.HasImplicitTarget;
        var (requested, sent) = display.GetDesktopState();
        var queued = run.Outbound.ResetForReconnect();
        if (queued is not null && (requested is null || implicitTarget))
            requested = queued;
        bool active = Volatile.Read(ref Ready) != 0;
        bool reduce = reason == ReconnectReason.DesktopBudgetFallback;
        if (reduce)
        {
            bool oversized =
                (requested is { } next && DispChannel.ExceedsFallbackBudget(next.Width, next.Height)) ||
                (sent is { } layout && DispChannel.ExceedsFallbackBudget(layout.Width, layout.Height)) ||
                (active && DispChannel.ExceedsFallbackBudget(Width, Height)) ||
                (!active && sent is null && DispChannel.ExceedsFallbackBudget(run.Options.Width, run.Options.Height));
            if (!oversized || BudgetLimited) return null;
            BudgetLimited = true;
        }

        Volatile.Write(ref Ready, 0);
        (int Width, int Height, uint Scale) target = requested ?? (reduce
            ? (options.Width, options.Height, options.DesktopScale)
            : (Width, Height, run.Options.DesktopScale));
        var plan = Fit(run.GraphicsVersion, target.Width, target.Height, target.Scale);
        Width = plan.Width;
        Height = plan.Height;
        display.PrepareReconnect(Width, Height, plan.DesktopScale);
        return plan;
    }
}
