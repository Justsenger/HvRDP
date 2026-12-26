using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using HvRDP.Channels;
using HvRDP.Memory;
using static HvRDP.Tests.GpuMemory.Inspect;

namespace HvRDP.Tests.GpuMemory;

// Each test owns three independent random names and the only writer.
// MemoryMappedFile.CreateNew creates a page-file backed CreateFileMappingW section.
internal sealed partial class LocalMapping : IDisposable
{
    private const int PixelOffset = 65536;
    private const string Prefix = @"Global\Microsoft::Windows::RDS::FBR-";
    private readonly MemoryMappedFile _section;
    private readonly MemoryMappedViewAccessor _view;
    private readonly EventWaitHandle _stop = new(false, EventResetMode.ManualReset);
    private readonly EventWaitHandle _channelStop = new(false, EventResetMode.ManualReset);
    internal readonly Mutex Lock;
    internal readonly EventWaitHandle Update;
    internal readonly FrameCompositor Cpu = new();
    internal readonly FbrBasicChannel Channel;
    internal readonly byte[] Setup = new byte[33 + 3 * 72];
    internal readonly TaskCompletionSource<bool> Incremental = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly List<byte[]> Replies = [];
    internal int Notifications;

    internal LocalMapping(int bytes = 4096, Action? onFirst = null, Action? onSecond = null)
    {
        string[] ids = [Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), Guid.NewGuid().ToString()];
        BinaryPrimitives.WriteInt32LittleEndian(Setup, Setup.Length);
        Setup[4] = 2;
        for (int i = 0; i < 3; i++)
        {
            int start = 33 + i * 72;
            BinaryPrimitives.WriteInt32LittleEndian(Setup.AsSpan(9 + i * 8), start);
            Setup[13 + i * 8] = 72;
            Encoding.Unicode.GetBytes(ids[i], Setup.AsSpan(start));
        }
        _section = MemoryMappedFile.CreateNew(Prefix + ids[0], PixelOffset + bytes);
        _view = _section.CreateViewAccessor();
        Lock = new Mutex(false, Prefix + ids[1]);
        Update = new EventWaitHandle(false, EventResetMode.AutoReset, Prefix + ids[2]);
        Channel = new(Cpu, Handle(_stop), () =>
        {
            int number = Interlocked.Increment(ref Notifications);
            if (number == 1) onFirst?.Invoke();
            if (number == 2)
            {
                try
                {
                    onSecond?.Invoke();
                    Incremental.TrySetResult(true);
                }
                catch (Exception ex)
                {
                    Incremental.TrySetException(ex);
                }
            }
        }, error =>
        {
            Fatal = error;
            Incremental.TrySetException(error);
        });
        Channel.AcceptChannel(1, data => Replies.Add(data.ToArray()));
        Header(4, -3);
        Dirty(new(0, 0, 4, 3));
        if (bytes >= 48) Pattern(1);
    }

    internal HvRdpProtocolException? Fatal { get; private set; }

    internal static nint Handle(WaitHandle wait) => wait.SafeWaitHandle.DangerousGetHandle();

    internal void Header(int width, int height)
    {
        Write(16, 40);
        Write(20, width);
        Write(24, height);
        Write(28, (32 << 16) | 1);
        Write(32, 0);
    }

    internal void Write(int offset, int value) => _view.Write(offset, value);
    internal void Dirty(HvRdpRect r)
    {
        Write(0, r.Left);
        Write(4, r.Top);
        Write(8, r.Right);
        Write(12, r.Bottom);
    }

    internal HvRdpRect Rectangle => new(_view.ReadInt32(0), _view.ReadInt32(4), _view.ReadInt32(8), _view.ReadInt32(12));

    internal void Pattern(int blue)
    {
        for (int i = 0; i < 12; i++)
            Write(PixelOffset + i * 4, 0x002D1700 | (blue + i));
    }

    internal void Stop(bool session) => (session ? _stop : _channelStop).Set();

    internal unsafe (uint Status, bool Copied) Capture(bool first = false, bool bottomUp = false, int w = 4, int h = 3)
    {
        byte* header = null;
        var view = _view.SafeMemoryMappedViewHandle;
        view.AcquirePointer(ref header);
        try
        {
            uint status = FbrBasicChannel.CaptureSingleFrameForTest(Cpu, Handle(_channelStop), Handle(_stop),
                Handle(Lock), header, header + PixelOffset, w, h, bottomUp, first, out bool copied);
            return (status, copied);
        }
        finally
        {
            view.ReleasePointer();
        }
    }

    internal void Open() => Channel.OnDataReceived(Setup);

    internal void AssertReleased()
    {
        Assert.AreEqual(nint.Zero, PointerValue(Channel, "_mappedHeader"));
        Assert.AreEqual(nint.Zero, PointerValue(Channel, "_mappedPixels"));
        Assert.AreEqual(nint.Zero, Read<nint>(Channel, "_vmmsMapping"));
        Assert.AreEqual(nint.Zero, Read<nint>(Channel, "_vmmsEvent"));
        Assert.AreEqual(nint.Zero, Read<nint>(Channel, "_vmmsMutex"));
        Assert.IsNull(Read<Thread?>(Channel, "_waitThread"));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public nint Base, AllocationBase;
        public uint Protection;
        public ushort Partition;
        public nuint Size;
        public uint State, Access, Type;
    }

    [LibraryImport("kernel32.dll")]
    private static partial nuint VirtualQuery(nint address, out MemoryInfo result, nuint size);

    internal static void AssertMapping(nint address, bool mapped)
    {
        Assert.AreNotEqual(nint.Zero, address);
        Assert.AreNotEqual((nuint)0, VirtualQuery(address, out var info, (nuint)Marshal.SizeOf<MemoryInfo>()));
        Assert.AreEqual(mapped, info.Type == 0x40000 && info.AllocationBase == address);
    }

    public void Dispose()
    {
        Channel.Dispose();
        Cpu.Dispose();
        Update.Dispose();
        Lock.Dispose();
        _channelStop.Dispose();
        _stop.Dispose();
        _view.Dispose();
        _section.Dispose();
    }
}
