using System.Runtime.InteropServices;
using HvRDP.Memory;

namespace HvRDP.Channels;

internal sealed unsafe partial class FbrBasicChannel
{
    internal static uint CaptureSingleFrameForTest(
        FrameCompositor compositor,
        nint channelStopEvent,
        nint sessionStopEvent,
        nint mutexHandle,
        byte* header,
        byte* pixels,
        int width,
        int height,
        bool bottomUp,
        bool firstFrame,
        out bool copied)
        => CaptureFrameCore(compositor, channelStopEvent, sessionStopEvent, mutexHandle, header, pixels, width, height, bottomUp, firstFrame, out copied);

    private static uint CaptureFrameCore(
        FrameCompositor compositor,
        nint channelStopEvent,
        nint sessionStopEvent,
        nint mutexHandle,
        byte* header,
        byte* pixels,
        int width,
        int height,
        bool bottomUp,
        bool firstFrame,
        out bool copied)
    {
        copied = false;

        // STRICT LOCK ORDER: reserve local FrameCompositor pending slot BEFORE acquiring VMMS's shared-memory mutex.
        // Zero allocations or local lock acquisitions happen while mutexHandle is held.
        if (!compositor.TryBeginReservation(width, height, out bool compositorNeedsFull))
            return ErrorNotEnoughMemory;

        bool needsFull = firstFrame || compositorNeedsFull;
        nint* waits = stackalloc nint[3] { channelStopEvent, sessionStopEvent, mutexHandle };
        uint wait = WaitForMultipleObjects(3, waits, false, InfiniteTimeout);
        if (wait == WaitObject0 || wait == WaitObject0 + 1)
        {
            compositor.CancelReservation();
            return ErrorCancelled;
        }
        if (wait != WaitObject0 + 2 && wait != WaitAbandoned0 + 2)
        {
            int err = Marshal.GetLastWin32Error();
            compositor.CancelReservation();
            return err != 0 ? (uint)err : ErrorInvalidData;
        }

        int expectedBiHeight = bottomUp ? height : -height;
        bool valid =
            ReadUInt32(header + 16) == 40u &&
            ReadInt32(header + 20) == width &&
            ReadInt32(header + 24) == expectedBiHeight &&
            ReadUInt16(header + 28) == 1 &&
            ReadUInt16(header + 30) == 32 &&
            ReadUInt32(header + 32) == 0u;

        int left = ReadInt32(header);
        int top = ReadInt32(header + 4);
        int right = ReadInt32(header + 8);
        int bottom = ReadInt32(header + 12);
        bool hasDirty = right > left && bottom > top;

        if (hasDirty)
            valid = valid && left >= 0 && top >= 0 && right <= width && bottom <= height;

        int copyLeft = needsFull ? 0 : left;
        int copyTop = needsFull ? 0 : top;
        int copyRight = needsFull ? width : right;
        int copyBottom = needsFull ? height : bottom;

        if (valid && (firstFrame || hasDirty))
        {
            var rect = new HvRdpRect(copyLeft, copyTop, copyRight, copyBottom);
            valid = compositor.WriteReservedRegions(
                pixels,
                width,
                height,
                width * 4,
                bottomUp,
                new ReadOnlySpan<HvRdpRect>(in rect),
                forceFull: needsFull);

            if (valid)
            {
                NativeMemory.Clear(header, 16);
                copied = true;
            }
        }

        if (!ReleaseMutex(mutexHandle))
        {
            int err = Marshal.GetLastWin32Error();
            compositor.CancelReservation();
            return err != 0 ? (uint)err : ErrorInvalidData;
        }

        if (copied)
            compositor.CommitReservation();
        else
            compositor.CancelReservation();

        return valid ? ErrorSuccess : ErrorInvalidData;
    }

    private void FrameEventLoop(long gen)
    {
        try
        {
            nint* waits = stackalloc nint[3] { ChannelStopHandle, _sessionStopEvent, _vmmsEvent };
            while (Volatile.Read(ref _openGeneration) == gen)
            {
                uint wake = WaitForMultipleObjects(3, waits, false, InfiniteTimeout);
                if (wake == WaitObject0 || wake == WaitObject0 + 1 || Volatile.Read(ref _openGeneration) != gen)
                    break;

                if (wake != WaitObject0 + 2)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (Volatile.Read(ref _openGeneration) == gen)
                    {
                        _notifyFatalError(new HvRdpProtocolException(
                            HvRdpErrorCode.FbrSharedMemoryFailed,
                            $"WaitForMultipleObjects on FBR event failed (Win32 error {err})."));
                    }
                    break;
                }

                uint status = CaptureFrameCore(
                    _compositor,
                    ChannelStopHandle,
                    _sessionStopEvent,
                    _vmmsMutex,
                    _mappedHeader,
                    _mappedPixels,
                    _width,
                    _height,
                    _bottomUp,
                    firstFrame: false,
                    out bool copied);

                if (status == ErrorCancelled || Volatile.Read(ref _openGeneration) != gen)
                    break;

                if (status != ErrorSuccess)
                {
                    _notifyFatalError(new HvRdpProtocolException(
                        HvRdpErrorCode.FbrSharedMemoryFailed,
                        $"Incremental FBR capture failed with status {status}."));
                    break;
                }

                if (copied)
                    _notifyFrameReady();
            }
        }
        finally
        {
            if (Volatile.Read(ref _openGeneration) != gen)
            {
                lock (_stopGate)
                    ReleaseNativeMappingLocked();
            }
        }
    }

    private void StopMapping()
    {
        Thread? toJoin;
        lock (_stopGate)
        {
            _openGeneration++;
            _channelStop.Set();
            toJoin = _activeWaitThread;
            if (toJoin is not null && Thread.CurrentThread == toJoin)
            {
                _waitThread = null;
                return;
            }
        }

        if (toJoin is not null)
            toJoin.Join();

        lock (_stopGate)
            ReleaseNativeMappingLocked();
    }

    private void ReleaseNativeMappingLocked()
    {
        _waitThread = null;
        _activeWaitThread = null;

        if (_mappedPixels != null)
        {
            _ = UnmapViewOfFile(_mappedPixels);
            _mappedPixels = null;
        }

        if (_mappedHeader != null)
        {
            _ = UnmapViewOfFile(_mappedHeader);
            _mappedHeader = null;
        }

        if (_vmmsMapping != 0)
        {
            _ = CloseHandle(_vmmsMapping);
            _vmmsMapping = 0;
        }

        if (_vmmsMutex != 0)
        {
            _ = CloseHandle(_vmmsMutex);
            _vmmsMutex = 0;
        }

        if (_vmmsEvent != 0)
        {
            _ = CloseHandle(_vmmsEvent);
            _vmmsEvent = 0;
        }
    }
}
